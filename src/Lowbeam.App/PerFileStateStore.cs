using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lowbeam.App;

internal sealed record PerFileMediaState(
    string MediaPath,
    long LastPositionMilliseconds,
    long DurationMilliseconds,
    double PlaybackRate,
    PictureLook? Look,
    double AudioDelaySeconds,
    double SubtitleDelaySeconds,
    double SubtitleScale,
    string? LutPath,
    double LutStrength,
    DateTimeOffset UpdatedAtUtc);

internal sealed record PerFileStoreData(
    bool AutoResumeEnabled,
    Dictionary<string, PerFileMediaState> Entries);

/// <summary>
/// Persists per-file playback position, speed, Look sliders, LUT, and audio/subtitle timing offsets
/// across all open paths (Explorer, drag-drop, Open File, Library, Up Next, History).
/// Capped at 1,000 most recently accessed files via LRU eviction.
/// </summary>
internal sealed class PerFileStateStore
{
    private const int MaxEntries = 1000;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _gate = new();
    private readonly string _path;
    private PerFileStoreData _cache;

    internal PerFileStateStore(string? customPath = null)
    {
        _path = customPath ?? Path.Combine(LowbeamPaths.AppDataRoot, "per-file-state.json");
        _cache = LoadCore();
    }

    internal bool AutoResumeEnabled
    {
        get { lock (_gate) return _cache.AutoResumeEnabled; }
        set
        {
            lock (_gate)
            {
                if (_cache.AutoResumeEnabled == value) return;
                _cache = _cache with { AutoResumeEnabled = value };
                SaveLocked();
            }
        }
    }

    internal PerFileMediaState? TryGet(string mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) return null;
        string key = NormalizeKey(mediaPath);
        lock (_gate)
        {
            return _cache.Entries.TryGetValue(key, out PerFileMediaState? state) ? state : null;
        }
    }

    internal long? TryGetResumePositionMs(string mediaPath)
    {
        if (!AutoResumeEnabled) return null;
        PerFileMediaState? state = TryGet(mediaPath);
        if (state is null || state.LastPositionMilliseconds < 3_000) return null;
        // If user finished the last 2% (or final 10 seconds), start fresh from 0 instead of EOF.
        if (state.DurationMilliseconds > 15_000 &&
            state.LastPositionMilliseconds >= state.DurationMilliseconds - Math.Max(10_000, state.DurationMilliseconds / 50))
        {
            return null;
        }
        return state.LastPositionMilliseconds;
    }

    internal void Upsert(PerFileMediaState state)
    {
        if (string.IsNullOrWhiteSpace(state.MediaPath)) return;
        string key = NormalizeKey(state.MediaPath);
        lock (_gate)
        {
            _cache.Entries[key] = state with { MediaPath = key, UpdatedAtUtc = DateTimeOffset.UtcNow };
            if (_cache.Entries.Count > MaxEntries)
            {
                foreach (string oldKey in _cache.Entries
                    .OrderBy(kv => kv.Value.UpdatedAtUtc)
                    .Take(_cache.Entries.Count - MaxEntries)
                    .Select(kv => kv.Key)
                    .ToArray())
                {
                    _cache.Entries.Remove(oldKey);
                }
            }
            SaveLocked();
        }
    }

    private static string NormalizeKey(string path)
    {
        try { return Path.GetFullPath(path).Trim(); }
        catch { return path.Trim(); }
    }

    private PerFileStoreData LoadCore()
    {
        try
        {
            if (File.Exists(_path))
            {
                PerFileStoreData? parsed = JsonSerializer.Deserialize<PerFileStoreData>(File.ReadAllText(_path), JsonOptions);
                if (parsed is not null)
                {
                    Dictionary<string, PerFileMediaState> map = new(StringComparer.OrdinalIgnoreCase);
                    if (parsed.Entries is not null)
                    {
                        foreach (var kv in parsed.Entries)
                        {
                            map[kv.Key] = kv.Value;
                        }
                    }
                    return new PerFileStoreData(parsed.AutoResumeEnabled, map);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new PerFileStoreData(AutoResumeEnabled: true, new Dictionary<string, PerFileMediaState>(StringComparer.OrdinalIgnoreCase));
    }

    private void SaveLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            DurableFile.WriteAllTextAtomic(_path, JsonSerializer.Serialize(_cache, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
