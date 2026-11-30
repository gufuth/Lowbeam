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

    internal WorkspaceSessionState? TryLoad()
    {
        try
        {
            if (!File.Exists(StatePath))
            {
                return null;
            }

            string json = File.ReadAllText(StatePath);
            WorkspaceSessionState? state = JsonSerializer.Deserialize<WorkspaceSessionState>(json, JsonOptions);
            return state is { SchemaVersion: CurrentSchemaVersion } &&
                !string.IsNullOrWhiteSpace(state.MediaPath)
                ? state
                : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal void Save(WorkspaceSessionState state)
    {
        if (state.SchemaVersion != CurrentSchemaVersion)
        {
            throw new ArgumentException("The session-state schema version is not current.", nameof(state));
        }

        Directory.CreateDirectory(DirectoryPath);
        string temporaryPath = StatePath + ".tmp";
        string json = JsonSerializer.Serialize(state, JsonOptions);
        DurableFile.WriteAllText(temporaryPath, json);
        File.Move(temporaryPath, StatePath, overwrite: true);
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
