using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SealForge.Cli;

public interface ICredentialStore
{
    bool IsSupported { get; }
    string? Read(Uri serverBaseUri);
    void Write(Uri serverBaseUri, string apiKey);
    void Delete(Uri serverBaseUri);
}

public sealed class WindowsCredentialStore : ICredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaxCredentialBlobBytes = 5 * 512;

    public bool IsSupported => OperatingSystem.IsWindows();

    public string? Read(Uri serverBaseUri)
    {
        EnsureWindows();
        var target = CredentialTarget(serverBaseUri);
        if (!CredReadW(target, CredTypeGeneric, 0, out var credentialPtr))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return null;
            throw new CliConfigurationException($"Windows Credential Manager read failed (Win32 error {error}).");
        }
        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPtr);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0 || credential.CredentialBlobSize > MaxCredentialBlobBytes)
                throw new CliConfigurationException("Stored API credential is empty or invalid.");
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            try
            {
                return Encoding.Unicode.GetString(bytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            CredFree(credentialPtr);
        }
    }

    public void Write(Uri serverBaseUri, string apiKey)
    {
        EnsureWindows();
        if (string.IsNullOrEmpty(apiKey)) throw new ArgumentException("API key is required.", nameof(apiKey));
        var target = CredentialTarget(serverBaseUri);
        var bytes = Encoding.Unicode.GetBytes(apiKey);
        if (bytes.Length == 0 || bytes.Length > MaxCredentialBlobBytes)
            throw new CliConfigurationException("API key is too large for Windows Credential Manager.");

        var blobPtr = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blobPtr, bytes.Length);
            var credential = new NativeCredential
            {
                Flags = 0,
                Type = CredTypeGeneric,
                TargetName = target,
                Comment = "SealForge CLI API key",
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = null,
                UserName = null
            };
            if (!CredWriteW(ref credential, 0))
            {
                var error = Marshal.GetLastWin32Error();
                throw new CliConfigurationException($"Windows Credential Manager write failed (Win32 error {error}).");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Marshal.FreeHGlobal(blobPtr);
        }
    }

    public void Delete(Uri serverBaseUri)
    {
        EnsureWindows();
        var target = CredentialTarget(serverBaseUri);
        if (CredDeleteW(target, CredTypeGeneric, 0))
            return;
        var error = Marshal.GetLastWin32Error();
        if (error != ErrorNotFound)
            throw new CliConfigurationException($"Windows Credential Manager delete failed (Win32 error {error}).");
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new CliConfigurationException("Secure credential storage is only available on Windows.");
    }

    private static string CredentialTarget(Uri serverBaseUri)
    {
        var normalized = SealForge.Client.ServerEndpoint.Normalize(serverBaseUri);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized.AbsoluteUri));
        return "SealForge:" + Convert.ToHexString(digest).ToLowerInvariant();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeFileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public NativeFileTime LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);
}

public sealed class UnsupportedCredentialStore : ICredentialStore
{
    public bool IsSupported => false;
    public string? Read(Uri serverBaseUri) => throw new CliConfigurationException("Secure credential storage is not available.");
    public void Write(Uri serverBaseUri, string apiKey) => throw new CliConfigurationException("Secure credential storage is not available.");
    public void Delete(Uri serverBaseUri) => throw new CliConfigurationException("Secure credential storage is not available.");
}
