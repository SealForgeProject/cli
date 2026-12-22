using System.Security.Cryptography;
using System.Text;

namespace SealForge.Cli;

/// <summary>
/// Prevents concurrent CLI processes from signing and replacing the same target path.
/// Uses an in-process set plus a named OS mutex keyed by a hash of the canonical path.
/// </summary>
internal sealed class TargetOperationLock : IDisposable
{
    private static readonly object Gate = new();
    private static readonly HashSet<string> InProcess = new(StringComparer.Ordinal);

    private readonly string _key;
    private readonly Mutex _mutex;
    private bool _disposed;

    private TargetOperationLock(string key, Mutex mutex)
    {
        _key = key;
        _mutex = mutex;
    }

    public static TargetOperationLock Acquire(string canonicalPath)
    {
        var keyInput = OperatingSystem.IsWindows() ? canonicalPath.ToUpperInvariant() : canonicalPath;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyInput))).ToLowerInvariant();
        lock (Gate)
        {
            if (!InProcess.Add(key))
                throw new IOException("Another signing operation is already using this file.");
        }

        Mutex? mutex = null;
        var acquired = false;
        try
        {
            mutex = new Mutex(false, "SealForgeCli_" + key);
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
                throw new IOException("Another signing operation is already using this file.");
            return new TargetOperationLock(key, mutex);
        }
        catch
        {
            if (acquired)
            {
                try { mutex!.ReleaseMutex(); } catch { }
            }
            mutex?.Dispose();
            lock (Gate) { InProcess.Remove(key); }
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _mutex.ReleaseMutex(); } catch { }
        _mutex.Dispose();
        lock (Gate) { InProcess.Remove(_key); }
    }
}
