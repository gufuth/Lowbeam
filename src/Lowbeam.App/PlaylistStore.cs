using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lowbeam.App;

internal enum PlaylistItemAvailability
{
    Ready,
    Missing,
    Changed
}

internal sealed record StudioPlaylistItem(
    Guid Id,
    string MediaPath,
    string? SubtitlePath,
    long FileLength,
    DateTimeOffset LastWriteTimeUtc,
    DateTimeOffset AddedAt)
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
}

internal sealed record StudioPlaylist(
    Guid Id,
    string Name,
    IReadOnlyList<StudioPlaylistItem> Items,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Folder = PlaylistStore.DefaultFolderName)
{
    [JsonIgnore]
    public string ItemCountLabel => Items.Count == 1 ? "1 item" : $"{Items.Count} items";
}

internal sealed record StudioPlaylistCatalog(
    int SchemaVersion,
    IReadOnlyList<StudioPlaylist> Playlists,
    DateTimeOffset SavedAt);

internal sealed class PlaylistStore
{
    internal const string DefaultFolderName = "Unfiled";
    private const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal PlaylistStore(string? directoryPath = null)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        DirectoryPath = directoryPath ?? Path.Combine(localAppData, "Lowbeam");
        StatePath = Path.Combine(DirectoryPath, "playlists.json");
    }

    internal string DirectoryPath { get; }

    internal string StatePath { get; }
    private bool _lastLoadFailed;

    internal IReadOnlyList<StudioPlaylist> TryLoad()
    {
        _lastLoadFailed = false;
        try
        {
            string? json = DurableFile.ReadAllTextLocked(StatePath, out bool exists, out Exception? readError);
            if (readError is not null)
            {
                _lastLoadFailed = true;
                return Array.Empty<StudioPlaylist>();
            }
            if (!exists || json is null)
            {
                return Array.Empty<StudioPlaylist>();
            }

            StudioPlaylistCatalog? catalog = JsonSerializer.Deserialize<StudioPlaylistCatalog>(json, JsonOptions);
            if (catalog is not { SchemaVersion: CurrentSchemaVersion } || catalog.Playlists is null)
            {
                return Array.Empty<StudioPlaylist>();
            }

            HashSet<Guid> playlistIds = [];
            List<StudioPlaylist> playlists = [];
            foreach (StudioPlaylist playlist in catalog.Playlists)
            {
                string name = playlist.Name?.Trim() ?? string.Empty;
                string folder;
                try
                {
                    folder = NormalizeFolder(playlist.Folder);
                }
                catch (ArgumentException)
                {
                    folder = DefaultFolderName;
                }

                if (playlist.Id == Guid.Empty || !playlistIds.Add(playlist.Id) ||
                    string.IsNullOrWhiteSpace(name) || playlist.Items is null)
                {
                    continue;
                }

                HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
                List<StudioPlaylistItem> items = [];
                foreach (StudioPlaylistItem item in playlist.Items)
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

                    string? subtitlePath = null;
                    if (!string.IsNullOrWhiteSpace(item.SubtitlePath))
                    {
                        try
                        {
                            subtitlePath = Path.GetFullPath(item.SubtitlePath);
                        }
                        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                        {
                            subtitlePath = null;
                        }
                    }

                    items.Add(item with { MediaPath = mediaPath, SubtitlePath = subtitlePath });
                }

                playlists.Add(playlist with { Name = name, Items = items, Folder = folder });
            }

            return playlists.OrderByDescending(playlist => playlist.UpdatedAt).ToArray();
        }
        catch (JsonException)
        {
            DurableFile.QuarantineCorruptFile(StatePath);
            return Array.Empty<StudioPlaylist>();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _lastLoadFailed = true;
            return Array.Empty<StudioPlaylist>();
        }
    }

    internal void Save(IEnumerable<StudioPlaylist> playlists)
    {
        if (_lastLoadFailed && File.Exists(StatePath))
        {
            DurableFile.QuarantineCorruptFile(StatePath);
        }
        StudioPlaylistCatalog catalog = new(
            CurrentSchemaVersion,
            playlists.ToArray(),
            DateTimeOffset.UtcNow);
        string json = JsonSerializer.Serialize(catalog, JsonOptions);
        DurableFile.WriteAllTextAtomic(StatePath, json);
        _lastLoadFailed = false;
    }

    internal static StudioPlaylist Create(
        string name,
        IEnumerable<StudioQueueEntry> queueEntries,
        string? folderName = null)
    {
        string normalizedName = name.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName) || normalizedName.Length > 80)
        {
            throw new ArgumentException("Playlist names must contain 1 to 80 characters.", nameof(name));
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<StudioPlaylistItem> items = [];
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        foreach (StudioQueueEntry entry in queueEntries)
        {
            string mediaPath = Path.GetFullPath(entry.MediaPath);
            if (!paths.Add(mediaPath))
            {
                continue;
            }

            FileInfo file = new(mediaPath);
            if (!file.Exists)
            {
                continue;
            }

            items.Add(new StudioPlaylistItem(
                Guid.NewGuid(),
                mediaPath,
                entry.SubtitlePath,
                file.Length,
                file.LastWriteTimeUtc,
                entry.AddedAt));
        }

        if (items.Count == 0)
        {
            throw new ArgumentException("A playlist needs at least one available media item.", nameof(queueEntries));
        }

        return new StudioPlaylist(
            Guid.NewGuid(),
            normalizedName,
            items,
            now,
            now,
            NormalizeFolder(folderName));
    }

    internal static string NormalizeFolder(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
        {
            return DefaultFolderName;
        }

        string normalized = string.Join(
            " ",
            folderName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length > 60)
        {
            throw new ArgumentException("Folder names must contain 1 to 60 characters.", nameof(folderName));
        }

        if (normalized.Any(char.IsControl))
        {
            throw new ArgumentException("Folder names cannot contain control characters.", nameof(folderName));
        }

        return normalized;
    }

    internal static bool HasNameConflict(
        IEnumerable<StudioPlaylist> playlists,
        string name,
        string? folderName,
        Guid? excludingPlaylistId = null)
    {
        string normalizedName = name.Trim();
        string normalizedFolder = NormalizeFolder(folderName);
        return playlists.Any(playlist =>
            playlist.Id != excludingPlaylistId &&
            string.Equals(playlist.Name, normalizedName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(playlist.Folder, normalizedFolder, StringComparison.OrdinalIgnoreCase));
    }

    internal static StudioPlaylist MoveToFolder(StudioPlaylist playlist, string? folderName)
    {
        string normalizedFolder = NormalizeFolder(folderName);
        return playlist with
        {
            Folder = normalizedFolder,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    internal static StudioPlaylistItem Relink(
        StudioPlaylistItem existing,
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
