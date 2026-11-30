using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lowbeam.App;

internal sealed record WorkspaceSessionState(
    int SchemaVersion,
    string MediaPath,
    string? SubtitlePath,
    int ProcessId,
    DateTimeOffset ProcessStartTime,
    long LastPositionMilliseconds,
    bool WasPlaying,
    int? VolumePercent,
    bool? Muted,
    int? SpeedRaw,
    DateTimeOffset SavedAt);

internal sealed class SessionStateStore
{
    private const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal SessionStateStore()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        DirectoryPath = Path.Combine(localAppData, "Lowbeam");
        StatePath = Path.Combine(DirectoryPath, "session.json");
    }

    internal string DirectoryPath { get; }

    internal string StatePath { get; }

    private bool _lastLoadFailed;

    internal WorkspaceSessionState? TryLoad()
    {
        _lastLoadFailed = false;
        try
        {
            string? json = DurableFile.ReadAllTextLocked(StatePath, out bool exists, out Exception? readError);
            if (readError is not null)
            {
                _lastLoadFailed = true;
                return null;
            }
            if (!exists || json is null)
            {
                return null;
            }

            WorkspaceSessionState? state = JsonSerializer.Deserialize<WorkspaceSessionState>(json, JsonOptions);
            return state is { SchemaVersion: CurrentSchemaVersion } &&
                !string.IsNullOrWhiteSpace(state.MediaPath)
                ? state
                : null;
        }
        catch (JsonException)
        {
            DurableFile.QuarantineCorruptFile(StatePath);
            return null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            _lastLoadFailed = true;
            return null;
        }
    }

    internal void Save(WorkspaceSessionState state)
    {
        if (state.SchemaVersion != CurrentSchemaVersion)
        {
            throw new ArgumentException("The session-state schema version is not current.", nameof(state));
        }

        if (_lastLoadFailed && File.Exists(StatePath))
        {
            DurableFile.QuarantineCorruptFile(StatePath);
        }
        string json = JsonSerializer.Serialize(state, JsonOptions);
        DurableFile.WriteAllTextAtomic(StatePath, json);
        _lastLoadFailed = false;
    }

    internal static WorkspaceSessionState Create(
        string mediaPath,
        string? subtitlePath,
        int processId,
        DateTimeOffset processStartTime,
        long lastPositionMilliseconds,
        bool wasPlaying,
        int? volumePercent,
        bool? muted,
        int? speedRaw) => new(
            CurrentSchemaVersion,
            Path.GetFullPath(mediaPath),
            string.IsNullOrWhiteSpace(subtitlePath) ? null : Path.GetFullPath(subtitlePath),
            processId,
            processStartTime,
            Math.Max(0, lastPositionMilliseconds),
            wasPlaying,
            volumePercent,
            muted,
            speedRaw,
            DateTimeOffset.UtcNow);
}
