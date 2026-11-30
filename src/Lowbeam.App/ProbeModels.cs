namespace Lowbeam.App;

public enum ProbeStatus
{
    Ready,
    NotFound,
    Ambiguous,
    Unresponsive,
    Unverified,
    Error
}

public enum ControlKind
{
    Play,
    Pause,
    Toggle,
    Seek,
    Volume,
    Mute,
    Speed,
    FrameStep
}

public enum ViewerKey
{
    Tab,
    Preferences,
    Escape,
    Enter,
    Left,
    Right,
    Up,
    Down,
    Space,
    Home,
    Fullscreen,
    ContextMenu
}

public sealed record ControlRequest(ControlKind Kind, long Value);

public sealed record ControlExecutionReport(
    ControlRequest Request,
    bool MessageDelivered,
    bool Verified,
    string Summary,
    ProbeReport Before,
    ProbeReport After);

public sealed record ViewerKeyExecutionReport(
    ViewerKey Key,
    bool ForegroundVerified,
    bool KeyDownDelivered,
    bool KeyUpDelivered,
    bool TargetVerifiedAfter,
    string Summary,
    ProbeReport Before,
    ProbeReport After);

public sealed record OwnedWindowControlSnapshot(
    string Handle,
    string ClassName,
    string Title,
    bool Visible,
    int ControlId,
    int Left,
    int Top,
    int Width,
    int Height,
    int? State = null,
    int? SelectedIndex = null,
    string? SelectedText = null,
    IReadOnlyList<string>? Items = null);

public sealed record OwnedWindowSnapshot(
    string Handle,
    string ClassName,
    string Title,
    bool Visible,
    int Left,
    int Top,
    int Width,
    int Height,
    IReadOnlyList<OwnedWindowControlSnapshot> Controls);

public sealed record OwnedWindowInventoryReport(
    bool TargetVerified,
    string Summary,
    ProbeReport Probe,
    IReadOnlyList<OwnedWindowSnapshot> Windows);

public sealed record PrivateVsrConfigurationReport(
    bool TargetVerified,
    bool PreferencesFound,
    string? RendererBefore,
    string? RendererAfter,
    bool? VsrBefore,
    bool? VsrAfter,
    bool RendererChanged,
    bool VsrChanged,
    bool ApplyDelivered,
    bool Configured,
    string Summary,
    ProbeReport Probe);

public sealed record PrivateAppearanceConfigurationReport(
    bool TargetVerified,
    bool PreferencesFound,
    bool? DarkMenuBefore,
    bool? DarkMenuAfter,
    string? MenuDesignAfter,
    string? MenuStyleAfter,
    bool ApplyDelivered,
    bool OkDelivered,
    bool Configured,
    string Summary,
    ProbeReport Probe);

public sealed record SessionLaunchRequest(
    string MediaPath,
    string? SubtitlePath,
    long? StartPositionMilliseconds,
    uint StartupTimeoutMilliseconds);

public sealed record SessionLaunchReport(
    SessionLaunchRequest Request,
    bool ProcessStarted,
    bool MediaVerified,
    bool SubtitleRequested,
    bool SubtitleVerified,
    bool PositionRequested,
    bool PositionVerified,
    string Summary,
    int? ProcessId,
    DateTimeOffset? ProcessStartTime,
    ProbeReport? Probe);

public sealed record ProbeReport(
    ProbeStatus Status,
    string Summary,
    DateTimeOffset ObservedAt,
    string ExpectedRoot,
    uint TimeoutMilliseconds,
    IReadOnlyList<PotPlayerCandidate> Candidates);

public sealed record PotPlayerCandidate(
    int ProcessId,
    string ProcessName,
    string? ExecutablePath,
    string? ExecutableSha256,
    bool PathUnderExpectedRoot,
    string? EmbeddedSignerSubject,
    DateTimeOffset? StartTime,
    string? MainWindowHandle,
    string? MainWindowTitle,
    string? WindowClassName,
    bool HasMainWindow,
    bool Responding,
    string? CompanionDllPath,
    string? CompanionDllProductVersion,
    string? CompanionDllSha256,
    NumericControlReadback? ControlReadback,
    string? InspectionError);

public sealed record NumericControlReadback(
    int? VolumePercent,
    long? TotalTimeMilliseconds,
    long? ProgressTimeRawMilliseconds,
    long? PositionMilliseconds,
    int? PlayStatusCode,
    string? PlayStatus,
    bool? Muted,
    int? SpeedRaw,
    double? SpeedMultiplier,
    int? VideoWidth,
    int? VideoHeight,
    int? VideoFpsRaw,
    double? VideoFramesPerSecond);
