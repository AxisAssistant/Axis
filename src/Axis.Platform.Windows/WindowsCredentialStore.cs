using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Windows;

/// <summary>Stores Axis secrets as generic credentials for the current Windows user.</summary>
public sealed class WindowsCredentialStore : ICredentialStore
{
    private const uint GenericCredential = 1;
    private const uint PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaximumCredentialBlobBytes = 5 * 512;
    private const int MaximumTargetNameLength = 32767;
    private const string TargetPrefix = "Axis:";
    private static readonly UnicodeEncoding StrictUnicode = new(false, false, true);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public string CapabilityName => "credential_store";

    public PlatformCapabilityAvailability GetAvailability() => OperatingSystem.IsWindows()
        ? PlatformCapabilityAvailability.Available()
        : PlatformCapabilityAvailability.Unavailable("The Windows Credential Manager is only available on Windows.");

    public Task SetSecretAsync(string key, string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetName = GetTargetName(key);
        ArgumentNullException.ThrowIfNull(value);
        EnsureWindows();

        var secretBytes = StrictUnicode.GetBytes(value);
        if (secretBytes.Length > MaximumCredentialBlobBytes)
        {
            CryptographicOperations.ZeroMemory(secretBytes);
            throw new ArgumentException($"Secret exceeds the Windows Credential Manager limit of {MaximumCredentialBlobBytes} bytes when encoded as UTF-16.", nameof(value));
        }

        IntPtr blob = IntPtr.Zero;
        IntPtr targetNamePointer = IntPtr.Zero;
        try
        {
            targetNamePointer = Marshal.StringToHGlobalUni(targetName);
            if (secretBytes.Length > 0)
            {
                blob = Marshal.AllocHGlobal(secretBytes.Length);
                Marshal.Copy(secretBytes, 0, blob, secretBytes.Length);
            }

            var credential = new NativeCredential
            {
                Type = GenericCredential,
                TargetName = targetNamePointer,
                CredentialBlobSize = checked((uint)secretBytes.Length),
                CredentialBlob = blob,
                Persist = PersistLocalMachine
            };

            cancellationToken.ThrowIfCancellationRequested();
            if (!CredWriteW(ref credential, 0))
                throw NativeFailure("write");

            return Task.CompletedTask;
        }
        finally
        {
            if (blob != IntPtr.Zero)
            {
                ZeroMemory(blob, secretBytes.Length);
                Marshal.FreeHGlobal(blob);
            }
            if (targetNamePointer != IntPtr.Zero)
                Marshal.FreeHGlobal(targetNamePointer);
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetName = GetTargetName(key);
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();

        if (!CredReadW(targetName, GenericCredential, 0, out var credentialPointer))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound)
                return Task.FromResult<string?>(null);
            throw NativeFailure("read", error);
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
            if (credential.CredentialBlobSize > MaximumCredentialBlobBytes)
                throw new InvalidDataException("The stored Axis credential exceeds the supported Windows Credential Manager limit.");
            if ((credential.CredentialBlobSize & 1) != 0)
                throw new InvalidDataException("The stored Axis credential is not valid UTF-16 data.");

            var secretBytes = new byte[checked((int)credential.CredentialBlobSize)];
            try
            {
                if (secretBytes.Length > 0)
                {
                    if (credential.CredentialBlob == IntPtr.Zero)
                        throw new InvalidDataException("The stored Axis credential has no data buffer.");
                    Marshal.Copy(credential.CredentialBlob, secretBytes, 0, secretBytes.Length);
                }

                try
                {
                    return Task.FromResult<string?>(StrictUnicode.GetString(secretBytes));
                }
                catch (DecoderFallbackException exception)
                {
                    throw new InvalidDataException("The stored Axis credential is not valid UTF-16 data.", exception);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secretBytes);
            }
        }
        finally
        {
            try
            {
                ZeroCredentialBlob(credentialPointer);
            }
            finally
            {
                CredFree(credentialPointer);
            }
        }
    }

    public Task<bool> DeleteSecretAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetName = GetTargetName(key);
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();

        if (CredDeleteW(targetName, GenericCredential, 0))
            return Task.FromResult(true);

        var error = Marshal.GetLastPInvokeError();
        if (error == ErrorNotFound)
            return Task.FromResult(false);
        throw NativeFailure("delete", error);
    }

    private static string GetTargetName(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Contains('\0'))
            throw new ArgumentException("Credential keys cannot contain a null character.", nameof(key));

        var keyByteCount = StrictUtf8.GetByteCount(key);
        if (keyByteCount > (MaximumTargetNameLength - TargetPrefix.Length) / 2)
            throw new ArgumentException("Credential key is too long for Windows Credential Manager.", nameof(key));

        var keyBytes = StrictUtf8.GetBytes(key);
        return TargetPrefix + Convert.ToHexString(keyBytes);
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The Windows Credential Manager is only available on Windows.");
    }

    private static Win32Exception NativeFailure(string operation, int? error = null)
    {
        var code = error ?? Marshal.GetLastPInvokeError();
        return new Win32Exception(code, $"Windows Credential Manager failed to {operation} an Axis credential (Windows error {code}).");
    }

    private static void ZeroMemory(IntPtr buffer, int length)
    {
        for (var index = 0; index < length; index++)
            Marshal.WriteByte(buffer, index, 0);
    }

    private static void ZeroCredentialBlob(IntPtr credentialPointer)
    {
        if (credentialPointer == IntPtr.Zero)
            return;

        var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
        if (credential.CredentialBlob != IntPtr.Zero && credential.CredentialBlobSize <= MaximumCredentialBlobBytes)
            ZeroMemory(credential.CredentialBlob, checked((int)credential.CredentialBlobSize));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW([In] ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string targetName, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}
