using System.IO;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record CachePruneReport(long BytesBefore, long BytesAfter, long BytesFreed, int EntriesRemoved);

internal sealed record CacheSettings(long MaxCacheBytes = LowbeamCacheManager.DefaultMaxBytes);

/// <summary>
/// Global LRU cache manager across %LOCALAPPDATA%\Lowbeam\ caches (music_off stems, voice_rescue,
/// SamAudioCache, Siglip2Cache, Transcription\Cache, Transcription\HardToHear, Cache\Scenes,
/// Cache\Shaders, and stale Jobs\* folders). Strictly exempts Transcription\Locked (saved user subs).
/// </summary>
internal static class LowbeamCacheManager
{
    internal const long DefaultMaxBytes = 8L * 1024 * 1024 * 1024; // 8 GB default cap
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string SettingsPath => Path.Combine(LowbeamPaths.AppDataRoot, "cache-settings.json");

    internal static long GetMaxCacheBytes()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                CacheSettings? s = JsonSerializer.Deserialize<CacheSettings>(File.ReadAllText(SettingsPath), JsonOptions);
                if (s is not null && s.MaxCacheBytes >= 512L * 1024 * 1024)
                {
                    return s.MaxCacheBytes;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return DefaultMaxBytes;
    }

    internal static void SetMaxCacheBytes(long maxBytes)
    {
        long clamped = Math.Clamp(maxBytes, 512L * 1024 * 1024, 128L * 1024 * 1024 * 1024);
        Directory.CreateDirectory(LowbeamPaths.AppDataRoot);
        DurableFile.WriteAllTextAtomic(SettingsPath, JsonSerializer.Serialize(new CacheSettings(clamped), JsonOptions));
    }

    internal static IReadOnlyList<string> GetManagedCacheRoots(string? appDataRoot = null)
    {
        string root = appDataRoot ?? LowbeamPaths.AppDataRoot;
        return
        [
            Path.Combine(root, "cache", "music_off"),
            Path.Combine(root, "cache", "voice_rescue"),
            Path.Combine(root, "cache", "audio_pipeline"),
            Path.Combine(root, "SamAudioCache"),
            Path.Combine(root, "Siglip2Cache"),
            Path.Combine(root, "Transcription", "Cache"),
            Path.Combine(root, "Transcription", "HardToHear"),
            Path.Combine(root, "Cache", "Scenes"),
            Path.Combine(root, "Cache", "Shaders"),
            Path.Combine(root, "Cache", "Heatmap"),
            Path.Combine(root, "Similarity", "Jobs"),
            Path.Combine(root, "EnhancedCopies", "Jobs"),
            Path.Combine(root, "Jobs")
        ];
    }

    internal static bool IsProtectedPath(string fullPath, string? appDataRoot = null)
    {
        string root = Path.GetFullPath(appDataRoot ?? LowbeamPaths.AppDataRoot);
        string lockedDir = Path.GetFullPath(Path.Combine(root, "Transcription", "Locked"));
        string norm = Path.GetFullPath(fullPath);
        return norm.Equals(lockedDir, StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith(lockedDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static long ComputeTotalCacheBytes(string? appDataRoot = null)
    {
        long total = 0;
        foreach (string dir in GetManagedCacheRoots(appDataRoot))
        {
            if (!Directory.Exists(dir) || IsProtectedPath(dir, appDataRoot)) continue;
            total += SafeDirSize(dir);
        }
        return total;
    }

    internal static CachePruneReport PruneToBudget(long? maxBytesOverride = null, string? appDataRoot = null, TimeSpan? minAgeForJobs = null)
    {
        long maxBytes = maxBytesOverride ?? GetMaxCacheBytes();
        TimeSpan jobGrace = minAgeForJobs ?? TimeSpan.FromMinutes(30);
        DateTime cutoffUtc = DateTime.UtcNow - jobGrace;

        List<(string Path, bool IsDirectory, long Bytes, DateTime LastTouchUtc)> entries = [];
        long totalBefore = 0;

        foreach (string rootDir in GetManagedCacheRoots(appDataRoot))
        {
            if (!Directory.Exists(rootDir) || IsProtectedPath(rootDir, appDataRoot)) continue;
            bool isJobsRoot = rootDir.EndsWith(Path.DirectorySeparatorChar + "Jobs", StringComparison.OrdinalIgnoreCase);

            try
            {
                foreach (string sub in Directory.EnumerateDirectories(rootDir))
                {
                    if (IsProtectedPath(sub, appDataRoot)) continue;
                    (long sz, DateTime touch) = MeasureDirectory(sub);
                    totalBefore += sz;
                    if (isJobsRoot && touch > cutoffUtc) continue; // Don't delete active in-flight job dirs
                    entries.Add((sub, true, sz, touch));
                }
                foreach (string file in Directory.EnumerateFiles(rootDir))
                {
                    if (IsProtectedPath(file, appDataRoot)) continue;
                    try
                    {
                        FileInfo fi = new(file);
                        long sz = fi.Length;
                        DateTime touch = fi.LastWriteTimeUtc > fi.LastAccessTimeUtc ? fi.LastWriteTimeUtc : fi.LastAccessTimeUtc;
                        totalBefore += sz;
                        if (isJobsRoot && touch > cutoffUtc) continue;
                        entries.Add((file, false, sz, touch));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        if (totalBefore <= maxBytes)
        {
            return new CachePruneReport(totalBefore, totalBefore, 0, 0);
        }

        long current = totalBefore;
        long freed = 0;
        int removed = 0;
        foreach (var item in entries.OrderBy(e => e.LastTouchUtc))
        {
            if (current <= maxBytes) break;
            if (IsProtectedPath(item.Path, appDataRoot)) continue;
            try
            {
                if (item.IsDirectory)
                {
                    if (Directory.Exists(item.Path))
                    {
                        Directory.Delete(item.Path, recursive: true);
                        current -= item.Bytes;
                        freed += item.Bytes;
                        removed++;
                    }
                }
                else if (File.Exists(item.Path))
                {
                    File.Delete(item.Path);
                    current -= item.Bytes;
                    freed += item.Bytes;
                    removed++;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        if (removed > 0)
        {
            LowbeamLog.Job("CachePrune", $"Removed {removed} old cache items, freed {freed / (1024.0 * 1024.0):0.1} MB (now {Math.Max(0, current) / (1024.0 * 1024.0):0.1} MB / cap {maxBytes / (1024.0 * 1024.0):0.0} MB)");
        }
        return new CachePruneReport(totalBefore, Math.Max(0, current), freed, removed);
    }

    internal static CachePruneReport ClearAllCaches(string? appDataRoot = null)
        => PruneToBudget(maxBytesOverride: 0, appDataRoot: appDataRoot, minAgeForJobs: TimeSpan.FromMinutes(1));

    internal static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024.0):0.1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes} B";
    }

    private static long SafeDirSize(string dir)
    {
        long sum = 0;
        try
        {
            foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return sum;
    }

    private static (long Size, DateTime LastTouchUtc) MeasureDirectory(string dir)
    {
        long sum = 0;
        DateTime latest = DateTime.MinValue;
        try
        {
            latest = Directory.GetLastWriteTimeUtc(dir);
            foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    FileInfo fi = new(f);
                    sum += fi.Length;
                    if (fi.LastWriteTimeUtc > latest) latest = fi.LastWriteTimeUtc;
                }
                catch { }
            }
        }
        catch { }
        return (sum, latest);
    }
}
