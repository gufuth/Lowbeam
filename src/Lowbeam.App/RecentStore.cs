using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lowbeam.App;

internal sealed record StudioRecentItem(
    Guid Id,
    string MediaPath,
    string? SubtitlePath,
    long FileLength,
    DateTimeOffset LastWriteTimeUtc,
    DateTimeOffset LastOpenedAt,
    long LastPositionMilliseconds,
    long? TotalTimeMilliseconds,
    bool WasPlaying)
{
    [JsonIgnore]
    public string DisplayName => Path.GetFileName(MediaPath);

    [JsonIgnore]
    public string FolderName => Path.GetFileName(Path.GetDirectoryName(MediaPath)) ?? "Local media";

    [JsonIgnore]
    public PlaylistItemAvailability Availability
    {
        get
        {
            try
            {
                FileInfo file = new(MediaPath);
                if (!file.Exists)
                {
                    return PlaylistItemAvailability.Missing;
                }

                return file.Length == FileLength && file.LastWriteTimeUtc == LastWriteTimeUtc.UtcDateTime
                    ? PlaylistItemAvailability.Ready
                    : PlaylistItemAvailability.Changed;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return PlaylistItemAvailability.Missing;
            }
        }
    }

    [JsonIgnore]
    public string AvailabilityLabel => Availability switch
    {
        PlaylistItemAvailability.Ready => "READY",
        PlaylistItemAvailability.Missing => "MISSING",
        PlaylistItemAvailability.Changed => "CHANGED",
        _ => "UNKNOWN"
    };

    [JsonIgnore]
    public string LastOpenedLabel
    {
        get
        {
            DateTimeOffset local = LastOpenedAt.ToLocalTime();
            DateTimeOffset now = DateTimeOffset.Now;
            if (local.Date == now.Date)
            {
                return $"Today · {local:t}";
            }

            if (local.Date == now.Date.AddDays(-1))
            {
                return $"Yesterday · {local:t}";
            }

            return local.ToString("MMM d · h:mm tt", System.Globalization.CultureInfo.CurrentCulture);
        }
    }

    [JsonIgnore]
    public string ResumeLabel => LastPositionMilliseconds >= 3_000
        ? $"Resume at {FormatTime(LastPositionMilliseconds)}"
        : "From beginning";

    [JsonIgnore]
    public string ProgressLabel => TotalTimeMilliseconds is > 0
        ? $"{FormatTime(LastPositionMilliseconds)} / {FormatTime(TotalTimeMilliseconds.Value)}"
        : FormatTime(LastPositionMilliseconds);

    private static string FormatTime(long milliseconds)
    {
        TimeSpan time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }
}

internal sealed record StudioRecentCatalog(
    int SchemaVersion,
    IReadOnlyList<StudioRecentItem> Items,
    DateTimeOffset SavedAt);

internal sealed class RecentStore
{
    private const int CurrentSchemaVersion = 1;
    private const int MaximumItems = 50;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal RecentStore(string? directoryPath = null)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        DirectoryPath = directoryPath ?? Path.Combine(localAppData, "Lowbeam");
        StatePath = Path.Combine(DirectoryPath, "recent.json");
    }

    internal string DirectoryPath { get; }

    internal string StatePath { get; }
    private bool _lastLoadFailed;

    internal IReadOnlyList<StudioRecentItem> TryLoad()
    {
        _lastLoadFailed = false;
        try
        {
            string? json = DurableFile.ReadAllTextLocked(StatePath, out bool exists, out Exception? readError);
            if (readError is not null)
            {
                _lastLoadFailed = true;
                return Array.Empty<StudioRecentItem>();
            }
            if (!exists || json is null)
            {
                return Array.Empty<StudioRecentItem>();
            }

            StudioRecentCatalog? catalog = JsonSerializer.Deserialize<StudioRecentCatalog>(
                json,
                JsonOptions);
            if (catalog is not { SchemaVersion: CurrentSchemaVersion } || catalog.Items is null)
            {
                return Array.Empty<StudioRecentItem>();
            }

            HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
            List<StudioRecentItem> items = [];
            foreach (StudioRecentItem item in catalog.Items.OrderByDescending(item => item.LastOpenedAt))
            {
                if (item.Id == Guid.Empty || string.IsNullOrWhiteSpace(item.MediaPath))
                {
                    continue;
                }

                string mediaPath;
                try
                {
                    mediaPath = Path.GetFullPath(item.MediaPath);
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                {
                    continue;
                }

                if (!paths.Add(mediaPath))
                {
                    continue;
                }

                string? subtitlePath = NormalizeOptionalPath(item.SubtitlePath);
                items.Add(item with
                {
                    MediaPath = mediaPath,
                    SubtitlePath = subtitlePath,
                    LastPositionMilliseconds = Math.Max(0, item.LastPositionMilliseconds),
                    TotalTimeMilliseconds = item.TotalTimeMilliseconds is > 0 ? item.TotalTimeMilliseconds : null
                });
                if (items.Count == MaximumItems)
                {
                    break;
                }
            }

            return items;
        }
        catch (JsonException)
        {
            DurableFile.QuarantineCorruptFile(StatePath);
            return Array.Empty<StudioRecentItem>();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _lastLoadFailed = true;
            return Array.Empty<StudioRecentItem>();
        }
    }

    internal void Save(IEnumerable<StudioRecentItem> items)
    {
        if (_lastLoadFailed && File.Exists(StatePath))
        {
            DurableFile.QuarantineCorruptFile(StatePath);
        }
        StudioRecentCatalog catalog = new(
            CurrentSchemaVersion,
            items.OrderByDescending(item => item.LastOpenedAt).Take(MaximumItems).ToArray(),
            DateTimeOffset.UtcNow);
        DurableFile.WriteAllTextAtomic(StatePath, JsonSerializer.Serialize(catalog, JsonOptions));
        _lastLoadFailed = false;
    }

    internal static StudioRecentItem RecordOpen(
        StudioRecentItem? existing,
        string mediaPath,
        string? subtitlePath,
        long lastPositionMilliseconds,
        long? totalTimeMilliseconds,
        bool wasPlaying,
        DateTimeOffset? openedAt = null)
    {
        string fullPath = Path.GetFullPath(mediaPath);
        FileInfo file = new(fullPath);
        if (!file.Exists)
        {
            throw new FileNotFoundException("Recent media must exist when it is opened.", fullPath);
        }

        return new StudioRecentItem(
            existing?.Id ?? Guid.NewGuid(),
            fullPath,
            NormalizeOptionalPath(subtitlePath),
            file.Length,
            file.LastWriteTimeUtc,
            openedAt ?? DateTimeOffset.UtcNow,
            Math.Max(0, lastPositionMilliseconds),
            totalTimeMilliseconds is > 0 ? totalTimeMilliseconds : null,
            wasPlaying);
    }

    internal static StudioRecentItem UpdateProgress(
        StudioRecentItem existing,
        long lastPositionMilliseconds,
        long? totalTimeMilliseconds,
        bool wasPlaying) => existing with
        {
            LastPositionMilliseconds = Math.Max(0, lastPositionMilliseconds),
            TotalTimeMilliseconds = totalTimeMilliseconds is > 0 ? totalTimeMilliseconds : existing.TotalTimeMilliseconds,
            WasPlaying = wasPlaying
        };

    internal static StudioRecentItem Relink(
        StudioRecentItem existing,
        string replacementPath,
        string? subtitlePath)
    {
        string fullPath = Path.GetFullPath(replacementPath);
        FileInfo file = new(fullPath);
        if (!file.Exists)
        {
            throw new FileNotFoundException("The replacement media file was not found.", fullPath);
        }

        if (file.Length != existing.FileLength)
        {
            throw new InvalidDataException("The selected file size does not match the saved media identity.");
        }

        return existing with
        {
            MediaPath = fullPath,
            SubtitlePath = NormalizeOptionalPath(subtitlePath),
            FileLength = file.Length,
            LastWriteTimeUtc = file.LastWriteTimeUtc
        };
    }

    private static string? NormalizeOptionalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
