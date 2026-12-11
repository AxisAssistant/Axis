#if WINDOWS
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Axis.Core.Tests;

/// <summary>Writes raw credential blobs so Windows credential-store corruption handling can be tested.</summary>
internal static class WindowsCredentialStoreTestData
{
    private const uint GenericCredential = 1;
    private const uint PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const string TargetPrefix = "Axis:";

    public static void WriteRaw(string key, byte[] blob)
    {
        var targetName = Marshal.StringToHGlobalUni(GetTargetName(key));
        var blobPointer = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, blobPointer, blob.Length);
            var credential = new NativeCredential
            {
                Type = GenericCredential,
                TargetName = targetName,
                CredentialBlobSize = checked((uint)blob.Length),
                CredentialBlob = blobPointer,
                Persist = PersistLocalMachine
            };

            if (!CredWriteW(ref credential, 0))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
            for (var index = 0; index < blob.Length; index++)
                Marshal.WriteByte(blobPointer, index, 0);
            Marshal.FreeHGlobal(blobPointer);
            Marshal.FreeHGlobal(targetName);
        }
    }

    public static void DeleteRaw(string key)
    {
        if (CredDeleteW(GetTargetName(key), GenericCredential, 0))
            return;

        var error = Marshal.GetLastPInvokeError();
        if (error != ErrorNotFound)
            throw new System.ComponentModel.Win32Exception(error);
    }

    public static bool ExistsUsingLowercaseTarget(string key)
    {
        var lowercaseTargetName = GetTargetName(key).ToLowerInvariant();
        if (!CredReadW(lowercaseTargetName, GenericCredential, 0, out var credential))
            return false;

        CredFree(credential);
        return true;
    }

    private static string GetTargetName(string key) => TargetPrefix + Convert.ToHexString(Encoding.UTF8.GetBytes(key));

    [StructLayout(LayoutKind.Sequential)]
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

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string targetName, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}
#endif
