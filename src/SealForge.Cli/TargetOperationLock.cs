using System.Security.Cryptography;
using System.Text;

namespace SealForge.Cli;

/// <summary>
/// Holds an OS file lock keyed by the canonical target path for the whole asynchronous
/// signing operation. File handles are not thread-affine and are released by the OS if
/// the process exits, so a crashed process does not leave the target permanently locked.
/// </summary>
internal sealed class TargetOperationLock : IDisposable
{
    private static readonly object Gate = new();
    private static readonly HashSet<string> InProcess = new(StringComparer.Ordinal);

    private readonly string _key;
    private readonly FileStream _lockStream;
    private bool _disposed;

    private TargetOperationLock(string key, FileStream lockStream)
    {
        _key = key;
        _lockStream = lockStream;
    }

    public static TargetOperationLock Acquire(string canonicalPath)
    {
        var keyInput = OperatingSystem.IsWindows() ? canonicalPath.ToUpperInvariant() : canonicalPath;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyInput))).ToLowerInvariant();
        lock (Gate)
        {
            if (!InProcess.Add(key))
                throw new TargetLockBusyException("Another signing operation is already using this file.");
        }

        FileStream stream;
        try
        {
            var lockDirectory = Path.Combine(GetLockRoot(), "SealForge", "locks");
            Directory.CreateDirectory(lockDirectory);
            var lockPath = Path.Combine(lockDirectory, key + ".lock");
            try
            {
                stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.None);
            }
            catch (IOException ex) when (IsLockContention(ex))
            {
                throw new TargetLockBusyException("Another signing operation is already using this file.", ex);
            }
        }
        catch
        {
            lock (Gate) { InProcess.Remove(key); }
            throw;
        }
        return new TargetOperationLock(key, stream);
    }

    private static string GetLockRoot()
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localData))
            return localData;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
            return profile;
        return AppContext.BaseDirectory;
    }

    private static bool IsLockContention(IOException ex)
    {
        if (OperatingSystem.IsWindows())
        {
            var win32 = ex.HResult & 0xFFFF;
            return win32 is 32 or 33; // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        }
        return ex.HResult is 11 or 35; // EAGAIN/EWOULDBLOCK on Linux and macOS
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _lockStream.Dispose();
        }
        finally
        {
            lock (Gate) { InProcess.Remove(_key); }
        }
    }
}

internal sealed class TargetLockBusyException : IOException
{
    public TargetLockBusyException(string message, Exception? inner = null) : base(message, inner) { }
}
