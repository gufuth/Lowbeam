using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Lowbeam.App;

/// <summary>
/// Cross-process locked, atomic file I/O for JSON stores so multiple simultaneous Lowbeam
/// instances never race or clobber playlists, bookmarks, history, or session state.
/// </summary>
internal static class DurableFile
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);

    internal static void WriteAllText(string path, string text)
    {
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    internal static T WithFileLock<T>(string path, Func<T> action)
    {
        string fullPath = Path.GetFullPath(path).ToLowerInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)));
        string mutexName = @"Local\LowbeamStore_" + hash[..24];
        using Mutex mutex = new(false, mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(LockTimeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                throw new IOException($"Timed out waiting for store lock on {Path.GetFileName(path)}.");
            }

            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
            }
        }
    }

    internal static void WithFileLock(string path, Action action) =>
        WithFileLock(path, () => { action(); return 0; });

    internal static void WriteAllTextAtomic(string path, string text)
    {
        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        WithFileLock(fullPath, () =>
        {
            string temp = $"{fullPath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try
            {
                WriteAllText(temp, text);
                File.Move(temp, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch (IOException) { }
                }
            }
        });
    }

    internal static string? ReadAllTextLocked(string path, out bool exists, out Exception? error)
    {
        string fullPath = Path.GetFullPath(path);
        try
        {
            return WithFileLock(fullPath, () =>
            {
                if (!File.Exists(fullPath))
                {
                    return (Content: (string?)null, Exists: false, Error: (Exception?)null);
                }

                return (Content: File.ReadAllText(fullPath), Exists: true, Error: (Exception?)null);
            }) is var res
                ? AssignOut(res, out exists, out error)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            exists = File.Exists(fullPath);
            error = ex;
            return null;
        }
    }

    private static string? AssignOut((string? Content, bool Exists, Exception? Error) res, out bool exists, out Exception? error)
    {
        exists = res.Exists;
        error = res.Error;
        return res.Content;
    }

    internal static void QuarantineCorruptFile(string path)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
            {
                return;
            }
            WithFileLock(fullPath, () =>
            {
                if (!File.Exists(fullPath))
                {
                    return;
                }
                string backup = $"{fullPath}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Copy(fullPath, backup, overwrite: true);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
