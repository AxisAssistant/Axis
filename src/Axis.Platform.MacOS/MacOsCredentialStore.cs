using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.MacOS;

/// <summary>Stores generic passwords in the current user's macOS keychain.</summary>
public sealed class MacOsCredentialStore : ICredentialStore
{
    private const int NotFound = -25300, Duplicate = -25299;
    private const int MaximumBytes = 256 * 1024;
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public string CapabilityName => "credential_store";
    public PlatformCapabilityAvailability GetAvailability() => OperatingSystem.IsMacOS()
        ? PlatformCapabilityAvailability.Available()
        : PlatformCapabilityAvailability.Unavailable("The macOS keychain requires macOS.");

    private static void Validate(string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Contains('\0') || Utf8.GetByteCount(key) > 4096)
            throw new ArgumentException("Invalid credential key.", nameof(key));
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
    }

    public Task SetSecretAsync(string key, string value, CancellationToken cancellationToken)
    {
        Validate(key, cancellationToken);
        ArgumentNullException.ThrowIfNull(value);
        if (Utf8.GetByteCount(value) > MaximumBytes) throw new ArgumentException("Secret is too large.", nameof(value));
        byte[] bytes = Utf8.GetBytes(value);
        try
        {
            using var cf = new Values();
            var query = cf.Query(key);
            var data = cf.Data(bytes);
            int status = SecItemUpdate(query, cf.Dictionary((Constants.ValueData, data)));
            if (status == NotFound)
            {
                status = SecItemAdd(cf.Query(key, (Constants.ValueData, data)), 0);
                if (status == Duplicate) status = SecItemUpdate(query, cf.Dictionary((Constants.ValueData, data)));
            }
            Check(status, "write");
            return Task.CompletedTask;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken)
    {
        Validate(key, cancellationToken);
        using var cf = new Values();
        int status = SecItemCopyMatching(cf.Query(key, (Constants.ReturnData, Constants.True)), out nint result);
        if (status == NotFound) return Task.FromResult<string?>(null);
        Check(status, "read");
        if (result == 0) throw new InvalidDataException("Keychain returned no data.");
        try
        {
            if (CFGetTypeID(result) != CFDataGetTypeID()) throw new InvalidDataException("Keychain returned an unexpected item type.");
            nint length = CFDataGetLength(result);
            if (length < 0 || length > MaximumBytes) throw new InvalidDataException("Stored credential is too large.");
            byte[] bytes = new byte[(int)length];
            try
            {
                if (bytes.Length > 0) Marshal.Copy(CFDataGetBytePtr(result), bytes, 0, bytes.Length);
                try { return Task.FromResult<string?>(Utf8.GetString(bytes)); }
                catch (DecoderFallbackException ex) { throw new InvalidDataException("Stored credential is not valid UTF-8.", ex); }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CFRelease(result); }
    }

    public Task<bool> DeleteSecretAsync(string key, CancellationToken cancellationToken)
    {
        Validate(key, cancellationToken);
        using var cf = new Values();
        int status = SecItemDelete(cf.Query(key));
        if (status == NotFound) return Task.FromResult(false);
        Check(status, "delete");
        return Task.FromResult(true);
    }

    private static void Check(int status, string operation)
    {
        if (status != 0) throw new IOException($"Keychain {operation} failed (OSStatus {status}).");
    }

    private static class Constants
    {
        private static readonly nint Library = NativeLibrary.Load(Security);
        private static readonly nint Core = NativeLibrary.Load(Foundation);
        private static nint Read(nint library, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
        public static readonly nint Class = Read(Library, "kSecClass");
        public static readonly nint GenericPassword = Read(Library, "kSecClassGenericPassword");
        public static readonly nint Service = Read(Library, "kSecAttrService");
        public static readonly nint Account = Read(Library, "kSecAttrAccount");
        public static readonly nint ValueData = Read(Library, "kSecValueData");
        public static readonly nint ReturnData = Read(Library, "kSecReturnData");
        public static readonly nint True = Read(Core, "kCFBooleanTrue");
    }

    // Dictionaries do not retain their entries. Keep all created CF objects alive
    // until the Security call completes, then release them in reverse order.
    private sealed class Values : IDisposable
    {
        private readonly List<nint> owned = [];
        private nint Own(nint value)
        {
            if (value == 0) throw new OutOfMemoryException("Core Foundation allocation failed.");
            owned.Add(value);
            return value;
        }
        private nint String(string value)
        {
            byte[] bytes = Utf8.GetBytes(value);
            return Own(CFStringCreateWithBytes(0, bytes, bytes.Length, 0x08000100, false));
        }
        public nint Data(byte[] bytes) => Own(CFDataCreate(0, bytes, bytes.Length));
        public nint Dictionary(params (nint Key, nint Value)[] pairs) =>
            Own(CFDictionaryCreate(0, pairs.Select(p => p.Key).ToArray(), pairs.Select(p => p.Value).ToArray(), pairs.Length, 0, 0));
        public nint Query(string key, params (nint Key, nint Value)[] extra) =>
            Dictionary([(Constants.Class, Constants.GenericPassword), (Constants.Service, String("Axis")),
                (Constants.Account, String(key)), .. extra]);
        public void Dispose()
        {
            for (int i = owned.Count - 1; i >= 0; i--) CFRelease(owned[i]);
            owned.Clear();
        }
    }

    [DllImport(Security)] private static extern int SecItemAdd(nint attributes, nint result);
    [DllImport(Security)] private static extern int SecItemUpdate(nint query, nint attributes);
    [DllImport(Security)] private static extern int SecItemCopyMatching(nint query, out nint result);
    [DllImport(Security)] private static extern int SecItemDelete(nint query);
    [DllImport(Foundation)] private static extern nint CFStringCreateWithBytes(nint allocator, byte[] bytes, nint length,
        uint encoding, [MarshalAs(UnmanagedType.I1)] bool external);
    [DllImport(Foundation)] private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [DllImport(Foundation)] private static extern nint CFDictionaryCreate(nint allocator, nint[] keys, nint[] values,
        nint count, nint keyCallbacks, nint valueCallbacks);
    [DllImport(Foundation)] private static extern nuint CFGetTypeID(nint value);
    [DllImport(Foundation)] private static extern nuint CFDataGetTypeID();
    [DllImport(Foundation)] private static extern nint CFDataGetLength(nint data);
    [DllImport(Foundation)] private static extern nint CFDataGetBytePtr(nint data);
    [DllImport(Foundation)] private static extern void CFRelease(nint value);
}
