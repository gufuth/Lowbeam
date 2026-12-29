using System.Diagnostics;
using System.IO;
using System.Text;

namespace Lowbeam.App;

/// <summary>
/// Thread-safe, rotating local diagnostics logger under %LOCALAPPDATA%\Lowbeam\Logs.
/// Keeps jobs-YYYY-MM-DD.log, crash.log, and mpv.log capped (5 MB max per file, 5 backups / 14 days max)
/// so Lowbeam always leaves clear diagnostics without ever growing disk space unbounded.
/// </summary>
internal static class LowbeamLog
{
    private const long MaxFileBytes = 5L * 1024L * 1024L;
    private const int MaxBackups = 5;
    private const int MaxJobLogFiles = 14;
    private static readonly object Gate = new();
    private static int _prunedOnce;

    internal static string LogsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "Logs");

    internal static string CrashLogPath => Path.Combine(LogsDirectory, "crash.log");
    internal static string MpvLogPath => Path.Combine(LogsDirectory, "mpv.log");
    internal static string TodayJobsLogPath => Path.Combine(LogsDirectory, $"jobs-{DateTime.Now:yyyy-MM-dd}.log");

    internal static void Job(string category, string message)
    {
        WriteLine(TodayJobsLogPath, $"[{category}] {message}");
        if (Interlocked.Exchange(ref _prunedOnce, 1) == 0)
        {
            PruneOldJobLogs();
        }
    }

    internal static void JobFailure(string category, string summary, string? stderrTail = null, Exception? ex = null)
    {
        StringBuilder sb = new();
        sb.Append('[').Append(category).Append("] ERROR: ").Append(summary);
        if (!string.IsNullOrWhiteSpace(stderrTail))
        {
            sb.AppendLine().Append("  stderr: ").Append(stderrTail.Trim());
        }
        if (ex is not null)
        {
            sb.AppendLine().Append("  exception: ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
        }
        WriteLine(TodayJobsLogPath, sb.ToString());
    }

    internal static void Crash(string source, Exception? error)
    {
        string entry = $"[{source}]{Environment.NewLine}{error}{Environment.NewLine}";
        WriteLine(CrashLogPath, entry);
    }

    internal static void Mpv(IEnumerable<string> lines)
    {
        List<string> items = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (items.Count == 0)
        {
            return;
        }
        WriteLine(MpvLogPath, string.Join(Environment.NewLine, items));
    }

    internal static bool OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(LogsDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{LogsDirectory}\"") { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void WriteLine(string filePath, string message)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                RotateIfOversizeLocked(filePath);
                string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {message}{Environment.NewLine}";
                File.AppendAllText(filePath, line, Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void RotateIfOversizeLocked(string filePath)
    {
        try
        {
            FileInfo fi = new(filePath);
            if (!fi.Exists || fi.Length < MaxFileBytes)
            {
                return;
            }
            string oldest = $"{filePath}.{MaxBackups}";
            if (File.Exists(oldest))
            {
                File.Delete(oldest);
            }
            for (int i = MaxBackups - 1; i >= 1; i--)
            {
                string src = $"{filePath}.{i}";
                string dst = $"{filePath}.{i + 1}";
                if (File.Exists(src))
                {
                    File.Move(src, dst, overwrite: true);
                }
            }
            File.Move(filePath, $"{filePath}.1", overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void PruneOldJobLogs()
    {
        lock (Gate)
        {
            try
            {
                if (!Directory.Exists(LogsDirectory))
                {
                    return;
                }
                List<FileInfo> files = new DirectoryInfo(LogsDirectory)
                    .GetFiles("jobs-*.log*")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();
                for (int i = MaxJobLogFiles; i < files.Count; i++)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
