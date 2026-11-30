using System.IO;
using System.Text.Json;

namespace Lowbeam.App;

internal sealed record StudioBookmark(
    Guid Id,
    string MediaPath,
    long MediaBytes,
    long MediaLastWriteUtcTicks,
    long PositionMilliseconds,
    string Label,
    DateTimeOffset CreatedAt,
    long? EndPositionMilliseconds = null,
    string? Note = null,
    string? LatestEnhancedPreviewPath = null)
{
    public string DisplayName => Path.GetFileName(MediaPath);

    public string FolderName => Path.GetDirectoryName(MediaPath) ?? string.Empty;

    public string PositionLabel => FormatTime(PositionMilliseconds);

    public bool IsRange => EndPositionMilliseconds is long end && end > PositionMilliseconds;

    public string RangeLabel => IsRange
        ? $"{PositionLabel}–{FormatTime(EndPositionMilliseconds!.Value)}"
        : PositionLabel;

    public string NormalizedNote => Note?.Trim() ?? string.Empty;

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
                return file.Length == MediaBytes && file.LastWriteTimeUtc.Ticks == MediaLastWriteUtcTicks
                    ? PlaylistItemAvailability.Ready
                    : PlaylistItemAvailability.Changed;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return PlaylistItemAvailability.Missing;
            }
        }
    }

    private static string FormatTime(long milliseconds)
    {
        TimeSpan time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss")
            : time.ToString(@"m\:ss");
    }
}

internal sealed record StudioBookmarkCatalog(
    int SchemaVersion,
    IReadOnlyList<StudioBookmark> Bookmarks,
    DateTimeOffset SavedAt);

internal sealed class BookmarkStore
{
    private const int CurrentSchemaVersion = 3;
    private const long MaximumPositionMilliseconds = 30L * 24 * 60 * 60 * 1_000;
    internal const int MaximumBookmarks = 500;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _directoryPath;

    internal BookmarkStore(string? directoryPath = null)
    {
        _directoryPath = Path.GetFullPath(directoryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam"));
        StatePath = Path.Combine(_directoryPath, "bookmarks.json");
    }

    internal string StatePath { get; }
    private bool _lastLoadFailed;

    internal IReadOnlyList<StudioBookmark> TryLoad()
    {
        _lastLoadFailed = false;
        try
        {
            string? json = DurableFile.ReadAllTextLocked(StatePath, out bool exists, out Exception? readError);
            if (readError is not null)
            {
                _lastLoadFailed = true;
                return Array.Empty<StudioBookmark>();
            }
            if (!exists || json is null)
            {
                return Array.Empty<StudioBookmark>();
            }
            StudioBookmarkCatalog? catalog = JsonSerializer.Deserialize<StudioBookmarkCatalog>(
                json,
                JsonOptions);
            if (catalog is not { Bookmarks: not null } || catalog.SchemaVersion is < 1 or > CurrentSchemaVersion)
            {
                return Array.Empty<StudioBookmark>();
            }

            List<StudioBookmark> valid = [];
            HashSet<Guid> ids = [];
            foreach (StudioBookmark bookmark in catalog.Bookmarks
                .Where(bookmark => bookmark is not null)
                .OrderBy(bookmark => bookmark.CreatedAt)
                .Take(MaximumBookmarks))
            {
                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(bookmark.MediaPath);
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                {
                    continue;
                }
                if (bookmark.Id == Guid.Empty ||
                    !ids.Add(bookmark.Id) ||
                    bookmark.MediaBytes < 0 ||
                    bookmark.MediaLastWriteUtcTicks <= 0 ||
                    bookmark.PositionMilliseconds is < 0 or > MaximumPositionMilliseconds ||
                    bookmark.EndPositionMilliseconds is long end &&
                        (end <= bookmark.PositionMilliseconds || end > MaximumPositionMilliseconds) ||
                    string.IsNullOrWhiteSpace(bookmark.Label) ||
                    bookmark.Label.Length > 80 ||
                    (bookmark.Note?.Length ?? 0) > 500)
                {
                    continue;
                }
                string? previewPath = NormalizePreviewPath(bookmark.LatestEnhancedPreviewPath, fullPath);
                valid.Add(bookmark with
                {
                    MediaPath = fullPath,
                    Label = bookmark.Label.Trim(),
                    Note = bookmark.Note?.Trim() ?? string.Empty,
                    LatestEnhancedPreviewPath = previewPath
                });
            }
            return valid;
        }
        catch (JsonException)
        {
            DurableFile.QuarantineCorruptFile(StatePath);
            return Array.Empty<StudioBookmark>();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _lastLoadFailed = true;
            return Array.Empty<StudioBookmark>();
        }
    }

    internal void Save(IEnumerable<StudioBookmark> bookmarks)
    {
        if (_lastLoadFailed && File.Exists(StatePath))
        {
            DurableFile.QuarantineCorruptFile(StatePath);
        }
        StudioBookmarkCatalog catalog = new(
            CurrentSchemaVersion,
            bookmarks.OrderBy(bookmark => bookmark.CreatedAt).TakeLast(MaximumBookmarks).ToArray(),
            DateTimeOffset.UtcNow);
        DurableFile.WriteAllTextAtomic(StatePath, JsonSerializer.Serialize(catalog, JsonOptions));
        _lastLoadFailed = false;
    }

    internal static StudioBookmark Create(
        string mediaPath,
        long positionMilliseconds,
        string? label = null,
        DateTimeOffset? createdAt = null)
    {
        string fullPath = Path.GetFullPath(mediaPath);
        FileInfo media = new(fullPath);
        if (!media.Exists)
        {
            throw new FileNotFoundException("Bookmark media must exist.", fullPath);
        }
        if (positionMilliseconds is < 0 or > MaximumPositionMilliseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(positionMilliseconds), "Saved positions must be within thirty days of media time.");
        }
        string normalizedLabel = string.IsNullOrWhiteSpace(label)
            ? $"Bookmark at {StudioBookmarkTimeLabel(positionMilliseconds)}"
            : label.Trim();
        if (normalizedLabel.Length > 80)
        {
            throw new ArgumentException("Bookmark labels must contain at most 80 characters.", nameof(label));
        }
        return new(
            Guid.NewGuid(),
            fullPath,
            media.Length,
            media.LastWriteTimeUtc.Ticks,
            positionMilliseconds,
            normalizedLabel,
            createdAt ?? DateTimeOffset.UtcNow,
            null,
            string.Empty,
            null);
    }

    internal static StudioBookmark CreateRange(
        string mediaPath,
        long firstPositionMilliseconds,
        long secondPositionMilliseconds,
        string? label = null,
        string? note = null,
        DateTimeOffset? createdAt = null)
    {
        long start = Math.Min(firstPositionMilliseconds, secondPositionMilliseconds);
        long end = Math.Max(firstPositionMilliseconds, secondPositionMilliseconds);
        if (start < 0 || end > MaximumPositionMilliseconds || end - start < 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(secondPositionMilliseconds), "A saved range must span at least one second.");
        }
        StudioBookmark bookmark = Create(
            mediaPath,
            start,
            label ?? $"Range {StudioBookmarkTimeLabel(start)}–{StudioBookmarkTimeLabel(end)}",
            createdAt);
        return UpdateDetails(bookmark with { EndPositionMilliseconds = end }, bookmark.Label, note);
    }

    internal static StudioBookmark UpdateDetails(StudioBookmark existing, string label, string? note)
    {
        string normalizedLabel = label.Trim();
        string normalizedNote = note?.Trim() ?? string.Empty;
        if (normalizedLabel.Length is < 1 or > 80)
        {
            throw new ArgumentException("Names must contain between 1 and 80 characters.", nameof(label));
        }
        if (normalizedNote.Length > 500)
        {
            throw new ArgumentException("Notes must contain at most 500 characters.", nameof(note));
        }
        return existing with { Label = normalizedLabel, Note = normalizedNote };
    }

    internal static StudioBookmark AttachEnhancedPreview(StudioBookmark existing, string previewPath)
    {
        string fullPath = Path.GetFullPath(previewPath);
        FileInfo preview = new(fullPath);
        if (!preview.Exists || preview.Length == 0)
        {
            throw new FileNotFoundException("The validated enhanced preview is missing or empty.", fullPath);
        }
        if (fullPath.Equals(existing.MediaPath, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(fullPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The enhanced preview must be a separate MP4 result.");
        }
        return existing with { LatestEnhancedPreviewPath = fullPath };
    }

    internal static bool IsDuplicate(
        IEnumerable<StudioBookmark> bookmarks,
        string mediaPath,
        long positionMilliseconds,
        long toleranceMilliseconds = 1_000)
    {
        string fullPath = Path.GetFullPath(mediaPath);
        return bookmarks.Any(bookmark =>
            bookmark.MediaPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase) &&
            Math.Abs(bookmark.PositionMilliseconds - positionMilliseconds) <= toleranceMilliseconds);
    }

    internal static bool IsDuplicateRange(
        IEnumerable<StudioBookmark> bookmarks,
        string mediaPath,
        long firstPositionMilliseconds,
        long secondPositionMilliseconds,
        long toleranceMilliseconds = 1_000)
    {
        string fullPath = Path.GetFullPath(mediaPath);
        long start = Math.Min(firstPositionMilliseconds, secondPositionMilliseconds);
        long end = Math.Max(firstPositionMilliseconds, secondPositionMilliseconds);
        return bookmarks.Any(bookmark =>
            bookmark.MediaPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase) &&
            bookmark.EndPositionMilliseconds is long savedEnd &&
            Math.Abs(bookmark.PositionMilliseconds - start) <= toleranceMilliseconds &&
            Math.Abs(savedEnd - end) <= toleranceMilliseconds);
    }

    internal static StudioBookmark Relink(StudioBookmark existing, string replacementPath)
    {
        string fullPath = Path.GetFullPath(replacementPath);
        FileInfo replacement = new(fullPath);
        if (!replacement.Exists)
        {
            throw new FileNotFoundException("The replacement media was not found.", fullPath);
        }
        if (replacement.Length != existing.MediaBytes)
        {
            throw new InvalidDataException("The selected file has a different saved size and was not accepted as the same media.");
        }
        return existing with
        {
            MediaPath = fullPath,
            MediaLastWriteUtcTicks = replacement.LastWriteTimeUtc.Ticks
        };
    }

    private static string StudioBookmarkTimeLabel(long milliseconds)
    {
        TimeSpan time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }

    private static string? NormalizePreviewPath(string? previewPath, string mediaPath)
    {
        if (string.IsNullOrWhiteSpace(previewPath))
        {
            return null;
        }
        try
        {
            string fullPath = Path.GetFullPath(previewPath);
            return fullPath.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetExtension(fullPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                ? null
                : fullPath;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
