using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lowbeam.App;

internal sealed record StudioQueueEntry(
    Guid Id,
    string MediaPath,
    string? SubtitlePath,
    DateTimeOffset AddedAt) : System.ComponentModel.INotifyPropertyChanged
{
    private bool _isPlayed;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    // Session-only mark: an item stays in the list after it plays, shown dimmed with a check.
    [JsonIgnore]
    public bool IsPlayed
    {
        get => _isPlayed;
        set
        {
            if (_isPlayed == value)
            {
                return;
            }

            _isPlayed = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsPlayed)));
        }
    }

    // Identity is the item's Id, so the played mark never changes how entries compare.
    public bool Equals(StudioQueueEntry? other) => other is not null && Id == other.Id;

    public override int GetHashCode() => Id.GetHashCode();

    [JsonIgnore]
    public string DisplayName => Path.GetFileName(MediaPath);

    [JsonIgnore]
    public string FolderName => Path.GetFileName(Path.GetDirectoryName(MediaPath)) ?? "Local media";
}

internal sealed record StudioQueueState(
    int SchemaVersion,
    IReadOnlyList<StudioQueueEntry> Items,
    DateTimeOffset SavedAt);

internal sealed class QueueStateStore
{
    private const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal QueueStateStore()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        DirectoryPath = Path.Combine(localAppData, "Lowbeam");
        StatePath = Path.Combine(DirectoryPath, "queue.json");
    }

    internal string DirectoryPath { get; }

    internal string StatePath { get; }
    private bool _lastLoadFailed;

    internal IReadOnlyList<StudioQueueEntry> TryLoad()
    {
        _lastLoadFailed = false;
        try
        {
            string? json = DurableFile.ReadAllTextLocked(StatePath, out bool exists, out Exception? readError);
            if (readError is not null)
            {
                _lastLoadFailed = true;
                return Array.Empty<StudioQueueEntry>();
            }
            if (!exists || json is null)
            {
                return Array.Empty<StudioQueueEntry>();
            }

            StudioQueueState? state = JsonSerializer.Deserialize<StudioQueueState>(json, JsonOptions);
            if (state is not { SchemaVersion: CurrentSchemaVersion } || state.Items is null)
            {
                return Array.Empty<StudioQueueEntry>();
            }

            HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
            List<StudioQueueEntry> entries = [];
            foreach (StudioQueueEntry item in state.Items)
            {
                if (string.IsNullOrWhiteSpace(item.MediaPath) || !File.Exists(item.MediaPath))
                {
                    continue;
                }

                string mediaPath = Path.GetFullPath(item.MediaPath);
                if (!paths.Add(mediaPath))
                {
                    continue;
                }

                string? subtitlePath = !string.IsNullOrWhiteSpace(item.SubtitlePath) && File.Exists(item.SubtitlePath)
                    ? Path.GetFullPath(item.SubtitlePath)
                    : null;
                entries.Add(item with { MediaPath = mediaPath, SubtitlePath = subtitlePath });
            }

            return entries;
        }
        catch (JsonException)
        {
            DurableFile.QuarantineCorruptFile(StatePath);
            return Array.Empty<StudioQueueEntry>();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _lastLoadFailed = true;
            return Array.Empty<StudioQueueEntry>();
        }
    }

    internal void Save(IEnumerable<StudioQueueEntry> entries)
    {
        if (_lastLoadFailed && File.Exists(StatePath))
        {
            DurableFile.QuarantineCorruptFile(StatePath);
        }
        StudioQueueState state = new(
            CurrentSchemaVersion,
            entries.ToArray(),
            DateTimeOffset.UtcNow);
        string json = JsonSerializer.Serialize(state, JsonOptions);
        DurableFile.WriteAllTextAtomic(StatePath, json);
        _lastLoadFailed = false;
    }

    internal static StudioQueueEntry CreateEntry(string mediaPath, string? subtitlePath) => new(
        Guid.NewGuid(),
        Path.GetFullPath(mediaPath),
        string.IsNullOrWhiteSpace(subtitlePath) ? null : Path.GetFullPath(subtitlePath),
        DateTimeOffset.UtcNow);
}
