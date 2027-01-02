using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Lowbeam.App;

public partial class MainWindow : Window
{
    private sealed record RestoreIntent(long PositionMilliseconds, bool WasPlaying);
    private sealed record PlaylistFolderChoice(string? Name, string DisplayName, int Count);
    private enum SceneViewMode { Overview, Shots, Bookmarks }

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const uint ProbeTimeoutMilliseconds = 500;
    private static readonly string MediaFileFilter = MediaRegistry.BuildOpenFileDialogFilter();
    private static readonly TimeSpan SessionSaveInterval = TimeSpan.FromSeconds(5);
    private static readonly HashSet<string> SupportedMediaExtensions = MediaRegistry.AllSupportedExtensions;
    private static readonly SolidColorBrush ReadyBrush = new(Color.FromRgb(104, 184, 168));
    private static readonly SolidColorBrush WarningBrush = new(Color.FromRgb(214, 153, 92));
    private static readonly SolidColorBrush IdleBrush = new(Color.FromRgb(116, 124, 126));
    private static readonly SolidColorBrush ActiveBrush = new(Color.FromRgb(183, 131, 88));
    private static readonly SolidColorBrush ContinuityStateBrush = new(Color.FromRgb(198, 154, 112));

    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _playheadTimer;
    private bool _timelineDragging;
    private bool _timelineKeySeeking;
    private long _lastScrubSeekTickMs;
    private long _seekGraceUntilMs;
    private long _seekIssuedAtMs;
    private long _pendingSeekTargetMs = -1;
    private long _lastPlayheadDisplaySec = -1;
    private double[] _timelineHeatmapPeaks = [];
    private readonly List<System.Windows.Shapes.Rectangle> _heatmapBars = [];
    private int _heatmapLastPlayedBar = -1;
    private CancellationTokenSource? _heatmapCts;
    private static readonly string TimelineHeatmapOffFlag = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lowbeam", "timeline-heatmap.off");
    private bool _showTimelineHeatmap = !File.Exists(TimelineHeatmapOffFlag);
    private static readonly SolidColorBrush HeatmapPlayedBrush = new(Color.FromArgb(0x70, 0xE6, 0xBC, 0x6A));
    private static readonly SolidColorBrush HeatmapUnplayedBrush = new(Color.FromArgb(0x38, 0x9C, 0xA3, 0xAF));
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SessionStateStore _sessionStore = new();
    private readonly QueueStateStore _queueStore = new();
    private readonly PlaylistStore _playlistStore = new();
    private readonly RecentStore _recentStore = new();
    private readonly BookmarkStore _bookmarkStore = new();
    private readonly QueueUndoBuffer _queueUndo = new();
    private readonly LocalTranscriptionRuntimeStore _transcriptionRuntimeStore = new();
    private readonly WindowsFileAssociationService _fileAssociationService = new();
    private readonly ObservableCollection<StudioQueueEntry> _queue = [];
    private readonly ObservableCollection<StudioPlaylist> _playlists = [];
    private readonly ObservableCollection<StudioPlaylist> _visiblePlaylists = [];
    private readonly ObservableCollection<PlaylistFolderChoice> _playlistFolders = [];
    private readonly ObservableCollection<StudioPlaylistItem> _playlistItems = [];
    private readonly ObservableCollection<StudioRecentItem> _recent = [];
    private readonly ObservableCollection<StudioBookmark> _bookmarks = [];
    private readonly ObservableCollection<SceneThumbnail> _scenes = [];
    private readonly ObservableCollection<TimedTextSearchHit> _transcriptResults = [];
    private readonly ObservableCollection<VideoSimilarityGroupDisplay> _similarityGroups = [];
    private readonly ObservableCollection<VideoSimilarityItem> _similarityItems = [];
    private RuntimeValidation _runtimeValidation;
    private readonly string? _startupMediaPath;
    private readonly string? _startupSubtitlePath;
    private readonly bool _resumeLastOnStartup;
    private readonly IReadOnlyList<string> _startupQueuePaths;
    private readonly bool _clearQueueOnStartup;
    private readonly bool _persistStartupQueue;
    private readonly bool _openLibraryOnStartup;
    private readonly bool _openHistoryOnStartup;
    private DateTime _loadedUtc = DateTime.UtcNow;
    internal event Action? StartupLoadCompleted;
    private ProbeReport? _lastReport;
    private WorkspaceSessionState? _savedSession;
    private string? _ownedMediaPath;
    private string? _ownedSubtitlePath;
    private DateTimeOffset _lastSessionSave = DateTimeOffset.MinValue;
    private bool _syncingControls;
    private bool _syncingPlaylistFolders;
    private bool _operationInProgress;
    private bool _queueNavigationActive;
    private bool _launchingFromQueue;
    private ToolTip? _openInfoToolTip;
    private CancellationTokenSource? _sceneGenerationCancellation;
    private string? _loadedScenesMediaPath;
    private SceneViewMode _loadedSceneViewMode;
    private SceneViewMode _sceneViewMode;
    private string? _pendingRangeMediaPath;
    private long? _pendingRangeStartMilliseconds;
    private CancellationTokenSource? _enhancedPreviewCancellation;
    private CancellationTokenSource? _similarityScanCancellation;
    private string? _similaritySourcePath;
    private string? _similarityScanRoot;
    private TimedTextDocument? _transcriptDocument;
    private string? _loadedTranscriptMediaPath;
    private CancellationTokenSource? _transcriptionCancellation;
    private LocalTranscriptionLanguage _transcriptionLanguage = LoadSubtitleLanguage();
    private HardToHearTranscriptionResult? _hardToHearResult;
    private StudioBookmark? _hardToHearBookmark;

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo monitorInfo);

    public MainWindow(
        string? startupMediaPath = null,
        string? startupSubtitlePath = null,
        bool resumeLastOnStartup = false,
        IReadOnlyList<string>? startupQueuePaths = null,
        bool clearQueueOnStartup = false,
        bool persistStartupQueue = true,
        bool openLibraryOnStartup = false,
        bool openHistoryOnStartup = false)
    {
        InitializeComponent();
        LocalTranscriptionService.CleanupSessionFiles(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lowbeam",
            "Transcription"));
        InitModeShell();
        IgnoreMusicBox.IsChecked = _subsIgnoreMusic;
        InitJobsTray();
        WatchActionStatus();
        AutoRegisterFileAssociation();
        NewPlaylistFolderTextBox.Text = PlaylistStore.DefaultFolderName;
        QueueList.ItemsSource = _queue;
        PlaylistFolderList.ItemsSource = _playlistFolders;
        PlaylistList.ItemsSource = _visiblePlaylists;
        PlaylistItemsList.ItemsSource = _playlistItems;
        HistoryList.ItemsSource = _recent;
        ScenesList.ItemsSource = _scenes;
        WireShelf();
        WireReorder();
        TranscriptResultsList.ItemsSource = _transcriptResults;
        SimilarityGroupsList.ItemsSource = _similarityGroups;
        SimilarityItemsList.ItemsSource = _similarityItems;
        _startupMediaPath = startupMediaPath;
        _startupSubtitlePath = startupSubtitlePath;
        _resumeLastOnStartup = resumeLastOnStartup;
        _startupQueuePaths = startupQueuePaths ?? Array.Empty<string>();
        _clearQueueOnStartup = clearQueueOnStartup;
        _persistStartupQueue = persistStartupQueue;
        _openLibraryOnStartup = openLibraryOnStartup;
        _openHistoryOnStartup = openHistoryOnStartup;
        _runtimeValidation = new RuntimeValidation(
            AppContext.BaseDirectory,
            false,
            "STARTING ENGINE",
            "Initializing libmpv…");
        RuntimeModeText.Text = _runtimeValidation.ModeLabel;
        RuntimeModeText.Foreground = (Brush)FindResource("MutedTextBrush");
        InitializeEmbeddedEngine();
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _refreshTimer.Tick += RefreshTimer_Tick;
        _playheadTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _playheadTimer.Tick += PlayheadTimer_Tick;
        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        StateChanged += MainWindow_StateChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WindowMessageHook);
            FitInitialWindowToWorkingArea(source);
        }
    }

    private nint WindowMessageHook(
        nint hwnd,
        int message,
        nint wParam,
        nint lParam,
        ref bool handled)
    {
        // Keep WM_MOUSEWHEEL hook on MainWindow so wheel zoom/volume works even when a WPF control has focus.
        if (message == 0x020A && _embedded && !AnyScreenOpen && CursorOverVideo(out _, out _, out _))
        {
            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (delta != 0)
            {
                HandleVideoWheel(delta);
                handled = true;
                return nint.Zero;
            }
        }

        if (message != WmGetMinMaxInfo)
        {
            return nint.Zero;
        }

        nint monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        MonitorInfo monitorInfo = MonitorInfo.Create();
        if (monitor == nint.Zero || !GetMonitorInfo(monitor, ref monitorInfo))
        {
            return nint.Zero;
        }

        MinMaxInfo bounds = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        if (_fullscreen)
        {
            bounds.MaxPosition.X = 0;
            bounds.MaxPosition.Y = 0;
            bounds.MaxSize.X = monitorInfo.MonitorArea.Right - monitorInfo.MonitorArea.Left;
            bounds.MaxSize.Y = monitorInfo.MonitorArea.Bottom - monitorInfo.MonitorArea.Top;
        }
        else
        {
            bounds.MaxPosition.X = monitorInfo.WorkArea.Left - monitorInfo.MonitorArea.Left;
            bounds.MaxPosition.Y = monitorInfo.WorkArea.Top - monitorInfo.MonitorArea.Top;
            bounds.MaxSize.X = monitorInfo.WorkArea.Right - monitorInfo.WorkArea.Left;
            bounds.MaxSize.Y = monitorInfo.WorkArea.Bottom - monitorInfo.WorkArea.Top;
        }
        bounds.MaxTrackSize = bounds.MaxSize;
        Marshal.StructureToPtr(bounds, lParam, false);
        handled = true;
        return nint.Zero;
    }

    private void FitInitialWindowToWorkingArea(HwndSource source)
    {
        if (Left < -10_000 || Top < -10_000)
        {
            return;
        }

        nint hwnd = source.Handle;
        nint monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        MonitorInfo monitorInfo = MonitorInfo.Create();
        if (monitor == nint.Zero || !GetMonitorInfo(monitor, ref monitorInfo))
        {
            return;
        }

        double scaleX = source.CompositionTarget?.TransformToDevice.M11 ?? 1;
        double scaleY = source.CompositionTarget?.TransformToDevice.M22 ?? 1;
        double workWidth = (monitorInfo.WorkArea.Right - monitorInfo.WorkArea.Left) / scaleX;
        double workHeight = (monitorInfo.WorkArea.Bottom - monitorInfo.WorkArea.Top) / scaleY;
        double horizontalMargin = Math.Min(24, workWidth * 0.03);
        double verticalMargin = Math.Min(24, workHeight * 0.03);

        Width = Math.Min(Width, workWidth - (horizontalMargin * 2));
        Height = Math.Min(Height, workHeight - (verticalMargin * 2));
        Left = (monitorInfo.WorkArea.Left / scaleX) + ((workWidth - Width) / 2);
        Top = (monitorInfo.WorkArea.Top / scaleY) + ((workHeight - Height) / 2);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        internal int X;
        internal int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        internal NativePoint Reserved;
        internal NativePoint MaxSize;
        internal NativePoint MaxPosition;
        internal NativePoint MinTrackSize;
        internal NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        internal int Left;
        internal int Top;
        internal int Right;
        internal int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        internal int Size;
        internal NativeRect MonitorArea;
        internal NativeRect WorkArea;
        internal uint Flags;

        internal static MonitorInfo Create() => new()
        {
            Size = Marshal.SizeOf<MonitorInfo>()
        };
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        SyncLanguageMenus();
        // Fingerprint the scene tools and speech model once in the background, so opening the
        // Transcript tab or saving a clip later does not stall the window.
        _ = Task.Run(() =>
        {
            try
            {
                FfmpegRuntimeValidator.Validate();
                GetTranscriptionAdmission();
                LowbeamCacheManager.PruneToBudget();
            }
            catch (Exception)
            {
            }
        });
        _savedSession = _persistStartupQueue ? _sessionStore.TryLoad() : null;
        foreach (StudioQueueEntry entry in _persistStartupQueue
            ? _queueStore.TryLoad()
            : Array.Empty<StudioQueueEntry>())
        {
            _queue.Add(entry);
        }
        foreach (StudioPlaylist playlist in _persistStartupQueue
            ? _playlistStore.TryLoad()
            : Array.Empty<StudioPlaylist>())
        {
            _playlists.Add(playlist);
        }
        RefreshPlaylistFolders();
        foreach (StudioRecentItem item in _persistStartupQueue
            ? _recentStore.TryLoad()
            : Array.Empty<StudioRecentItem>())
        {
            _recent.Add(item);
        }
        foreach (StudioBookmark bookmark in _persistStartupQueue
            ? _bookmarkStore.TryLoad()
            : Array.Empty<StudioBookmark>())
        {
            _bookmarks.Add(bookmark);
        }
        if (_clearQueueOnStartup)
        {
            _queue.Clear();
            if (_persistStartupQueue)
            {
                TryPersistQueue();
            }
        }
        if (_startupQueuePaths.Count > 0)
        {
            AddPathsToQueue(_startupQueuePaths, _persistStartupQueue, announce: false);
        }
        UpdateQueueUi();
        UpdatePlaylistUi();
        UpdateRecentUi();
        RefreshAutoSubtitlesButton();
        RefreshVoiceBoostButton();
        string? openScreen = Environment.GetEnvironmentVariable("LOWBEAM_OPEN");
        if (!string.IsNullOrEmpty(openScreen))
        {
            DispatcherTimer openTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
            openTimer.Tick += (_, _) =>
            {
                openTimer.Stop();
                Button? target = openScreen switch
                {
                    "settings" => SettingsRailButton,
                    "scenes" => ScenesRailButton,
                    "transcript" => TranscriptRailButton,
                    "queue" => QueueRailButton,
                    "picture" => PictureRailButton,
                    _ => null
                };
                target?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            };
            openTimer.Start();
        }
        if (_openLibraryOnStartup)
        {
            if (_playlists.Count == 0 && _queue.Count > 0)
            {
                _playlists.Add(PlaylistStore.Create("Reference set", _queue, "Screening room"));
                if (!_persistStartupQueue)
                {
                    _playlists.Add(PlaylistStore.Create("Night drive", _queue.Reverse(), "Favorites"));
                    _playlists.Add(PlaylistStore.Create("Quick picks", _queue.Take(2), PlaylistStore.DefaultFolderName));
                }

                RefreshPlaylistFolders("Screening room");
            }

            OpenLibrary();
        }
        if (_openHistoryOnStartup)
        {
            if (_recent.Count == 0)
            {
                int index = 0;
                foreach (StudioQueueEntry entry in _queue.Take(3))
                {
                    long total = index switch { 0 => 60_000, 1 => 12_000, _ => 8_000 };
                    long position = index switch { 0 => 34_000, 1 => 4_000, _ => 0 };
                    _recent.Add(RecentStore.RecordOpen(
                        null,
                        entry.MediaPath,
                        entry.SubtitlePath,
                        position,
                        total,
                        false,
                        DateTimeOffset.UtcNow.AddMinutes(-index * 47)));
                    index++;
                }
            }

            OpenHistory();
        }
        UpdateResumeAction();
        if (!_runtimeValidation.Ready)
        {
            RenderRuntimeUnavailable();
            return;
        }
        _refreshTimer.Start();
        _playheadTimer.Start();
        if (SettingsHeatmapToggle is not null)
        {
            SettingsHeatmapToggle.IsChecked = _showTimelineHeatmap;
        }
        if (_startupMediaPath is not null)
        {
            if (MediaRegistry.IsImage(_startupMediaPath) &&
                _startupQueuePaths.Count > 0 &&
                _startupQueuePaths.All(MediaRegistry.IsImage))
            {
                OpenPictureInPicturesMode(
                    _startupMediaPath,
                    new[] { _startupMediaPath }.Concat(_startupQueuePaths).ToList());
            }
            else
            {
                if (MediaRegistry.IsVideo(_startupMediaPath) || MediaRegistry.IsAudio(_startupMediaPath))
                {
                    AddPathsToQueue([_startupMediaPath], _persistStartupQueue, announce: false);
                }
                await LaunchMediaAsync(_startupMediaPath, _startupSubtitlePath, resumeState: null);
            }
        }
        else if (_resumeLastOnStartup && _savedSession is not null && File.Exists(_savedSession.MediaPath))
        {
            string? subtitlePath = _savedSession.SubtitlePath is not null && File.Exists(_savedSession.SubtitlePath)
                ? _savedSession.SubtitlePath
                : FindSidecarSubtitle(_savedSession.MediaPath);
            await LaunchMediaAsync(_savedSession.MediaPath, subtitlePath, _savedSession);
        }
        else
        {
            await RefreshAsync();
        }
        _loadedUtc = DateTime.UtcNow;
        StartupLoadCompleted?.Invoke();
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        Hide();
        _refreshTimer.Stop();
        _playheadTimer.Stop();
        CancelAndDisposeHoverCts();
        CancelAndDisposeVoiceRescueCts();
        _clipKeyframeCts?.Cancel();
        _heatmapCts?.Cancel();
        _soundWaveformCts?.Cancel();
        _manualTranslateCts?.Cancel();
        _sceneGenerationCancellation?.Cancel();
        _enhancedPreviewCancellation?.Cancel();
        _similarityScanCancellation?.Cancel();
        _autoTranscriptCancellation?.Cancel();
        _transcriptionCancellation?.Cancel();
        _enhCancellation?.Cancel();
        _voiceDubCts?.Cancel();
        _studioFxCts?.Cancel();
        _hdrExportCts?.Cancel();
        _propainterCts?.Cancel();
        _pictureAiCts?.Cancel();
        _samAudioCts?.Cancel();
        _soundAudioEnhanceCts?.Cancel();
        _summarizeCts?.Cancel();
        _colorExportCts?.Cancel();
        _stemsCts?.Cancel();
        _diarizationCts?.Cancel();
        _visualSearchCts?.Cancel();
        _pictureFilmstripCts?.Cancel();
        _speakerSegmentsByMedia.Clear();
        _silencesByMedia.Clear();
        EnhanceCopyService.KillAll();
        ShutdownEmbeddedEngine();
        TryPersistSession(force: true);
        if (_persistStartupQueue)
        {
            TryPersistQueue();
        }
        if (_persistStartupQueue)
        {
            TryPersistPlaylists();
            TryPersistRecent();
            TryPersistBookmarks();
        }
    }

    private void RefreshTimer_Tick(object? sender, EventArgs e) => _ = RefreshAsync();

    private bool IsUserScrubbingOrInSeekGrace(long observedPosMs)
    {
        if (_timelineDragging || _timelineKeySeeking || TimelineSlider.IsMouseCaptured ||
            TimelineSlider.IsMouseCaptureWithin || SoundWaveform.IsDragging)
        {
            return true;
        }
        if (Environment.TickCount64 < _seekGraceUntilMs)
        {
            if (HasSeekRestartCompleted() &&
                Environment.TickCount64 >= _seekIssuedAtMs + 120 &&
                _pendingSeekTargetMs >= 0 &&
                Math.Abs(observedPosMs - _pendingSeekTargetMs) <= 450)
            {
                _seekGraceUntilMs = 0;
                _pendingSeekTargetMs = -1;
                return false;
            }
            return true;
        }
        return false;
    }

    private void PlayheadTimer_Tick(object? sender, EventArgs e)
    {
        if (!_embedded || _engine is null || _operationInProgress || _closing)
        {
            return;
        }
        if (!_engine.TryReadPlayhead(out long posMs, out long lenMs) || lenMs <= 0)
        {
            return;
        }
        if (IsUserScrubbingOrInSeekGrace(posMs))
        {
            return;
        }

        _syncingControls = true;
        try
        {
            if (Math.Abs(TimelineSlider.Maximum - lenMs) > 1.0)
            {
                TimelineSlider.Maximum = lenMs;
            }
            TimelineSlider.Value = Math.Clamp(posMs, 0, TimelineSlider.Maximum);
        }
        finally
        {
            _syncingControls = false;
        }

        long sec = posMs / 1000;
        if (sec != _lastPlayheadDisplaySec)
        {
            _lastPlayheadDisplaySec = sec;
            CurrentTimeText.Text = FormatTime(posMs);
            PositionText.Text = $"{FormatTime(posMs)} / {FormatTime(lenMs)}";
        }
        UpdateShelfPlayhead(posMs);
        UpdateSoundWaveformProgress(posMs, lenMs);
        UpdateTimelineHeatmapProgress(posMs, lenMs);
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshAsync(force: true);

    private async Task RefreshAsync(bool force = false)
    {
        if (!await _refreshGate.WaitAsync(force ? (int)ProbeTimeoutMilliseconds : 0))
        {
            return;
        }

        try
        {
            RefreshButton.IsEnabled = false;
            if (_embedded)
            {
                SyncEmbeddedReport();
                TryPersistSession(force: false);
                return;
            }
        }
        catch (Exception exception)
        {
            RenderError(exception.Message);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            _refreshGate.Release();
        }
    }

    private void RenderReport(ProbeReport report)
    {
        bool ready = report.Status == ProbeStatus.Ready && report.Candidates.Count == 1;
        PlaybackCandidate? candidate = ready ? report.Candidates[0] : null;
        NumericControlReadback? state = candidate?.ControlReadback;
        bool holdPositionReadout = IsUserScrubbingOrInSeekGrace(state?.PositionMilliseconds ?? 0);
        if (state is not null && (state.TotalTimeMilliseconds ?? 0) > 0 && !holdPositionReadout)
        {
            UpdateSoundWaveformProgress(state.PositionMilliseconds ?? 0, state.TotalTimeMilliseconds ?? 0);
            UpdateTimelineHeatmapProgress(state.PositionMilliseconds ?? 0, state.TotalTimeMilliseconds ?? 0);
        }
        string sessionBrush = ready
            ? state?.PlayStatusCode == 2
                ? "ActiveSessionBrush"
                : "PausedSessionBrush"
            : "WaitingSessionBrush";
        SessionSurface.Background = (Brush)FindResource(sessionBrush);
        bool ownedIdentityMatches = ready &&
            _ownedMediaPath is not null &&
            TitleMatchesMedia(candidate?.MainWindowTitle, _ownedMediaPath);
        ActiveSessionLabel.Foreground = ownedIdentityMatches
            ? ContinuityStateBrush
            : ready
                ? ActiveBrush
                : IdleBrush;
        ContinuityRail.Opacity = ownedIdentityMatches ? 0.95 : ready ? 0.48 : 0.22;

        ConnectionText.Text = report.Status switch
        {
            ProbeStatus.Ready when ownedIdentityMatches => "PLAYING",
            ProbeStatus.Ready => "PLAYING",
            ProbeStatus.NotFound => "READY",
            ProbeStatus.Ambiguous => "MULTIPLE PLAYERS - CONTROL BLOCKED",
            ProbeStatus.Unresponsive => "PLAYER NOT RESPONDING",
            ProbeStatus.Unverified => "PLAYER IDENTITY UNVERIFIED",
            _ => "CONNECTION ERROR"
        };
        StatusDot.Fill = report.Status == ProbeStatus.Ready
            ? ReadyBrush
            : report.Status is ProbeStatus.Ambiguous or ProbeStatus.Unresponsive
                ? WarningBrush
                : IdleBrush;

        MediaTitleText.Text = ownedIdentityMatches
            ? Path.GetFileName(_ownedMediaPath)
            : ready
                ? CleanWindowTitle(candidate?.MainWindowTitle)
                : report.Status == ProbeStatus.Ambiguous
                    ? "Choose one player instance"
                : report.Status == ProbeStatus.NotFound
                    ? "Ready for media"
                    : "Playback unavailable";
        SessionSubtitleText.Text = ownedIdentityMatches
            ? "Playing in Lowbeam."
            : ready && _ownedMediaPath is not null
                ? "The video was changed outside Lowbeam. Controls still work."
                : ready
                    ? "Playing a video that was opened outside Lowbeam."
                : report.Status == ProbeStatus.NotFound
                    ? "Open a video and it plays right here."
                    : report.Summary;
        ProcessChipText.Text = candidate is null
            ? "NOTHING PLAYING"
            : $"PID {candidate.ProcessId}  |  {candidate.ProcessName}";

        PlaybackStateText.Text = FormatPlaybackState(state?.PlayStatus);
        if (!holdPositionReadout)
        {
            PositionText.Text = $"{FormatTime(state?.PositionMilliseconds)} / {FormatTime(state?.TotalTimeMilliseconds)}";
            CurrentTimeText.Text = FormatTime(state?.PositionMilliseconds);
            UpdateShelfPlayhead(state?.PositionMilliseconds);
        }
        DurationText.Text = FormatTime(state?.TotalTimeMilliseconds);
        VideoSignalText.Text = state?.VideoWidth > 0 && state.VideoHeight > 0
            ? $"{state.VideoWidth} x {state.VideoHeight} | {state.VideoFramesPerSecond:0.###} fps"
            : "-";
        FormatChipText.Text = state?.VideoWidth > 0
            ? $"{state.VideoWidth} x {state.VideoHeight}  /  {state.VideoFramesPerSecond:0.###} FPS"
            : "NO VIDEO SIGNAL";
        SpeedText.Text = state?.SpeedMultiplier is double speed ? $"{speed:0.##}x" : "-";

        _syncingControls = true;
        try
        {
            TimelineSlider.Maximum = Math.Max(1, state?.TotalTimeMilliseconds ?? 1);
            TimelineSlider.SmallChange = 5000;
            TimelineSlider.LargeChange = 30000;
            if (!holdPositionReadout)
            {
                TimelineSlider.Value = Math.Clamp(state?.PositionMilliseconds ?? 0, 0, TimelineSlider.Maximum);
            }
            if (!_volumeDragging)
            {
                VolumeSlider.Value = Math.Clamp(state?.VolumePercent ?? 0, 0, 100);
            }

            VolumeText.Text = state?.VolumePercent is int volume ? $"{volume}%" : "-";
            MuteButton.Content = state?.Muted == true ? "\uE74F" : "\uE767";
            PlayPauseButton.Content = state?.PlayStatusCode == 2 ? "\uE769" : "\uE768";
            PlayPauseButton.ToolTip = state?.PlayStatusCode == 2 ? "Pause" : "Play";
        }
        finally
        {
            _syncingControls = false;
        }

        bool controllable = ready && state is not null && state.PlayStatusCode != -1 && !_operationInProgress;
        PlayPauseButton.IsEnabled = controllable;
        TimelineSlider.IsEnabled = controllable && state?.TotalTimeMilliseconds > 0;
        VolumeSlider.IsEnabled = ready && state?.VolumePercent is not null && !_operationInProgress;
        MuteButton.IsEnabled = ready && state?.Muted is not null && !_operationInProgress;
        OpenMediaButton.IsEnabled = _runtimeValidation.Ready && !_operationInProgress;
        if (ActionStatusText.Text.StartsWith("Waiting", StringComparison.Ordinal) || !ready)
        {
            ActionStatusText.Text = ready ? "Ready" : "Open a video to begin";
        }
        UpdateResumeAction(ready);
        UpdateSceneSelectionUi();
        if (_embedded)
        {
            ApplyEmbeddedChrome(report);
        }
    }

    private void RenderError(string message)
    {
        ConnectionText.Text = "CONNECTION ERROR";
        StatusDot.Fill = WarningBrush;
        MediaTitleText.Text = "Playback unavailable";
        SessionSubtitleText.Text = message;
        SetControlEnabled(false);
        ActionStatusText.Text = "Nothing was changed";
        UpdateResumeAction();
    }

    private void RenderRuntimeUnavailable()
    {
        ConnectionText.Text = "VIDEO ENGINE NEEDS REPAIR";
        StatusDot.Fill = WarningBrush;
        MediaTitleText.Text = "Playback engine unavailable";
        SessionSubtitleText.Text = _runtimeValidation.Summary;
        FormatChipText.Text = "NO VIDEO ENGINE";
        ProcessChipText.Text = "CONTROL BLOCKED";
        PlaybackStateText.Text = "Unavailable";
        SessionSurface.Background = (Brush)FindResource("WaitingSessionBrush");
        SetControlEnabled(false);
        OpenMediaButton.IsEnabled = false;
        ResumeSessionButton.IsEnabled = false;
        ActionStatusText.Text = VideoEngineMissingMessage;
    }

    private async void OpenMediaButton_Click(object sender, RoutedEventArgs e) =>
        await OpenMediaPickerAsync();

    private async Task OpenMediaPickerAsync()
    {
        OpenFileDialog dialog = new()
        {
            Title = "Open media in Lowbeam",
            CheckFileExists = true,
            Multiselect = false,
            Filter = MediaFileFilter
        };

        string? priorMedia = _savedSession?.MediaPath;
        if (!string.IsNullOrWhiteSpace(priorMedia) && File.Exists(priorMedia))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(priorMedia);
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        string? subtitlePath = FindSidecarSubtitle(dialog.FileName);
        await LaunchMediaAsync(dialog.FileName, subtitlePath, resumeState: null);
    }

    private async void AddQueueButton_Click(object sender, RoutedEventArgs e) =>
        await AddQueueFromPickerAsync();

    private Task AddQueueFromPickerAsync()
    {
        OpenFileDialog dialog = new()
        {
            Title = "Add media to Lowbeam Up Next",
            CheckFileExists = true,
            Multiselect = true,
            Filter = MediaFileFilter
        };

        string? priorMedia = _savedSession?.MediaPath;
        if (!string.IsNullOrWhiteSpace(priorMedia) && File.Exists(priorMedia))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(priorMedia);
        }

        if (dialog.ShowDialog(this) == true)
        {
            AddPathsToQueue(dialog.FileNames);
        }

        return Task.CompletedTask;
    }

    private async void PlayNextButton_Click(object sender, RoutedEventArgs e) =>
        await NavigateNextMediaAsync(preferQueue: true);

    private async void QueueList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (QueueList.SelectedItem is StudioQueueEntry selected)
        {
            await PlayQueueEntryAsync(selected);
        }
    }

    private void QueueList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateQueueUi();

    private void RemoveQueueButton_Click(object sender, RoutedEventArgs e) => RemoveSelectedQueueEntry();

    private void UndoQueueButton_Click(object sender, RoutedEventArgs e) => UndoQueueRemoval();

    private void ClearQueueButton_Click(object sender, RoutedEventArgs e) => ClearQueue();

    private void QueueRailButton_Click(object sender, RoutedEventArgs e)
    {
        CloseLibrary();
        CloseHistory();
        CloseScenes();
        CloseTranscript();
        CloseSettings();
        if (QueueCard.Visibility == Visibility.Visible && SideDrawer.Visibility == Visibility.Visible)
        {
            CloseQueueDrawer_Click(sender, e);
            return;
        }

        WatchInspectorPanel.Visibility = Visibility.Collapsed;
        PicturesInspectorPanel.Visibility = Visibility.Collapsed;
        SoundInspectorPanel.Visibility = Visibility.Collapsed;
        QueueCard.Visibility = Visibility.Visible;
        SetDrawerOpen(true);
        if (_queue.Count > 0)
        {
            QueueList.Focus();
            QueueList.SelectedIndex = Math.Max(0, QueueList.SelectedIndex);
        }
        else
        {
            AddQueueButton.Focus();
        }

        ActionStatusText.Text = "Up next";
    }

    private void NowPlayingRailButton_Click(object sender, RoutedEventArgs e)
    {
        CloseLibrary();
        CloseHistory();
        CloseScenes();
        CloseTranscript();
        CloseSettings();
    }

    private void LibraryRailButton_Click(object sender, RoutedEventArgs e)
    {
        CloseHistory();
        CloseScenes();
        CloseTranscript();
        CloseSettings();
        OpenLibrary();
    }

    private void HistoryRailButton_Click(object sender, RoutedEventArgs e)
    {
        CloseLibrary();
        CloseScenes();
        CloseTranscript();
        CloseSettings();
        OpenHistory();
    }

    private async void ScenesRailButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeMode != AppMode.Watch)
        {
            ActionStatusText.Text = "Scenes are for videos — switch to Watch mode first.";
            return;
        }
        CloseLibrary();
        CloseHistory();
        CloseTranscript();
        CloseSettings();
        await OpenScenesAsync(forceRefresh: false);
    }

    private void OpenLibrary()
    {
        CloseInfoToolTip();
        LibraryOverlay.Visibility = Visibility.Visible;
        LibraryRailButton.Tag = "Active";
        HistoryRailButton.Tag = null;
        ScenesRailButton.Tag = null;
        TranscriptRailButton.Tag = null;
        SettingsRailButton.Tag = null;
        NowPlayingRailButton.Tag = null;
        UpdatePlaylistUi();
        if (PlaylistList.SelectedItem is null && _playlists.Count > 0)
        {
            PlaylistList.SelectedIndex = 0;
        }

        if (_playlists.Count > 0)
        {
            PlaylistList.Focus();
        }
        else
        {
            PlaylistNameTextBox.Focus();
        }
    }

    private void CloseLibraryButton_Click(object sender, RoutedEventArgs e) => CloseLibrary();

    private void CloseLibrary()
    {
        if (LibraryOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        _similarityScanCancellation?.Cancel();
        SimilarityReviewPanel.Visibility = Visibility.Collapsed;
        LibraryOverlay.Visibility = Visibility.Collapsed;
        LibraryRailButton.Tag = null;
        if (HistoryOverlay.Visibility != Visibility.Visible &&
            ScenesOverlay.Visibility != Visibility.Visible &&
            TranscriptOverlay.Visibility != Visibility.Visible &&
            SettingsOverlay.Visibility != Visibility.Visible)
        {
            NowPlayingRailButton.Tag = "Active";
            NowPlayingRailButton.Focus();
        }
    }

    private void OpenHistory()
    {
        CloseInfoToolTip();
        HistoryOverlay.Visibility = Visibility.Visible;
        HistoryRailButton.Tag = "Active";
        LibraryRailButton.Tag = null;
        ScenesRailButton.Tag = null;
        TranscriptRailButton.Tag = null;
        SettingsRailButton.Tag = null;
        NowPlayingRailButton.Tag = null;
        UpdateRecentUi();
        if (HistoryList.SelectedItem is null && _recent.Count > 0)
        {
            HistoryList.SelectedIndex = 0;
        }

        if (_recent.Count > 0)
        {
            HistoryList.Focus();
        }
        else
        {
            HistoryRailButton.Focus();
        }
    }

    private void CloseHistoryButton_Click(object sender, RoutedEventArgs e) => CloseHistory();

    private void CloseHistory()
    {
        if (HistoryOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        HistoryOverlay.Visibility = Visibility.Collapsed;
        HistoryRailButton.Tag = null;
        if (LibraryOverlay.Visibility != Visibility.Visible &&
            ScenesOverlay.Visibility != Visibility.Visible &&
            TranscriptOverlay.Visibility != Visibility.Visible &&
            SettingsOverlay.Visibility != Visibility.Visible)
        {
            NowPlayingRailButton.Tag = "Active";
            NowPlayingRailButton.Focus();
        }
    }

    private void TranscriptRailButton_Click(object sender, RoutedEventArgs e)
    {
        CloseLibrary();
        CloseHistory();
        CloseScenes();
        CloseSettings();
        OpenTranscript();
    }

    private void OpenTranscript()
    {
        CloseInfoToolTip();
        TranscriptOverlay.Visibility = Visibility.Visible;
        TranscriptRailButton.Tag = "Active";
        LibraryRailButton.Tag = null;
        HistoryRailButton.Tag = null;
        ScenesRailButton.Tag = null;
        SettingsRailButton.Tag = null;
        NowPlayingRailButton.Tag = null;

        bool verifiedMedia = _lastReport?.Status == ProbeStatus.Ready &&
            _ownedMediaPath is not null &&
            File.Exists(_ownedMediaPath);
        ChooseTranscriptButton.IsEnabled = verifiedMedia && !_operationInProgress;
        RefreshTranscriptGenerationUi(verifiedMedia);
        RefreshHardToHearUi(verifiedMedia);
        if (!verifiedMedia)
        {
            ClearTranscriptDocument(
                "Open a video to search its subtitles",
                "Transcript search binds each timestamp to the exact media session Lowbeam controls.",
                "No subtitle file was read.");
            TranscriptRailButton.Focus();
            return;
        }

        if (_transcriptDocument is not null &&
            _loadedTranscriptMediaPath?.Equals(_ownedMediaPath, StringComparison.OrdinalIgnoreCase) == true &&
            _transcriptDocument.Availability == TimedTextAvailability.Ready)
        {
            RefreshTranscriptResults();
            TranscriptSearchTextBox.Focus();
            return;
        }

        string? searchableSidecar = IsSearchableTimedText(_ownedSubtitlePath)
            ? _ownedSubtitlePath
            : null;
        if (searchableSidecar is null)
        {
            ClearTranscriptDocument(
                "Choose local timed text",
                "No searchable SRT or WebVTT sidecar is attached to this session. Choose one to search it locally; playback will not be restarted.",
                "No timed text loaded.");
            ChooseTranscriptButton.Focus();
            return;
        }

        LoadTranscriptDocument(searchableSidecar, _ownedMediaPath, announce: false);
        TranscriptSearchTextBox.Focus();
    }

    internal void PrepareTranscriptPreview(string timedTextPath, string? query = null)
    {
        TranscriptOverlay.Visibility = Visibility.Visible;
        TranscriptRailButton.Tag = "Active";
        NowPlayingRailButton.Tag = null;
        ChooseTranscriptButton.IsEnabled = false;
        LoadTranscriptDocument(timedTextPath, mediaPath: null, announce: false);
        TranscriptSearchTextBox.Text = query ?? string.Empty;
        RefreshTranscriptResults();
    }

    internal void PrepareHardToHearPreview(string originalPath, string relaxedPath)
    {
        TimedTextDocument original = TimedTextService.Load(originalPath);
        TimedTextDocument relaxed = TimedTextService.Load(relaxedPath);
        long rangeStart = Math.Min(original.Cues.Min(cue => cue.StartMilliseconds), relaxed.Cues.Min(cue => cue.StartMilliseconds));
        long rangeEnd = Math.Max(original.Cues.Max(cue => cue.EndMilliseconds), relaxed.Cues.Max(cue => cue.EndMilliseconds));
        _hardToHearResult = new(
            original,
            relaxed,
            rangeStart,
            rangeEnd,
            LocalTranscriptionLanguage.English,
            FromCache: true);
        _hardToHearBookmark = new(
            Guid.NewGuid(),
            "preview-media.mp4",
            1,
            0,
            rangeStart,
            "Quiet dialogue",
            DateTimeOffset.UtcNow,
            rangeEnd);
        TranscriptOverlay.Visibility = Visibility.Visible;
        TranscriptRailButton.Tag = "Active";
        NowPlayingRailButton.Tag = null;
        ShowHardToHearReview();
    }

    private void CloseTranscriptButton_Click(object sender, RoutedEventArgs e) => CloseTranscript();

    private void CloseTranscript()
    {
        if (TranscriptOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        TranscriptOverlay.Visibility = Visibility.Collapsed;
        TranscriptRailButton.Tag = null;
        if (LibraryOverlay.Visibility != Visibility.Visible &&
            HistoryOverlay.Visibility != Visibility.Visible &&
            ScenesOverlay.Visibility != Visibility.Visible &&
            SettingsOverlay.Visibility != Visibility.Visible)
        {
            NowPlayingRailButton.Tag = "Active";
            NowPlayingRailButton.Focus();
        }
    }

    private async void SettingsRailButton_Click(object sender, RoutedEventArgs e)
    {
        CloseLibrary();
        CloseHistory();
        CloseScenes();
        CloseTranscript();
        await OpenSettingsAsync();
    }

    private async Task OpenSettingsAsync()
    {
        _ = CaptureFrozenBackdropForModalAsync();
        CloseInfoToolTip();
        SettingsOverlay.Visibility = Visibility.Visible;
        SettingsRailButton.Tag = "Active";
        LibraryRailButton.Tag = null;
        HistoryRailButton.Tag = null;
        ScenesRailButton.Tag = null;
        TranscriptRailButton.Tag = null;
        NowPlayingRailButton.Tag = null;
        UpdateFileAssociationUi();
        RefreshToolStatus();
        RefreshGeminiKeySettingsUi();
        RefreshCloudGpuSettingsUi();
        RefreshCacheSettingsUi();
        await UpdateGpuSettingsStatusAsync();
        RegisterFileAssociationButton.Focus();
    }

    internal async Task PrepareSettingsPreviewAsync()
    {
        SettingsOverlay.Visibility = Visibility.Visible;
        SettingsRailButton.Tag = "Active";
        NowPlayingRailButton.Tag = null;
        UpdateFileAssociationUi();
        RefreshToolStatus();
        RefreshGeminiKeySettingsUi();
        RefreshCloudGpuSettingsUi();
        RefreshCacheSettingsUi();
        await UpdateGpuSettingsStatusAsync();
    }

    private void CloseSettingsButton_Click(object sender, RoutedEventArgs e) => CloseSettings();

    private void CloseSettings()
    {
        if (SettingsOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        SettingsOverlay.Visibility = Visibility.Collapsed;
        SettingsRailButton.Tag = null;
        if (LibraryOverlay.Visibility != Visibility.Visible &&
            HistoryOverlay.Visibility != Visibility.Visible &&
            ScenesOverlay.Visibility != Visibility.Visible &&
            TranscriptOverlay.Visibility != Visibility.Visible)
        {
            NowPlayingRailButton.Tag = "Active";
            NowPlayingRailButton.Focus();
        }
    }

    // The installed copy puts itself in Open with as "Lowbeam" so Windows never shows the file name instead.
    // Per-user and reversible; it never sets the Windows default. A copy run from a build folder never registers.
    private void AutoRegisterFileAssociation()
    {
        try
        {
            string exe = GetApplicationExecutablePath();
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Lowbeam");
            string marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lowbeam", "open_with_removed.txt");
            if (!exe.StartsWith(installed, StringComparison.OrdinalIgnoreCase) || File.Exists(marker))
            {
                return;
            }

            if (_fileAssociationService.Inspect(exe).State != WindowsAssociationState.Registered)
            {
                _fileAssociationService.Register(exe);
            }
        }
        catch (Exception exception) when (IsFileAssociationFailure(exception) || exception is IOException)
        {
        }
    }

    private void RegisterFileAssociationButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lowbeam", "open_with_removed.txt"));
        }
        catch (IOException)
        {
        }

        try
        {
            WindowsAssociationStatus before = _fileAssociationService.Inspect(GetApplicationExecutablePath());
            WindowsAssociationStatus after = _fileAssociationService.Register(before.ExecutablePath);
            ApplyFileAssociationStatus(after);
            SettingsStatusText.Text = before.State == WindowsAssociationState.NeedsRepair
                ? "Lowbeam's per-user Open with registration was repaired. Your Windows default was not changed."
                : "Lowbeam is now in the Open with list for your video and audio files. Your Windows default was not changed.";
        }
        catch (Exception exception) when (IsFileAssociationFailure(exception))
        {
            SettingsStatusText.Text = $"Windows registration was not changed: {exception.Message}";
            UpdateFileAssociationUi();
        }
    }

    private void RemoveFileAssociationButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lowbeam");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "open_with_removed.txt"), "Removed on purpose; do not re-register at launch.");
            WindowsAssociationStatus status = _fileAssociationService.Unregister(GetApplicationExecutablePath());
            ApplyFileAssociationStatus(status);
            SettingsStatusText.Text = "Lowbeam was removed from Open with. Nothing else was changed.";
        }
        catch (Exception exception) when (IsFileAssociationFailure(exception))
        {
            SettingsStatusText.Text = $"Windows registration could not be removed: {exception.Message}";
            UpdateFileAssociationUi();
        }
    }

    private void OpenWindowsDefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
            SettingsStatusText.Text = "Windows Default apps opened. Windows keeps the final choice under your control.";
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            SettingsStatusText.Text = $"Windows Default apps could not be opened: {exception.Message}";
        }
    }

    private void UpdateFileAssociationUi()
    {
        try
        {
            ApplyFileAssociationStatus(_fileAssociationService.Inspect(GetApplicationExecutablePath()));
        }
        catch (Exception exception) when (IsFileAssociationFailure(exception))
        {
            FileAssociationStatusDot.Fill = WarningBrush;
            FileAssociationStateText.Text = "UNAVAILABLE";
            FileAssociationSummaryText.Text = exception.Message;
            RegisterFileAssociationButton.IsEnabled = false;
            RemoveFileAssociationButton.IsEnabled = false;
        }
    }

    private void ApplyFileAssociationStatus(WindowsAssociationStatus status)
    {
        FileAssociationSummaryText.Text = status.Summary;
        FileAssociationStateText.Text = status.State switch
        {
            WindowsAssociationState.Registered => "AVAILABLE IN OPEN WITH",
            WindowsAssociationState.NeedsRepair => "NEEDS REPAIR",
            _ => "NOT REGISTERED"
        };
        FileAssociationStatusDot.Fill = status.State switch
        {
            WindowsAssociationState.Registered => ReadyBrush,
            WindowsAssociationState.NeedsRepair => WarningBrush,
            _ => IdleBrush
        };
        RegisterFileAssociationButton.Content = status.State switch
        {
            WindowsAssociationState.Registered => "Repair registration",
            WindowsAssociationState.NeedsRepair => "Repair registration",
            _ => "Register"
        };
        RegisterFileAssociationButton.IsEnabled = true;
        RemoveFileAssociationButton.IsEnabled = status.State != WindowsAssociationState.NotRegistered;
    }

    private async Task UpdateGpuSettingsStatusAsync()
    {
        RtxGpuText.Text = "Checking your graphics card…";
        (string? gpuName, bool hardwareVisible) = await Task.Run(() => (GpuPicker.PickName(), GpuPicker.HardwareVisible));
        bool isNvidiaRtx = gpuName is not null && gpuName.Contains("RTX", StringComparison.OrdinalIgnoreCase);
        RtxGpuText.Text = gpuName is not null
            ? gpuName
            : (hardwareVisible ? "Hardware GPU detected" : "Software renderer only in this session");
        RtxAvailabilityText.Text = isNvidiaRtx ? "AVAILABLE" : "UNAVAILABLE";
        RtxAvailabilityText.Foreground = isNvidiaRtx ? ReadyBrush : WarningBrush;
        UpdateRtxSettingsRows();
    }

    private static string GetApplicationExecutablePath() =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, WindowsFileAssociationService.ApplicationExecutableName);

    private static bool IsFileAssociationFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception;

    private void ChooseTranscriptButton_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is null || _lastReport?.Status != ProbeStatus.Ready)
        {
            return;
        }

        OpenFileDialog dialog = new()
        {
            Title = "Choose local timed text for Lowbeam search",
            CheckFileExists = true,
            Multiselect = false,
            Filter = "Timed text|*.srt;*.vtt|SubRip subtitles|*.srt|WebVTT captions|*.vtt"
        };
        string? directory = Path.GetDirectoryName(_ownedMediaPath);
        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
        {
            dialog.InitialDirectory = directory;
        }

        if (dialog.ShowDialog(this) == true)
        {
            LoadTranscriptDocument(dialog.FileName, _ownedMediaPath, announce: true);
            TranscriptSearchTextBox.Focus();
        }
    }

    private async void GenerateTranscriptButton_Click(object sender, RoutedEventArgs e)
    {
        if (_transcriptionCancellation is not null)
        {
            _transcriptionCancellation.Cancel();
            TranscriptStatusText.Text = "Cancelling local transcription…";
            return;
        }

        if (_ownedMediaPath is null || _lastReport?.Status != ProbeStatus.Ready)
        {
            return;
        }
        if (_subEngine == LocalTranscriptionEngine.GeminiTranscribe1 && !ConfirmGeminiCloudCallIfNeeded(_ownedMediaPath))
        {
            TranscriptStatusText.Text = "Cloud transcription cancelled.";
            return;
        }

        LocalTranscriptionAdmission? admission = GetTranscriptionAdmission();
        bool pythonEngineReady = _subEngine switch
        {
            LocalTranscriptionEngine.Qwen3Asr => File.Exists(LowbeamPaths.QwenPython) && File.Exists(LowbeamPaths.Qwen3AsrScript),
            LocalTranscriptionEngine.FasterWhisperLargeV3 => File.Exists(LowbeamPaths.AudioPython) && File.Exists(LowbeamPaths.WhisperBilingualScript),
            LocalTranscriptionEngine.ParakeetV3 => File.Exists(LowbeamPaths.AudioPython) && File.Exists(LowbeamPaths.ParakeetAsrScript),
            _ => false
        };
        if (admission?.Ready != true && _subEngine != LocalTranscriptionEngine.GeminiTranscribe1 && !pythonEngineReady)
        {
            TranscriptStatusText.Text = admission?.Summary ??
                "The private local speech model is not installed yet.";
            return;
        }
        LocalTranscriptionWorkerManifest manifest = admission?.Manifest ?? new LocalTranscriptionWorkerManifest(
            _subEngine == LocalTranscriptionEngine.GeminiTranscribe1 ? "gemini-transcribe-1" : "python-local-asr",
            "1", string.Empty, 0, string.Empty, string.Empty,
            _subEngine == LocalTranscriptionEngine.GeminiTranscribe1 ? "Gemini Transcribe 1" : _subEngine.ToString(),
            0, string.Empty, []);

        CancellationTokenSource transcriptionCts = new();
        _transcriptionCancellation = transcriptionCts;
        GenerateTranscriptButtonText.Text = "Cancel";
        ChooseTranscriptButton.IsEnabled = false;
        TranscriptSearchTextBox.IsEnabled = false;
        string mediaPath = _ownedMediaPath;
        Progress<LocalTranscriptionProgress> progress = new(update =>
        {
            TranscriptStatusText.Text = update.Detail;
            if (!_operationInProgress && !string.IsNullOrWhiteSpace(update.Detail))
            {
                ActionStatusText.Text = update.Detail;
            }
        });
        try
        {
            LocalTranscriptionService service = new(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Lowbeam",
                    "Transcription"),
                FfmpegRuntimeValidator.Validate(),
                manifest,
                new WhisperCppTranscriptionWorker())
            {
                ViewerPositionMilliseconds = () => _engine?.Read()?.PositionMilliseconds ?? 0
            };
            long startAt = _engine?.Read()?.PositionMilliseconds ?? 0;
            LocalTranscriptionResult result = await service.GenerateAsync(
                mediaPath,
                new LocalTranscriptionOptions(
                    _transcriptionLanguage,
                    RemoveMusic: _subsIgnoreMusic || !_stemMusicOn,
                    CleanAudio: false,
                    RelaxedSpeechFiltering: _subsCatchQuiet,
                    SoundCaptions: _soundCuesEnabled,
                    TranslateToEnglishFlag: _translateToEnglish,
                    Engine: _subEngine,
                    PreCleanedAudioPath: GetActiveCleanedAudioPathForSubtitles(mediaPath),
                    AudioPipelineHash: GetActiveAudioPipelineHash(mediaPath)),
                progress,
                transcriptionCts.Token,
                onPartial: path =>
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!transcriptionCts.IsCancellationRequested &&
                            _ownedMediaPath?.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) == true)
                        {
                            _ownedSubtitlePath = path;
                            _subsGenerated = true;
                            _engine?.ReloadSubtitle(path);
                            LoadTranscriptDocument(path, mediaPath, announce: false);
                            RefreshLockedSubtitlesUi();
                        }
                    });
                },
                startMilliseconds: startAt,
                useCache: false);
            if (_ownedMediaPath?.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) != true)
            {
                TranscriptStatusText.Text = "Transcript finished, but the active video changed, so it was not attached.";
                return;
            }

            _ownedSubtitlePath = result.Document.SourcePath;
            _subsGenerated = true;
            LoadTranscriptDocument(result.Document.SourcePath, mediaPath, announce: true);
            _engine?.ReloadSubtitle(result.Document.SourcePath);
            RefreshLockedSubtitlesUi();
            bool usedGemini = _subEngine == LocalTranscriptionEngine.GeminiTranscribe1;
            TranscriptStatusText.Text = result.FromCache
                ? $"Verified cached transcript loaded · {(usedGemini ? "Gemini Transcribe 1" : result.ModelName)}"
                : usedGemini
                    ? "Generated via Gemini Transcribe 1 · original media unchanged"
                    : $"Generated locally · {result.ModelName} · original media unchanged";
            TranscriptSearchTextBox.Focus();
        }
        catch (OperationCanceledException)
        {
            TranscriptStatusText.Text = "Local transcription cancelled; no partial result was kept.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
                InvalidOperationException or TimeoutException or ArgumentException)
        {
            TranscriptStatusText.Text = $"Local transcription could not finish: {exception.Message}";
        }
        finally
        {
            _transcriptionCancellation.Dispose();
            _transcriptionCancellation = null;
            GenerateTranscriptButtonText.Text = "Generate locally";
            TranscriptSearchTextBox.IsEnabled = true;
            bool verifiedMedia = _lastReport?.Status == ProbeStatus.Ready &&
                _ownedMediaPath is not null && File.Exists(_ownedMediaPath);
            ChooseTranscriptButton.IsEnabled = verifiedMedia && !_operationInProgress;
            RefreshTranscriptGenerationUi(verifiedMedia);
            RefreshHardToHearUi(verifiedMedia);
        }
    }

    private LocalTranscriptionAdmission? GetTranscriptionAdmission() =>
        _transcriptionRuntimeStore.TryLoad() ?? _transcriptionRuntimeStore.TryRegisterInstalledDefault();

    private void RefreshTranscriptGenerationUi(bool verifiedMedia)
    {
        if (_transcriptionCancellation is not null)
        {
            GenerateTranscriptButton.IsEnabled = true;
            return;
        }

        LocalTranscriptionAdmission? admission = verifiedMedia ? GetTranscriptionAdmission() : null;
        bool geminiReady = _subEngine == LocalTranscriptionEngine.GeminiTranscribe1 && GeminiApiKeyStore.HasKey();
        bool pythonEngineReady = _subEngine switch
        {
            LocalTranscriptionEngine.Qwen3Asr => File.Exists(LowbeamPaths.QwenPython) && File.Exists(LowbeamPaths.Qwen3AsrScript),
            LocalTranscriptionEngine.FasterWhisperLargeV3 => File.Exists(LowbeamPaths.AudioPython) && File.Exists(LowbeamPaths.WhisperBilingualScript),
            LocalTranscriptionEngine.ParakeetV3 => File.Exists(LowbeamPaths.AudioPython) && File.Exists(LowbeamPaths.ParakeetAsrScript),
            _ => false
        };
        string engineLabel = _subEngine switch
        {
            LocalTranscriptionEngine.Qwen3Asr => "Qwen3-ASR 1.7B",
            LocalTranscriptionEngine.FasterWhisperLargeV3 => "Whisper Large-v3",
            LocalTranscriptionEngine.ParakeetV3 => "Parakeet v3",
            _ => "Whisper Turbo"
        };
        GenerateTranscriptButton.IsEnabled = verifiedMedia && (admission?.Ready == true || geminiReady || pythonEngineReady) && !_operationInProgress;
        GenerateTranscriptButton.ToolTip = _subEngine == LocalTranscriptionEngine.GeminiTranscribe1
            ? (geminiReady
                ? "Create searchable timed text using Gemini Transcribe 1 (Ultra credits). The original video is not changed."
                : "Add your Google AI Studio API key in Settings to use Gemini Transcribe 1.")
            : pythonEngineReady
                ? $"Create searchable timed text locally on this PC with {engineLabel}. The original video is not changed."
                : admission?.Ready == true
                    ? $"Create searchable timed text on this PC with {admission.Manifest.ModelName}. The original video is not changed."
                    : admission?.Summary ?? "The private local speech model needs setup before transcript generation.";
    }

    private void TranscriptLanguageButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is not null)
        {
            foreach (MenuItem item in button.ContextMenu.Items.OfType<MenuItem>())
            {
                item.IsChecked = item.Tag is string value &&
                    Enum.TryParse(value, out LocalTranscriptionLanguage language) &&
                    language == _transcriptionLanguage;
            }
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.IsOpen = true;
        }
    }

    private void TranscriptionLanguageMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string value } ||
            !Enum.TryParse(value, out LocalTranscriptionLanguage language))
        {
            return;
        }
        _transcriptionLanguage = language;
        SaveSubtitleLanguage(language);
        SyncLanguageMenus();
        TranscriptStatusText.Text = language switch
        {
            LocalTranscriptionLanguage.Auto => "Auto-detect listens per utterance so mixed speech stays accurate without translating.",
            LocalTranscriptionLanguage.BilingualEnEs => "Bilingual mode listens per utterance for English and Spanish without locking to one language.",
            LocalTranscriptionLanguage.Translate => "New local transcription will listen in any language and write English subtitles. English is the only language it can translate into.",
            _ => $"New local transcription will recognize {TranscriptLanguageButtonText.Text} without translating it."
        };
        ActionStatusText.Text = $"Subtitle language: {TranscriptLanguageButtonText.Text}";
        // Apply it to the video that is playing now, not only the next one.
        RegenerateSubtitles($"Rewriting subtitles: {TranscriptLanguageButtonText.Text}…");
    }

    private void RefreshHardToHearUi(bool verifiedMedia)
    {
        StudioBookmark[] ranges = verifiedMedia && _ownedMediaPath is not null
            ? _bookmarks
                .Where(bookmark => bookmark.IsRange &&
                    bookmark.Availability == PlaylistItemAvailability.Ready &&
                    bookmark.MediaPath.Equals(_ownedMediaPath, StringComparison.OrdinalIgnoreCase) &&
                    bookmark.EndPositionMilliseconds - bookmark.PositionMilliseconds <= 10 * 60 * 1_000)
                .OrderBy(bookmark => bookmark.PositionMilliseconds)
                .ToArray()
            : [];
        HardToHearRangeMenu.Items.Clear();
        foreach (StudioBookmark range in ranges)
        {
            MenuItem item = new()
            {
                Header = $"{range.Label} · {range.RangeLabel}",
                Tag = range
            };
            System.Windows.Automation.AutomationProperties.SetName(
                item,
                $"Transcribe hard-to-hear speech in {range.Label}, {range.RangeLabel}");
            item.Click += HardToHearRangeMenuItem_Click;
            HardToHearRangeMenu.Items.Add(item);
        }
        HardToHearButton.IsEnabled = ranges.Length > 0 &&
            _transcriptionCancellation is null &&
            !_operationInProgress;
        HardToHearButton.ToolTip = ranges.Length > 0
            ? "Choose a saved range. Lowbeam keeps the first transcript and a separately labeled relaxed retry for comparison."
            : "Save a range in Scenes first. Hard-to-hear review never processes the whole video by accident.";
        TranscriptLanguageButton.IsEnabled = _transcriptionCancellation is null && !_operationInProgress;
    }

    private void HardToHearButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is not null)
        {
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.IsOpen = true;
        }
    }

    private async void HardToHearRangeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: StudioBookmark range })
        {
            await GenerateHardToHearRangeAsync(range);
        }
    }

    private async Task GenerateHardToHearRangeAsync(StudioBookmark range)
    {
        if (_ownedMediaPath is null ||
            _lastReport?.Status != ProbeStatus.Ready ||
            range.EndPositionMilliseconds is not long rangeEnd ||
            !range.MediaPath.Equals(_ownedMediaPath, StringComparison.OrdinalIgnoreCase))
        {
            TranscriptStatusText.Text = "Save a moment from the current video first.";
            return;
        }
        LocalTranscriptionAdmission? admission = GetTranscriptionAdmission();
        if (admission?.Ready != true)
        {
            TranscriptStatusText.Text = admission?.Summary ?? "The private local speech model is not installed yet.";
            return;
        }

        string mediaPath = _ownedMediaPath;
        _transcriptionCancellation = new CancellationTokenSource();
        GenerateTranscriptButtonText.Text = "Cancel";
        GenerateTranscriptButton.IsEnabled = true;
        ChooseTranscriptButton.IsEnabled = false;
        TranscriptSearchTextBox.IsEnabled = false;
        RefreshHardToHearUi(verifiedMedia: true);
        Progress<LocalTranscriptionProgress> progress = new(update => TranscriptStatusText.Text = update.Detail);
        try
        {
            LocalTranscriptionService service = new(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Lowbeam",
                    "Transcription"),
                FfmpegRuntimeValidator.Validate(),
                admission.Manifest,
                new WhisperCppTranscriptionWorker());
            HardToHearTranscriptionResult result = await service.GenerateHardToHearRangeAsync(
                mediaPath,
                range.PositionMilliseconds,
                rangeEnd,
                _transcriptionLanguage,
                progress,
                _transcriptionCancellation.Token);
            if (_ownedMediaPath?.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) != true)
            {
                TranscriptStatusText.Text = "Speech review finished, but the active video changed, so it was not shown.";
                return;
            }
            _hardToHearResult = result;
            _hardToHearBookmark = range;
            ShowHardToHearReview();
            TranscriptStatusText.Text = result.FromCache
                ? "Verified speech-review alternatives loaded from the private cache. Neither is confirmed."
                : "Original and relaxed alternatives are ready. Compare both with the recording before choosing.";
        }
        catch (OperationCanceledException)
        {
            TranscriptStatusText.Text = "Hard-to-hear review cancelled; no partial result was kept.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
                InvalidOperationException or TimeoutException or ArgumentException)
        {
            TranscriptStatusText.Text = $"Hard-to-hear review could not finish: {exception.Message}";
        }
        finally
        {
            _transcriptionCancellation.Dispose();
            _transcriptionCancellation = null;
            GenerateTranscriptButtonText.Text = "Generate locally";
            TranscriptSearchTextBox.IsEnabled = true;
            bool verifiedMedia = _lastReport?.Status == ProbeStatus.Ready &&
                _ownedMediaPath is not null && File.Exists(_ownedMediaPath);
            ChooseTranscriptButton.IsEnabled = verifiedMedia && !_operationInProgress;
            RefreshTranscriptGenerationUi(verifiedMedia);
            RefreshHardToHearUi(verifiedMedia);
        }
    }

    private void ShowHardToHearReview()
    {
        if (_hardToHearResult is null || _hardToHearBookmark is null)
        {
            return;
        }
        HardToHearReviewTitleText.Text = $"{_hardToHearBookmark.Label} · {_hardToHearBookmark.RangeLabel} · {new LocalTranscriptionOptions(_hardToHearResult.Language).LanguageLabel}";
        HardToHearOriginalText.Text = FormatSpeechReview(_hardToHearResult.Original);
        HardToHearRelaxedText.Text = FormatSpeechReview(_hardToHearResult.RelaxedAlternative);
        TranscriptResultsList.Visibility = Visibility.Collapsed;
        TranscriptEmptyPanel.Visibility = Visibility.Collapsed;
        HardToHearReviewPanel.Visibility = Visibility.Visible;
        HardToHearOriginalText.Focus();
    }

    private static string FormatSpeechReview(TimedTextDocument document) => string.Join(
        Environment.NewLine,
        document.Cues.Select(cue => cue.Text));

    private void CloseHardToHearReviewButton_Click(object sender, RoutedEventArgs e)
    {
        HardToHearReviewPanel.Visibility = Visibility.Collapsed;
        RefreshTranscriptResults();
        TranscriptSearchTextBox.Focus();
    }

    private void UseHardToHearOriginalButton_Click(object sender, RoutedEventArgs e) =>
        UseEditedHardToHearDocument(
            _hardToHearResult?.Original,
            HardToHearOriginalText.Text,
            "Edited original-audio review loaded for search; the recognized original remains retained.");

    private void UseHardToHearRelaxedButton_Click(object sender, RoutedEventArgs e) =>
        UseEditedHardToHearDocument(
            _hardToHearResult?.RelaxedAlternative,
            HardToHearRelaxedText.Text,
            "Edited relaxed alternative loaded for search; more words do not mean greater accuracy.");

    private void UseEditedHardToHearDocument(
        TimedTextDocument? document,
        string reviewedText,
        string status)
    {
        if (document is null || _hardToHearResult is null || _ownedMediaPath is null)
        {
            return;
        }
        try
        {
            TimedTextDocument reviewed = HardToHearReviewStore.SaveReviewedCopy(
                document,
                _hardToHearResult.RangeStartMilliseconds,
                _hardToHearResult.RangeEndMilliseconds,
                reviewedText);
            HardToHearReviewPanel.Visibility = Visibility.Collapsed;
            LoadTranscriptDocument(reviewed.SourcePath, _ownedMediaPath, announce: true);
            TranscriptStatusText.Text = status;
            TranscriptSearchTextBox.Focus();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            TranscriptStatusText.Text = $"Reviewed transcript was not saved: {exception.Message}";
        }
    }

    private void MarkOriginalUnclearButton_Click(object sender, RoutedEventArgs e)
    {
        HardToHearOriginalText.Text = "[unclear or inaudible]";
        HardToHearOriginalText.Focus();
        HardToHearOriginalText.SelectAll();
        TranscriptStatusText.Text = "Original pass marked unclear for review; the recognized text remains retained separately.";
    }

    private void MarkRelaxedUnclearButton_Click(object sender, RoutedEventArgs e)
    {
        HardToHearRelaxedText.Text = "[unclear or inaudible]";
        HardToHearRelaxedText.Focus();
        HardToHearRelaxedText.SelectAll();
        TranscriptStatusText.Text = "Relaxed alternative marked unclear for review; the generated alternative remains retained separately.";
    }

    private void ExportOriginalReviewButton_Click(object sender, RoutedEventArgs e) =>
        ExportHardToHearReview(HardToHearOriginalText.Text, "original");

    private void ExportRelaxedReviewButton_Click(object sender, RoutedEventArgs e) =>
        ExportHardToHearReview(HardToHearRelaxedText.Text, "alternative");

    private void ExportHardToHearReview(string reviewedText, string variant)
    {
        if (_hardToHearResult is null || _hardToHearBookmark is null)
        {
            return;
        }

        SaveFileDialog dialog = new()
        {
            Title = "Export reviewed Lowbeam subtitle",
            AddExtension = true,
            DefaultExt = ".srt",
            Filter = "SubRip subtitles|*.srt",
            FileName = $"{SanitizeFileName(_hardToHearBookmark.Label)}-{variant}-reviewed.srt",
            OverwritePrompt = false
        };
        string? mediaDirectory = _ownedMediaPath is null ? null : Path.GetDirectoryName(_ownedMediaPath);
        if (!string.IsNullOrWhiteSpace(mediaDirectory) && Directory.Exists(mediaDirectory))
        {
            dialog.InitialDirectory = mediaDirectory;
        }
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            HardToHearReviewStore.ExportReviewedCopy(
                dialog.FileName,
                _hardToHearResult.RangeStartMilliseconds,
                _hardToHearResult.RangeEndMilliseconds,
                reviewedText);
            TranscriptStatusText.Text = $"Reviewed {variant} exported as {Path.GetFileName(dialog.FileName)}; original media and generated alternatives were unchanged.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            TranscriptStatusText.Text = $"Reviewed subtitle was not exported: {exception.Message}";
        }
    }

    private static string SanitizeFileName(string value)
    {
        string sanitized = string.Concat(value.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '-' : character)).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "hard-to-hear" : sanitized;
    }

    private async void ReplayHardToHearRangeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_hardToHearBookmark is null)
        {
            return;
        }
        bool sought = await ExecuteControlAsync(new ControlRequest(
            ControlKind.Seek,
            _hardToHearBookmark.PositionMilliseconds));
        bool played = sought && await ExecuteControlAsync(new ControlRequest(ControlKind.Play, 2));
        TranscriptStatusText.Text = played
            ? $"Replaying original audio from {_hardToHearBookmark.RangeLabel}."
            : "The player did not verify the requested original-audio replay.";
    }

    private void LoadTranscriptDocument(string path, string? mediaPath, bool announce)
    {
        try
        {
            TimedTextDocument document = TimedTextService.Load(path);
            _transcriptDocument = document;
            _loadedTranscriptMediaPath = mediaPath;
            TranscriptSearchTextBox.Clear();
            TranscriptSubtitleText.Text = $"{document.DisplayName}  ·  {document.FormatLabel}  ·  {document.Cues.Count:N0} cues  ·  local only";
            TranscriptStatusText.Text = document.IgnoredBlockCount > 0
                ? $"Loaded locally; ignored {document.IgnoredBlockCount} malformed blocks. Playback subtitles were not changed."
                : "Loaded locally for search. Playback subtitles were not changed or re-verified.";
            RefreshTranscriptResults();
            LoadSiblingNativeOrTranslatedTranscript(path);
            RefreshTranscriptViews();
            RefreshLockedSubtitlesUi();
            if (announce)
            {
                ActionStatusText.Text = "Local timed text indexed; playback was not changed";
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            NotSupportedException or ArgumentException)
        {
            ClearTranscriptDocument(
                "Timed text could not be indexed",
                exception.Message,
                "Nothing was loaded and playback was not changed.");
        }
    }

    private void ClearTranscriptDocument(string title, string body, string status)
    {
        _transcriptDocument = null;
        _loadedTranscriptMediaPath = null;
        _transcriptResults.Clear();
        TranscriptSearchTextBox.Clear();
        TranscriptResultsList.Visibility = Visibility.Collapsed;
        TranscriptEmptyPanel.Visibility = Visibility.Visible;
        TranscriptEmptyTitleText.Text = title;
        TranscriptEmptyBodyText.Text = body;
        TranscriptSubtitleText.Text = "Search a local SRT or WebVTT file";
        TranscriptCountText.Text = "No text loaded";
        TranscriptStatusText.Text = status;
        ClearCachedTranscriptViews();
        CancelTranscriptInlineEdit();
        _manualTranslateCts?.Cancel();
        RefreshTranscriptViews();
        UpdateTranscriptSelectionUi();
    }

    private static bool IsSearchableTimedText(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        File.Exists(path) &&
        Path.GetExtension(path) is string extension &&
        (extension.Equals(".srt", StringComparison.OrdinalIgnoreCase) ||
         extension.Equals(".vtt", StringComparison.OrdinalIgnoreCase));

    private void TranscriptSearchTextBox_TextChanged(object sender, TextChangedEventArgs e) =>
        RefreshTranscriptResults();

    private async void TranscriptSearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && GoToTranscriptButton.IsEnabled)
        {
            e.Handled = true;
            await GoToSelectedTranscriptAsync();
        }
        else if (e.Key == Key.Down && TranscriptResultsList.Items.Count > 0)
        {
            e.Handled = true;
            TranscriptResultsList.Focus();
            TranscriptResultsList.SelectedIndex = Math.Max(0, TranscriptResultsList.SelectedIndex);
        }
    }

    private void ClearTranscriptSearchButton_Click(object sender, RoutedEventArgs e)
    {
        TranscriptSearchTextBox.Clear();
        TranscriptSearchTextBox.Focus();
    }

    private void RefreshTranscriptResults()
    {
        ClearTranscriptSearchButton.IsEnabled = !string.IsNullOrWhiteSpace(TranscriptSearchTextBox.Text);
        if (_transcriptDocument is null)
        {
            return;
        }

        if (_transcriptDocument.Availability != TimedTextAvailability.Ready)
        {
            ClearTranscriptDocument(
                "Timed text changed or moved",
                "Choose the file again so Lowbeam never searches stale text or seeks from uncertain timestamps.",
                "The prior timed-text identity is no longer current.");
            return;
        }

        long? selectedPosition = (TranscriptResultsList.SelectedItem as TimedTextSearchHit)?.StartMilliseconds;
        IReadOnlyList<TimedTextSearchHit> results = TimedTextService.Search(
            _transcriptDocument,
            TranscriptSearchTextBox.Text);
        _transcriptResults.Clear();
        foreach (TimedTextSearchHit result in results)
        {
            _transcriptResults.Add(result);
        }

        bool hasResults = _transcriptResults.Count > 0;
        TranscriptResultsList.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
        TranscriptEmptyPanel.Visibility = hasResults ? Visibility.Collapsed : Visibility.Visible;
        if (!hasResults)
        {
            TranscriptEmptyTitleText.Text = string.IsNullOrWhiteSpace(TranscriptSearchTextBox.Text)
                ? "No timed-text cues found"
                : "No transcript matches";
            TranscriptEmptyBodyText.Text = string.IsNullOrWhiteSpace(TranscriptSearchTextBox.Text)
                ? "Choose another SRT or WebVTT file."
                : "Try fewer words or a different phrase. The local index is unchanged.";
        }

        TranscriptCountText.Text = string.IsNullOrWhiteSpace(TranscriptSearchTextBox.Text)
            ? _transcriptDocument.Cues.Count > _transcriptResults.Count
                ? $"Showing {_transcriptResults.Count:N0} of {_transcriptDocument.Cues.Count:N0} cues"
                : $"{_transcriptDocument.Cues.Count:N0} cues"
            : _transcriptResults.Count == TimedTextService.MaximumSearchResults
                ? $"First {_transcriptResults.Count:N0} matches"
                : _transcriptResults.Count == 1 ? "1 match" : $"{_transcriptResults.Count:N0} matches";
        TranscriptResultsList.SelectedItem = selectedPosition is long position
            ? _transcriptResults.FirstOrDefault(result => result.StartMilliseconds == position)
            : _transcriptResults.FirstOrDefault();
        UpdateTranscriptSelectionUi();
    }

    private void TranscriptResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateTranscriptSelectionUi();

    private async void TranscriptResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) =>
        await GoToSelectedTranscriptAsync();

    private async void GoToTranscriptButton_Click(object sender, RoutedEventArgs e) =>
        await GoToSelectedTranscriptAsync();

    private async Task GoToSelectedTranscriptAsync()
    {
        if (TranscriptResultsList.SelectedItem is not TimedTextSearchHit selected ||
            _transcriptDocument?.Availability != TimedTextAvailability.Ready ||
            _ownedMediaPath is null ||
            _loadedTranscriptMediaPath?.Equals(_ownedMediaPath, StringComparison.OrdinalIgnoreCase) != true)
        {
            TranscriptStatusText.Text = "These subtitles belong to a different video.";
            UpdateTranscriptSelectionUi();
            return;
        }

        bool verified = await ExecuteControlAsync(new ControlRequest(
            ControlKind.Seek,
            selected.StartMilliseconds));
        TranscriptStatusText.Text = verified
            ? $"Jumped to {selected.TimeLabel}."
            : $"The player did not verify the {selected.TimeLabel} seek.";
        UpdateTranscriptSelectionUi();
    }

    private void UpdateTranscriptSelectionUi()
    {
        TimedTextSearchHit? selected = TranscriptResultsList.SelectedItem as TimedTextSearchHit;
        SelectedTranscriptText.Text = selected is null
            ? "No transcript result selected"
            : $"{selected.TimeLabel}  ·  {selected.Text}";
        bool verifiedCurrentMedia = !_operationInProgress &&
            _lastReport?.Status == ProbeStatus.Ready &&
            _ownedMediaPath is not null &&
            _loadedTranscriptMediaPath?.Equals(_ownedMediaPath, StringComparison.OrdinalIgnoreCase) == true &&
            _transcriptDocument?.Availability == TimedTextAvailability.Ready;
        GoToTranscriptButton.IsEnabled = selected is not null && verifiedCurrentMedia;
        TranscriptCutHighlightedBtn.IsEnabled = TranscriptResultsList.SelectedItems.Count > 0 && verifiedCurrentMedia;
    }

    private async Task OpenScenesAsync(bool forceRefresh)
    {
        CloseInfoToolTip();
        SetDrawerOpen(false);
        ScenesOverlay.Visibility = Visibility.Visible;
        ScenesRailButton.Tag = "Active";
        LibraryRailButton.Tag = null;
        HistoryRailButton.Tag = null;
        TranscriptRailButton.Tag = null;
        NowPlayingRailButton.Tag = null;

        string? mediaPath = _ownedMediaPath;
        if (mediaPath is null ||
            !File.Exists(mediaPath) ||
            _lastReport?.Status != ProbeStatus.Ready)
        {
            _scenes.Clear();
            _loadedScenesMediaPath = null;
            ShowShelfMessage("Open a video to see its scenes", string.Empty);
            ScenesSubtitleText.Text = string.Empty;
            ScenesStatusText.Text = string.Empty;
            RefreshScenesButton.IsEnabled = false;
            OverviewScenesButton.IsEnabled = false;
            DetectedShotsButton.IsEnabled = false;
            BookmarksScenesButton.IsEnabled = false;
            UpdateSceneSelectionUi();
            ScenesRailButton.Focus();
            return;
        }

        if (!forceRefresh &&
            _loadedScenesMediaPath?.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) == true &&
            _loadedSceneViewMode == _sceneViewMode &&
            _scenes.Count > 0)
        {
            ShowShelfList();
            ScenesSubtitleText.Text = Path.GetFileName(mediaPath);
            RefreshScenesButton.IsEnabled = true;
            UpdateSceneModeButtons(enabled: true);
            ScenesList.Focus();
            return;
        }

        StudioBookmark[] mediaBookmarks = _sceneViewMode == SceneViewMode.Bookmarks
            ? _bookmarks
                .Where(bookmark =>
                    bookmark.Availability == PlaylistItemAvailability.Ready &&
                    bookmark.MediaPath.Equals(mediaPath, StringComparison.OrdinalIgnoreCase))
                .OrderBy(bookmark => bookmark.PositionMilliseconds)
                .ToArray()
            : Array.Empty<StudioBookmark>();
        if (_sceneViewMode == SceneViewMode.Bookmarks && mediaBookmarks.Length == 0)
        {
            _scenes.Clear();
            _loadedScenesMediaPath = null;
            ShowShelfMessage("No bookmarks yet", "Save the current spot or start a range.");
            ScenesStatusText.Text = string.Empty;
            RefreshScenesButton.IsEnabled = false;
            UpdateSceneModeButtons(enabled: true);
            UpdateSceneSelectionUi();
            AddBookmarkButton.Focus();
            return;
        }

        _sceneGenerationCancellation?.Cancel();
        CancellationTokenSource cancellation = new();
        _sceneGenerationCancellation = cancellation;
        _scenes.Clear();
        _loadedScenesMediaPath = null;
        ShowShelfLoading();
        ScenesSubtitleText.Text = Path.GetFileName(mediaPath);
        ScenesStatusText.Text = "Finding scene changes…";
        RefreshScenesButton.IsEnabled = false;
        UpdateSceneModeButtons(enabled: false);
        UpdateSceneSelectionUi();

        try
        {
            FfmpegRuntimeValidation runtime = await Task.Run(
                () => FfmpegRuntimeValidator.Validate(),
                cancellation.Token);
            if (!runtime.Ready)
            {
                throw new InvalidOperationException(runtime.Summary);
            }

            SceneThumbnailService service = new(runtime: runtime);
            ShotDetectionResult? shotDetection = null;
            SceneThumbnailResult result;
            if (_sceneViewMode == SceneViewMode.Bookmarks)
            {
                result = await service.GenerateAtPositionsAsync(
                    mediaPath,
                    mediaBookmarks.Select(bookmark => bookmark.PositionMilliseconds).ToArray(),
                    "BOOKMARK",
                    forceRefresh,
                    cancellation.Token);
                result = result with
                {
                    Scenes = result.Scenes
                        .Select((scene, index) => scene with
                        {
                            BookmarkId = mediaBookmarks[index].Id,
                            Title = mediaBookmarks[index].Label,
                            EndPositionMilliseconds = mediaBookmarks[index].EndPositionMilliseconds
                        })
                        .ToArray()
                };
            }
            else if (_sceneViewMode == SceneViewMode.Shots)
            {
                shotDetection = await ShotBoundaryDetector.DetectAsync(
                    mediaPath,
                    runtime,
                    cancellationToken: cancellation.Token);
                result = shotDetection.UsedCenteredFallback
                    ? await service.GenerateAsync(
                        mediaPath,
                        count: 12,
                        forceRefresh: forceRefresh,
                        cancellationToken: cancellation.Token)
                    : await service.GenerateAtPositionsAsync(
                        mediaPath,
                        shotDetection.RepresentativePositions,
                        "SHOT",
                        forceRefresh,
                        cancellation.Token);
            }
            else
            {
                result = await service.GenerateAsync(
                    mediaPath,
                    count: 12,
                    forceRefresh: forceRefresh,
                    cancellationToken: cancellation.Token);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (ScenesOverlay.Visibility != Visibility.Visible ||
                !string.Equals(_ownedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (SceneThumbnail scene in result.Scenes)
            {
                _scenes.Add(scene);
            }
            _loadedScenesMediaPath = mediaPath;
            _loadedSceneViewMode = _sceneViewMode;
            if (result.Scenes.Count == 0)
            {
                ShowShelfMessage("No scene changes found", "Try Rebuild.");
                ScenesStatusText.Text = string.Empty;
            }
            else
            {
                ShowShelfList();
                ScenesStatusText.Text = shotDetection is { UsedCenteredFallback: true }
                    ? "No clear cuts found, showing 12 evenly spaced moments"
                    : _sceneViewMode == SceneViewMode.Bookmarks
                        ? CountLabel(result.Scenes.Count, "bookmark")
                        : CountLabel(result.Scenes.Count, "scene");
                ScenesList.SelectedIndex = 0;
                _shelfUserSelected = false;
                UpdateShelfPointing();
            }
            RefreshScenesButton.IsEnabled = true;
            UpdateSceneModeButtons(enabled: true);
            if (result.Scenes.Count > 0)
            {
                ScenesList.Focus();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or TimeoutException)
        {
            _scenes.Clear();
            ShowShelfMessage("Scenes could not be built.", string.Empty, retry: true);
            ScenesStatusText.Text = string.Empty;
            ScenesStatusText.ToolTip = exception.Message;
            RefreshScenesButton.IsEnabled = true;
            UpdateSceneModeButtons(enabled: true);
        }
        finally
        {
            if (ReferenceEquals(_sceneGenerationCancellation, cancellation))
            {
                _sceneGenerationCancellation = null;
            }
            cancellation.Dispose();
            UpdateSceneSelectionUi();
        }
    }

    internal async Task PrepareScenePreviewAsync(
        string mediaPath,
        bool showDetectedShots = false,
        bool showBookmarks = false)
    {
        string fullMediaPath = Path.GetFullPath(mediaPath);
        _sceneViewMode = showBookmarks
            ? SceneViewMode.Bookmarks
            : showDetectedShots
                ? SceneViewMode.Shots
                : SceneViewMode.Overview;
        ScenesOverlay.Visibility = Visibility.Visible;
        ScenesRailButton.Tag = "Active";
        LibraryRailButton.Tag = null;
        HistoryRailButton.Tag = null;
        NowPlayingRailButton.Tag = null;
        ScenesSubtitleText.Text = Path.GetFileName(fullMediaPath);
        ShowShelfLoading();
        ScenesStatusText.Text = "Finding scene changes…";
        RefreshScenesButton.IsEnabled = false;
        UpdateSceneModeButtons(enabled: false);

        FfmpegRuntimeValidation runtime = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!runtime.Ready)
        {
            ShowShelfMessage("Scenes could not be built.", string.Empty, retry: true);
            ScenesStatusText.Text = string.Empty;
            ScenesStatusText.ToolTip = runtime.Summary;
            return;
        }

        SceneThumbnailService service = new(runtime: runtime);
        ShotDetectionResult? detection = showDetectedShots
            ? await ShotBoundaryDetector.DetectAsync(fullMediaPath, runtime)
            : null;
        StudioBookmark[] previewBookmarks = showBookmarks
            ?
            [
                BookmarkStore.UpdateDetails(
                    BookmarkStore.Create(fullMediaPath, 8_000L, "Opening detail"),
                    "Opening detail",
                    "Warm light enters from frame left."),
                BookmarkStore.CreateRange(
                    fullMediaPath,
                    22_000L,
                    31_000L,
                    "Conversation beat",
                    "Keep the pause before the response."),
                BookmarkStore.UpdateDetails(
                    BookmarkStore.Create(fullMediaPath, 41_000L, "Reaction"),
                    "Reaction",
                    "Possible thumbnail moment."),
                BookmarkStore.CreateRange(
                    fullMediaPath,
                    50_000L,
                    54_000L,
                    "Closing range",
                    "Review the final transition.")
            ]
            : Array.Empty<StudioBookmark>();
        if (showBookmarks)
        {
            _bookmarks.Clear();
            foreach (StudioBookmark bookmark in previewBookmarks)
            {
                _bookmarks.Add(bookmark);
            }
        }
        SceneThumbnailResult result = showBookmarks
            ? await service.GenerateAtPositionsAsync(
                fullMediaPath,
                previewBookmarks.Select(bookmark => bookmark.PositionMilliseconds).ToArray(),
                "BOOKMARK")
            : detection is { UsedCenteredFallback: false }
                ? await service.GenerateAtPositionsAsync(
                fullMediaPath,
                detection.RepresentativePositions,
                "SHOT")
                : await service.GenerateAsync(fullMediaPath, count: 12);
        if (showBookmarks)
        {
            result = result with
            {
                Scenes = result.Scenes
                    .Select((scene, index) => scene with
                    {
                        BookmarkId = previewBookmarks[index].Id,
                        Title = previewBookmarks[index].Label,
                        EndPositionMilliseconds = previewBookmarks[index].EndPositionMilliseconds
                    })
                    .ToArray()
            };
        }
        _scenes.Clear();
        foreach (SceneThumbnail scene in result.Scenes)
        {
            _scenes.Add(scene);
        }
        _loadedScenesMediaPath = fullMediaPath;
        ShowShelfList();
        ScenesList.SelectedIndex = 0;
        ScenesStatusText.Text = showBookmarks
            ? $"{CountLabel(result.Scenes.Count, "bookmark")} · preview"
            : $"{CountLabel(result.Scenes.Count, "scene")} · preview";
        RefreshScenesButton.IsEnabled = false;
        UpdateSceneModeButtons(enabled: true);
        UpdateSceneSelectionUi();
        ScenesList.Focus();
    }

    private void CloseScenesButton_Click(object sender, RoutedEventArgs e) => CloseScenes();

    private void CloseScenes()
    {
        if (ScenesOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        _sceneGenerationCancellation?.Cancel();
        ScenesOverlay.Visibility = Visibility.Collapsed;
        ScenesRailButton.Tag = null;
        if (LibraryOverlay.Visibility != Visibility.Visible &&
            HistoryOverlay.Visibility != Visibility.Visible &&
            TranscriptOverlay.Visibility != Visibility.Visible)
        {
            NowPlayingRailButton.Tag = "Active";
            NowPlayingRailButton.Focus();
        }
    }

    private async void RefreshScenesButton_Click(object sender, RoutedEventArgs e) =>
        await OpenScenesAsync(forceRefresh: true);

    private async void OverviewScenesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sceneViewMode == SceneViewMode.Overview)
        {
            return;
        }
        _sceneViewMode = SceneViewMode.Overview;
        await OpenScenesAsync(forceRefresh: false);
    }

    private async void DetectedShotsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sceneViewMode == SceneViewMode.Shots)
        {
            return;
        }
        _sceneViewMode = SceneViewMode.Shots;
        await OpenScenesAsync(forceRefresh: false);
    }

    private async void BookmarksScenesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sceneViewMode == SceneViewMode.Bookmarks)
        {
            return;
        }
        _sceneViewMode = SceneViewMode.Bookmarks;
        await OpenScenesAsync(forceRefresh: false);
    }

    private void UpdateSceneModeButtons(bool enabled)
    {
        OverviewScenesButton.IsEnabled = enabled;
        DetectedShotsButton.IsEnabled = enabled;
        BookmarksScenesButton.IsEnabled = enabled;
        OverviewScenesButton.Style = (Style)FindResource(
            _sceneViewMode == SceneViewMode.Overview ? "ShelfTabActive" : "ShelfTab");
        DetectedShotsButton.Style = (Style)FindResource(
            _sceneViewMode == SceneViewMode.Shots ? "ShelfTabActive" : "ShelfTab");
        BookmarksScenesButton.Style = (Style)FindResource(
            _sceneViewMode == SceneViewMode.Bookmarks ? "ShelfTabActive" : "ShelfTab");
    }

    private async void AddBookmarkButton_Click(object sender, RoutedEventArgs e)
    {
        string? mediaPath = _ownedMediaPath;
        NumericControlReadback? state = _lastReport?.Candidates.SingleOrDefault()?.ControlReadback;
        if (mediaPath is null ||
            state?.PositionMilliseconds is not long position ||
            _lastReport?.Status != ProbeStatus.Ready)
        {
            ScenesStatusText.Text = "Could not save: open a video first";
            UpdateSceneSelectionUi();
            return;
        }
        if (BookmarkStore.IsDuplicate(_bookmarks, mediaPath, position))
        {
            ScenesStatusText.Text = "A bookmark already exists within one second of this position.";
            return;
        }

        try
        {
            StudioBookmark bookmark = BookmarkStore.Create(mediaPath, position);
            _bookmarks.Add(bookmark);
            while (_bookmarks.Count > BookmarkStore.MaximumBookmarks)
            {
                StudioBookmark oldest = _bookmarks.OrderBy(candidate => candidate.CreatedAt).First();
                _bookmarks.Remove(oldest);
            }
            TryPersistBookmarks();
            _loadedScenesMediaPath = null;
            _sceneViewMode = SceneViewMode.Bookmarks;
            await OpenScenesAsync(forceRefresh: false);
            ScenesStatusText.Text = $"Bookmark saved at {bookmark.PositionLabel}; the media file was not changed.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ScenesStatusText.Text = $"Bookmark was not saved: {exception.Message}";
        }
    }

    private async void RangeBookmarkButton_Click(object sender, RoutedEventArgs e)
    {
        string? mediaPath = _ownedMediaPath;
        long? position = _lastReport?.Candidates.SingleOrDefault()?.ControlReadback?.PositionMilliseconds;
        if (mediaPath is null || position is null || _lastReport?.Status != ProbeStatus.Ready)
        {
            ScenesStatusText.Text = "Could not save: open a video first";
            UpdateSceneSelectionUi();
            return;
        }

        if (_pendingRangeStartMilliseconds is not long start ||
            _pendingRangeMediaPath?.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) != true)
        {
            _pendingRangeMediaPath = mediaPath;
            _pendingRangeStartMilliseconds = position.Value;
            ScenesStatusText.Text = $"Range start marked at {FormatTime(position.Value)}. Move to the other boundary, then choose Finish range.";
            UpdateSceneSelectionUi();
            return;
        }

        try
        {
            if (BookmarkStore.IsDuplicateRange(_bookmarks, mediaPath, start, position.Value))
            {
                ScenesStatusText.Text = "A saved range already uses these boundaries.";
                return;
            }
            StudioBookmark bookmark = BookmarkStore.CreateRange(mediaPath, start, position.Value);
            _bookmarks.Add(bookmark);
            while (_bookmarks.Count > BookmarkStore.MaximumBookmarks)
            {
                StudioBookmark oldest = _bookmarks.OrderBy(candidate => candidate.CreatedAt).First();
                _bookmarks.Remove(oldest);
            }
            _pendingRangeMediaPath = null;
            _pendingRangeStartMilliseconds = null;
            TryPersistBookmarks();
            _loadedScenesMediaPath = null;
            _sceneViewMode = SceneViewMode.Bookmarks;
            await OpenScenesAsync(forceRefresh: false);
            ScenesStatusText.Text = $"Range saved at {bookmark.RangeLabel}; add a private name or note from Details.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ScenesStatusText.Text = $"Range was not saved: {exception.Message}";
        }
        finally
        {
            UpdateSceneSelectionUi();
        }
    }

    private void CancelRangeButton_Click(object sender, RoutedEventArgs e)
    {
        _pendingRangeMediaPath = null;
        _pendingRangeStartMilliseconds = null;
        ScenesStatusText.Text = "Pending range cancelled; no saved moments or media were changed.";
        UpdateSceneSelectionUi();
    }

    private void BookmarkActionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is not null)
        {
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.IsOpen = true;
        }
    }

    private async void EditBookmarkMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (ScenesList.SelectedItem is not SceneThumbnail { BookmarkId: Guid bookmarkId })
        {
            return;
        }
        StudioBookmark? existing = _bookmarks.FirstOrDefault(candidate => candidate.Id == bookmarkId);
        if (existing is null)
        {
            return;
        }
        int index = _bookmarks.IndexOf(existing);

        BookmarkEditorWindow editor = new(existing) { Owner = this };
        if (editor.ShowDialog() != true || editor.UpdatedBookmark is not StudioBookmark updated)
        {
            ScenesStatusText.Text = "Saved moment details were not changed.";
            return;
        }

        _bookmarks[index] = updated;
        TryPersistBookmarks();
        _loadedScenesMediaPath = null;
        await OpenScenesAsync(forceRefresh: false);
        ScenesStatusText.Text = $"Saved moment updated: {updated.Label}.";
    }

    private async void CreateEnhancedPreviewMenuItem_Click(object sender, RoutedEventArgs e)
    {
        StudioBookmark? bookmark = GetSelectedBookmark();
        if (bookmark is not { IsRange: true, EndPositionMilliseconds: long end } ||
            bookmark.Availability != PlaylistItemAvailability.Ready)
        {
            ScenesStatusText.Text = "Choose an available saved range before creating an enhanced preview.";
            return;
        }
        double durationSeconds = (end - bookmark.PositionMilliseconds) / 1_000d;
        if (durationSeconds is < 1 or > 60 || _enhancedPreviewCancellation is not null)
        {
            ScenesStatusText.Text = "A brightened preview works on saved ranges of 1 to 60 seconds.";
            return;
        }

        CancellationTokenSource cancellation = new();
        _enhancedPreviewCancellation = cancellation;
        ScenesStatusText.Text = $"Making a brightened preview of {bookmark.RangeLabel}… Choose Details to cancel.";
        UpdateSceneSelectionUi();
        try
        {
            NvencPreviewResult result = await new NvencEnhancedCopyService().CreatePreviewAsync(
                bookmark.MediaPath,
                bookmark.PositionMilliseconds / 1_000d,
                durationSeconds,
                cancellation.Token);
            int index = _bookmarks.IndexOf(bookmark);
            if (index < 0)
            {
                throw new InvalidOperationException("The selected saved range changed before the preview completed.");
            }
            StudioBookmark updated = BookmarkStore.AttachEnhancedPreview(bookmark, result.OutputPath);
            _bookmarks[index] = updated;
            TryPersistBookmarks();
            ScenesStatusText.Text = $"Brightened preview ready for {updated.RangeLabel}. Choose Compare to see it next to the original.";
        }
        catch (OperationCanceledException)
        {
            ScenesStatusText.Text = "Preview cancelled. Your original video was not changed.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or TimeoutException)
        {
            ScenesStatusText.Text = $"The brightened preview could not be made: {exception.Message}";
        }
        finally
        {
            if (ReferenceEquals(_enhancedPreviewCancellation, cancellation))
            {
                _enhancedPreviewCancellation = null;
            }
            cancellation.Dispose();
            UpdateSceneSelectionUi();
        }
    }

    private async void BrightenDarkScenesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        StudioBookmark? bookmark = GetSelectedBookmark();
        if (bookmark is not { IsRange: true, EndPositionMilliseconds: long end } ||
            bookmark.Availability != PlaylistItemAvailability.Ready)
        {
            ScenesStatusText.Text = "Choose an available saved range first.";
            return;
        }
        double durationSeconds = (end - bookmark.PositionMilliseconds) / 1_000d;
        if (durationSeconds is < 1 or > DarkIrCopyService.MaxSeconds || _enhancedPreviewCancellation is not null)
        {
            ScenesStatusText.Text = "Brighter dark scenes works on saved ranges of 1 to 60 seconds.";
            return;
        }

        CancellationTokenSource cancellation = new();
        _enhancedPreviewCancellation = cancellation;
        ScenesStatusText.Text = $"Making a brighter copy of {bookmark.RangeLabel}. This can take several minutes. Choose Details, then Cancel the running job, to stop.";
        UpdateSceneSelectionUi();
        try
        {
            DarkIrResult result = await new DarkIrCopyService().CreateAsync(
                bookmark.MediaPath,
                bookmark.PositionMilliseconds / 1_000d,
                durationSeconds,
                bookmark.RangeLabel,
                cancellation.Token);
            int index = _bookmarks.IndexOf(bookmark);
            if (index >= 0)
            {
                _bookmarks[index] = BookmarkStore.AttachEnhancedPreview(bookmark, result.OutputPath);
                TryPersistBookmarks();
            }
            ScenesStatusText.Text = $"Brighter copy ready: {Path.GetFileName(result.OutputPath)}. Choose Compare to see it next to the original.";
        }
        catch (OperationCanceledException)
        {
            ScenesStatusText.Text = "Cancelled. Your original video was not changed.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or TimeoutException)
        {
            ScenesStatusText.Text = $"The brighter copy could not be made: {exception.Message}";
        }
        finally
        {
            if (ReferenceEquals(_enhancedPreviewCancellation, cancellation))
            {
                _enhancedPreviewCancellation = null;
            }
            cancellation.Dispose();
            UpdateSceneSelectionUi();
        }
    }

    private bool _savingClip;

    private async void SaveClipMenuItem_Click(object sender, RoutedEventArgs e)
    {
        StudioBookmark? bookmark = GetSelectedBookmark();
        if (bookmark is not { IsRange: true, EndPositionMilliseconds: long end } || _savingClip)
        {
            ScenesStatusText.Text = "Pick a saved range first.";
            return;
        }
        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
        if (!ffmpeg.Ready)
        {
            ScenesStatusText.Text = "Saving clips needs the video tools, which are not ready yet.";
            return;
        }
        string folder = Path.GetDirectoryName(bookmark.MediaPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(bookmark.MediaPath);
        string label = bookmark.RangeLabel.Replace(':', '-').Replace('–', '-').Replace(" ", string.Empty);
        string output = Path.Combine(folder, $"{stem} clip {label}.mp4");
        for (int copy = 2; File.Exists(output); copy++)
        {
            output = Path.Combine(folder, $"{stem} clip {label} ({copy}).mp4");
        }
        double start = bookmark.PositionMilliseconds / 1_000d;
        double length = (end - bookmark.PositionMilliseconds) / 1_000d;
        _savingClip = true;
        ScenesStatusText.Text = "Saving your clip…";
        UpdateSceneSelectionUi();
        try
        {
            int exitCode = await GpuJobCoordinator.Shared.EnqueueAsync(
                "Save bookmark clip",
                Path.GetFileName(bookmark.MediaPath),
                async (ctx, ct) =>
                {
                    string[] args =
                    [
                        "-hide_banner", "-loglevel", "error", "-stats", "-n",
                        "-ss", start.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                        "-i", bookmark.MediaPath,
                        "-t", length.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                        "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
                        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart",
                        output
                    ];
                    return await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                        ctx, ffmpeg.FfmpegPath, args, length, "Saving clip…", ct);
                });

            if (exitCode != 0 || !File.Exists(output))
            {
                if (File.Exists(output))
                {
                    File.Delete(output);
                }
                ScenesStatusText.Text = "The clip could not be saved. Your video was not changed.";
                return;
            }
            ScenesStatusText.Text = $"Clip saved next to your video: {Path.GetFileName(output)}";
        }
        catch (OperationCanceledException)
        {
            if (File.Exists(output))
            {
                File.Delete(output);
            }
            ScenesStatusText.Text = "Cancelled. Your video was not changed.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ScenesStatusText.Text = "The clip could not be saved. Your video was not changed.";
        }
        finally
        {
            _savingClip = false;
            UpdateSceneSelectionUi();
        }
    }

    private void CancelEnhancedPreviewMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_enhancedPreviewCancellation is null)
        {
            return;
        }
        ScenesStatusText.Text = "Cancelling…";
        _enhancedPreviewCancellation.Cancel();
    }

    private void CompareEnhancedPreviewMenuItem_Click(object sender, RoutedEventArgs e)
    {
        StudioBookmark? bookmark = GetSelectedBookmark();
        if (bookmark?.LatestEnhancedPreviewPath is not string resultPath || !File.Exists(resultPath))
        {
            ScenesStatusText.Text = "Make a brightened preview first, then compare.";
            UpdateSceneSelectionUi();
            return;
        }
        try
        {
            VideoCompareRuntimeValidation runtime = VideoCompareRuntimeValidator.Validate();
            VideoCompareLaunchPlan plan = VideoCompareService.CreatePlan(
                bookmark.MediaPath,
                resultPath,
                bookmark.PositionMilliseconds / 1_000d);
            _ = VideoCompareService.Launch(runtime, plan);
            ScenesStatusText.Text = $"Comparison opened, starting at {bookmark.PositionLabel}.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException)
        {
            ScenesStatusText.Text = $"The comparison could not open: {exception.Message}";
        }
        UpdateSceneSelectionUi();
    }

    private void RemoveBookmarkMenuItem_Click(object sender, RoutedEventArgs e) =>
        RemoveBookmarkButton_Click(sender, e);

    private StudioBookmark? GetSelectedBookmark() =>
        ScenesList.SelectedItem is SceneThumbnail { BookmarkId: Guid bookmarkId }
            ? _bookmarks.FirstOrDefault(candidate => candidate.Id == bookmarkId)
            : null;

    private async void RemoveBookmarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (ScenesList.SelectedItem is not SceneThumbnail { BookmarkId: Guid bookmarkId })
        {
            return;
        }
        StudioBookmark? bookmark = _bookmarks.FirstOrDefault(candidate => candidate.Id == bookmarkId);
        if (bookmark is null)
        {
            return;
        }

        _bookmarks.Remove(bookmark);
        TryPersistBookmarks();
        _loadedScenesMediaPath = null;
        await OpenScenesAsync(forceRefresh: false);
        ScenesStatusText.Text = "Bookmark removed; the media file was not touched.";
    }

    private void ScenesList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateSceneSelectionUi();

    private async void GoToSceneButton_Click(object sender, RoutedEventArgs e) =>
        await GoToSelectedSceneAsync();

    private async Task GoToSelectedSceneAsync()
    {
        if (ScenesList.SelectedItem is not SceneThumbnail scene || !GoToSceneButton.IsEnabled)
        {
            return;
        }

        int? initialPlayStatus = _lastReport?.Candidates.SingleOrDefault()?.ControlReadback?.PlayStatusCode;
        bool verified = await ExecuteControlAsync(
            new ControlRequest(ControlKind.Seek, scene.PositionMilliseconds));
        bool usedEndedMediaRecovery = false;
        bool pauseRestored = true;
        if (!verified && initialPlayStatus != 2)
        {
            bool playbackStarted = await ExecuteControlAsync(new ControlRequest(ControlKind.Play, 2));
            if (playbackStarted)
            {
                usedEndedMediaRecovery = true;
                verified = await ExecuteControlAsync(
                    new ControlRequest(ControlKind.Seek, scene.PositionMilliseconds));
                pauseRestored = await ExecuteControlAsync(new ControlRequest(ControlKind.Pause, 1));
            }
        }
        ScenesStatusText.Text = verified
            ? usedEndedMediaRecovery && !pauseRestored
                ? $"Jumped to {scene.TimeLabel}, but it kept playing instead of pausing."
                : $"Jumped to {scene.TimeLabel}."
            : $"Could not confirm the jump to {scene.TimeLabel}. Try again.";
        UpdateSceneSelectionUi();
    }

    private void UpdateSceneSelectionUi()
    {
        SceneThumbnail? selected = ScenesList.SelectedItem as SceneThumbnail;
        StudioBookmark? selectedBookmark = selected?.BookmarkId is Guid bookmarkId
            ? _bookmarks.FirstOrDefault(candidate => candidate.Id == bookmarkId)
            : null;
        UpdateShelfPointing();
        SelectedSceneText.ToolTip = selectedBookmark?.NormalizedNote.Length > 0
            ? selectedBookmark.NormalizedNote
            : null;
        GoToSceneLabelText.Text = selected?.Kind switch
        {
            "SHOT" => "Go to shot",
            "BOOKMARK" when selected.EndPositionMilliseconds is not null => "Go to start",
            "BOOKMARK" => "Go to mark",
            _ => "Go to scene"
        };
        bool verifiedCurrentMedia = !_operationInProgress &&
            _lastReport?.Status == ProbeStatus.Ready &&
            _ownedMediaPath is not null;
        GoToSceneButton.IsEnabled = selected is not null &&
            verifiedCurrentMedia;
        AddBookmarkButton.IsEnabled = verifiedCurrentMedia &&
            _lastReport?.Candidates.SingleOrDefault()?.ControlReadback?.PositionMilliseconds is not null;
        RangeBookmarkButton.IsEnabled = AddBookmarkButton.IsEnabled;
        if (_pendingRangeMediaPath is not null &&
            !_pendingRangeMediaPath.Equals(_ownedMediaPath, StringComparison.OrdinalIgnoreCase))
        {
            _pendingRangeMediaPath = null;
            _pendingRangeStartMilliseconds = null;
        }
        bool hasPendingRange = _pendingRangeStartMilliseconds is not null &&
            _pendingRangeMediaPath?.Equals(_ownedMediaPath, StringComparison.OrdinalIgnoreCase) == true;
        RangeBookmarkLabelText.Text = hasPendingRange ? "Mark end" : "Mark start";
        System.Windows.Automation.AutomationProperties.SetName(
            RangeBookmarkButton,
            hasPendingRange ? "Finish the pending saved range" : "Start a saved range");
        CancelRangeButton.Visibility = hasPendingRange ? Visibility.Visible : Visibility.Collapsed;
        CancelRangeButton.IsEnabled = hasPendingRange && !_operationInProgress;
        BookmarkActionsButton.IsEnabled = selected?.BookmarkId is not null && !_operationInProgress;
        bool previewRunning = _enhancedPreviewCancellation is not null;
        double selectedRangeSeconds = selectedBookmark?.EndPositionMilliseconds is long end
            ? (end - selectedBookmark.PositionMilliseconds) / 1_000d
            : 0;
        bool canCreateEnhancedPreview = selectedBookmark is { IsRange: true, Availability: PlaylistItemAvailability.Ready } &&
            selectedRangeSeconds is >= 1 and <= 60 &&
            !previewRunning;
        CreateEnhancedPreviewMenuItem.IsEnabled = canCreateEnhancedPreview;
        BrightenDarkScenesMenuItem.IsEnabled = canCreateEnhancedPreview && DarkIrCopyService.FindRuntime().Ready;
        BrightenDarkScenesMenuItem.Header = selectedBookmark is not { IsRange: true }
            ? "Brighter dark scenes (DarkIR) · select a range"
            : selectedRangeSeconds > 60
                ? "Brighter dark scenes · range exceeds 60 seconds"
                : $"Brighter dark scenes (DarkIR) · {selectedBookmark.RangeLabel}";
        SaveClipMenuItem.IsEnabled = selectedBookmark is { IsRange: true, Availability: PlaylistItemAvailability.Ready } &&
            !_savingClip;
        SaveClipMenuItem.Header = selectedBookmark is { IsRange: true }
            ? $"Save as a clip · {selectedBookmark.RangeLabel}"
            : "Save as a clip · select a range";
        CreateEnhancedPreviewMenuItem.Header = selectedBookmark is not { IsRange: true }
            ? "Create enhanced preview · select a range"
            : selectedRangeSeconds > 60
                ? "Enhanced preview · range exceeds 60 seconds"
                : $"Create enhanced preview · {selectedBookmark.RangeLabel}";
        CancelEnhancedPreviewMenuItem.Visibility = previewRunning ? Visibility.Visible : Visibility.Collapsed;
        CancelEnhancedPreviewMenuItem.IsEnabled = previewRunning;
        CompareEnhancedPreviewMenuItem.IsEnabled = !previewRunning &&
            selectedBookmark?.LatestEnhancedPreviewPath is string previewPath &&
            File.Exists(previewPath);
    }

    private void PlaylistFolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingPlaylistFolders)
        {
            RefreshVisiblePlaylists();
        }
    }

    private void RefreshLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        string? selectedFolder = (PlaylistFolderList.SelectedItem as PlaylistFolderChoice)?.Name;
        Guid? selectedPlaylistId = (PlaylistList.SelectedItem as StudioPlaylist)?.Id;
        IReadOnlyList<StudioPlaylist> stored = _playlistStore.TryLoad();
        _playlists.Clear();
        foreach (StudioPlaylist playlist in stored)
        {
            _playlists.Add(playlist);
        }
        RefreshPlaylistFolders(selectedFolder, selectedPlaylistId);
        LibraryStatusText.Text = "Saved playlists refreshed; curated item order was preserved";
        UpdatePlaylistUi(preserveStatus: true);
    }

    private void RefreshPlaylistFolders(
        string? preferredFolder = null,
        Guid? preferredPlaylistId = null)
    {
        string? selectedFolder = preferredFolder ??
            (PlaylistFolderList.SelectedItem as PlaylistFolderChoice)?.Name;
        _syncingPlaylistFolders = true;
        try
        {
            _playlistFolders.Clear();
            _playlistFolders.Add(new PlaylistFolderChoice(null, "All playlists", _playlists.Count));
            foreach (IGrouping<string, StudioPlaylist> group in _playlists
                .GroupBy(playlist => playlist.Folder, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => string.Equals(
                    group.Key,
                    PlaylistStore.DefaultFolderName,
                    StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
            {
                _playlistFolders.Add(new PlaylistFolderChoice(group.Key, group.Key, group.Count()));
            }

            PlaylistFolderList.SelectedItem = _playlistFolders.FirstOrDefault(folder =>
                string.Equals(folder.Name, selectedFolder, StringComparison.OrdinalIgnoreCase)) ??
                _playlistFolders.First();
        }
        finally
        {
            _syncingPlaylistFolders = false;
        }

        RefreshVisiblePlaylists(preferredPlaylistId);
    }

    private void RefreshVisiblePlaylists(Guid? preferredPlaylistId = null)
    {
        Guid? selectedId = preferredPlaylistId ?? (PlaylistList.SelectedItem as StudioPlaylist)?.Id;
        string? folder = (PlaylistFolderList.SelectedItem as PlaylistFolderChoice)?.Name;
        _visiblePlaylists.Clear();
        foreach (StudioPlaylist playlist in _playlists
            .Where(playlist => folder is null || string.Equals(
                playlist.Folder,
                folder,
                StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(playlist => playlist.UpdatedAt))
        {
            _visiblePlaylists.Add(playlist);
        }

        StudioPlaylist? selection = selectedId is Guid id
            ? _visiblePlaylists.FirstOrDefault(playlist => playlist.Id == id)
            : null;
        PlaylistList.SelectedItem = selection ?? _visiblePlaylists.FirstOrDefault();
        UpdatePlaylistUi();
    }

    private void PlaylistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _playlistItems.Clear();
        if (PlaylistList.SelectedItem is StudioPlaylist selected)
        {
            MovePlaylistFolderTextBox.Text = selected.Folder;
            foreach (StudioPlaylistItem item in selected.Items)
            {
                _playlistItems.Add(item);
            }
        }
        else
        {
            MovePlaylistFolderTextBox.Clear();
        }

        UpdatePlaylistUi();
    }

    private void PlaylistItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdatePlaylistUi();

    private void PlaylistNameTextBox_TextChanged(object sender, TextChangedEventArgs e) =>
        UpdatePlaylistUi();

    private void NewPlaylistFolderTextBox_TextChanged(object sender, TextChangedEventArgs e) =>
        UpdatePlaylistUi();

    private void MovePlaylistFolderTextBox_TextChanged(object sender, TextChangedEventArgs e) =>
        UpdatePlaylistUi();

    private void PlaylistNameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SavePlaylistButton.IsEnabled)
        {
            e.Handled = true;
            SavePlaylistFromQueue();
        }
    }

    private void SavePlaylistButton_Click(object sender, RoutedEventArgs e) => SavePlaylistFromQueue();

    private void SavePlaylistFromQueue()
    {
        string name = PlaylistNameTextBox.Text.Trim();
        string folder;
        try
        {
            folder = PlaylistStore.NormalizeFolder(NewPlaylistFolderTextBox.Text);
        }
        catch (ArgumentException exception)
        {
            LibraryStatusText.Text = exception.Message;
            return;
        }

        if (_queue.Count == 0 || string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (PlaylistStore.HasNameConflict(_playlists, name, folder))
        {
            LibraryStatusText.Text = $"That playlist name already exists in {folder}";
            PlaylistNameTextBox.SelectAll();
            PlaylistNameTextBox.Focus();
            return;
        }

        try
        {
            StudioPlaylist playlist = PlaylistStore.Create(name, _queue, folder);
            _playlists.Insert(0, playlist);
            PlaylistNameTextBox.Clear();
            TryPersistPlaylists();
            RefreshPlaylistFolders(folder, playlist.Id);
            LibraryStatusText.Text = $"Saved {playlist.ItemCountLabel} in {folder}";
        }
        catch (ArgumentException exception)
        {
            LibraryStatusText.Text = exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LibraryStatusText.Text = "The playlist could not be saved; no media files were changed";
        }

        UpdatePlaylistUi(preserveStatus: true);
    }

    private void DeletePlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistList.SelectedItem is not StudioPlaylist selected)
        {
            return;
        }

        int index = PlaylistList.SelectedIndex;
        string deletedFolder = selected.Folder;
        _playlists.Remove(selected);
        TryPersistPlaylists();
        RefreshPlaylistFolders(deletedFolder);
        if (_visiblePlaylists.Count > 0)
        {
            PlaylistList.SelectedIndex = Math.Min(index, _visiblePlaylists.Count - 1);
        }

        LibraryStatusText.Text = "Deleted the saved list; media files were not touched";
        UpdatePlaylistUi(preserveStatus: true);
    }

    private void MovePlaylistFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistList.SelectedItem is not StudioPlaylist selected)
        {
            return;
        }

        try
        {
            string destination = PlaylistStore.NormalizeFolder(MovePlaylistFolderTextBox.Text);
            if (string.Equals(selected.Folder, destination, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (PlaylistStore.HasNameConflict(_playlists, selected.Name, destination, selected.Id))
            {
                LibraryStatusText.Text = $"{destination} already contains a playlist named {selected.Name}";
                UpdatePlaylistUi(preserveStatus: true);
                return;
            }

            StudioPlaylist moved = PlaylistStore.MoveToFolder(selected, destination);
            int index = _playlists.IndexOf(selected);
            _playlists[index] = moved;
            TryPersistPlaylists();
            RefreshPlaylistFolders(destination, moved.Id);
            LibraryStatusText.Text = $"Moved {moved.Name} to {destination}";
            UpdatePlaylistUi(preserveStatus: true);
        }
        catch (ArgumentException exception)
        {
            LibraryStatusText.Text = exception.Message;
            UpdatePlaylistUi(preserveStatus: true);
        }
    }

    private void LoadPlaylistButton_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistList.SelectedItem is not StudioPlaylist selected)
        {
            return;
        }

        StudioPlaylistItem[] ready = selected.Items
            .Where(item => item.Availability == PlaylistItemAvailability.Ready)
            .ToArray();
        int before = _queue.Count;
        AddPathsToQueue(ready.Select(item => item.MediaPath), announce: false);
        int added = _queue.Count - before;
        int unavailable = selected.Items.Count - ready.Length;
        LibraryStatusText.Text = added > 0
            ? unavailable > 0
                ? $"Added {added}; skipped {unavailable} unavailable or changed"
                : $"Added {added} to Up Next without starting playback"
            : unavailable > 0
                ? "Nothing loaded; every item is missing or changed"
                : "Every available item is already in Up Next";
        ActionStatusText.Text = "Playlist loaded into Up Next; playback was not changed";
        UpdatePlaylistUi(preserveStatus: true);
    }

    private void PlaylistItemActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is not null)
        {
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.IsOpen = true;
        }
    }

    private async void PlaylistItemPlayNow_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistItemsList.SelectedItem is StudioPlaylistItem { Availability: PlaylistItemAvailability.Ready } item)
        {
            bool opened = await LaunchMediaAsync(item.MediaPath, FindSidecarSubtitle(item.MediaPath), resumeState: null);
            LibraryStatusText.Text = opened
                ? $"Playing {item.DisplayName}; Up Next was not changed"
                : $"Could not verify playback for {item.DisplayName}";
        }
    }

    private void PlaylistItemPlayNext_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistItemsList.SelectedItem is not StudioPlaylistItem { Availability: PlaylistItemAvailability.Ready } item)
        {
            return;
        }

        StudioQueueEntry? existing = _queue.FirstOrDefault(entry =>
            entry.MediaPath.Equals(item.MediaPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            _queue.Remove(existing);
            existing.IsPlayed = false;
            _queue.Insert(0, existing);
        }
        else
        {
            _queue.Insert(0, QueueStateStore.CreateEntry(item.MediaPath, FindSidecarSubtitle(item.MediaPath)));
        }
        TryPersistQueue();
        UpdateQueueUi();
        LibraryStatusText.Text = $"{item.DisplayName} is next; current playback was not changed";
    }

    private void PlaylistItemAddToEnd_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistItemsList.SelectedItem is StudioPlaylistItem { Availability: PlaylistItemAvailability.Ready } item)
        {
            int before = _queue.Count;
            AddPathsToQueue([item.MediaPath], announce: false);
            LibraryStatusText.Text = _queue.Count > before
                ? $"Added {item.DisplayName} to the end; current playback was not changed"
                : $"{item.DisplayName} is already in Up Next";
        }
    }

    private void FindSimilarVideosButton_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistItemsList.SelectedItem is not StudioPlaylistItem
            {
                Availability: PlaylistItemAvailability.Ready
            } item || !File.Exists(item.MediaPath))
        {
            LibraryStatusText.Text = "Choose an available playlist file before looking for similar videos";
            UpdatePlaylistUi(preserveStatus: true);
            return;
        }

        string? directory = Path.GetDirectoryName(item.MediaPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            LibraryStatusText.Text = "The selected file's folder is no longer available";
            UpdatePlaylistUi(preserveStatus: true);
            return;
        }

        _similaritySourcePath = Path.GetFullPath(item.MediaPath);
        _similarityScanRoot = Path.GetFullPath(directory);
        _similarityGroups.Clear();
        _similarityItems.Clear();
        SimilaritySourceText.Text = item.DisplayName;
        SimilarityScopeText.Text = _similarityScanRoot;
        SimilarityIncludeSubfoldersCheckBox.IsChecked = false;
        SimilarityStatusText.Text = "Ready to scan this folder. No file will be deleted or moved.";
        SimilarityReviewPanel.Visibility = Visibility.Visible;
        UpdateSimilarityReviewUi();
        SimilarityScanButton.Focus();
    }

    private async void SimilarityScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_similarityScanCancellation is not null ||
            string.IsNullOrWhiteSpace(_similarityScanRoot) ||
            !Directory.Exists(_similarityScanRoot))
        {
            SimilarityStatusText.Text = "The selected scan folder is no longer available.";
            UpdateSimilarityReviewUi();
            return;
        }

        string scanRoot = _similarityScanRoot;
        bool includeSubfolders = SimilarityIncludeSubfoldersCheckBox.IsChecked == true;
        _similarityGroups.Clear();
        _similarityItems.Clear();
        SimilarityStatusText.Text = includeSubfolders
            ? "Checking this folder and its subfolders with one bounded worker…"
            : "Checking only this folder with one bounded worker…";
        CancellationTokenSource cancellation = new();
        _similarityScanCancellation = cancellation;
        UpdateSimilarityReviewUi();

        try
        {
            VideoSimilarityRuntimeValidation runtime = await Task.Run(
                () => VideoSimilarityRuntimeValidator.Validate(),
                cancellation.Token);
            if (!runtime.Ready)
            {
                SimilarityStatusText.Text = runtime.Summary;
                return;
            }

            FfmpegRuntimeValidation ffmpeg = await Task.Run(
                () => FfmpegRuntimeValidator.Validate(),
                cancellation.Token);
            if (!ffmpeg.Ready)
            {
                SimilarityStatusText.Text = ffmpeg.Summary;
                return;
            }

            VideoSimilarityService service = new(runtime: runtime, ffmpeg: ffmpeg);
            VideoSimilarityScanResult result = await service.ScanAsync(
                new VideoSimilarityScanRequest(
                    [scanRoot],
                    IncludeSubdirectories: includeSubfolders,
                    SimilarityPercent: 96),
                cancellation.Token);

            int number = 1;
            foreach (VideoSimilarityGroup group in result.Groups)
            {
                _similarityGroups.Add(new VideoSimilarityGroupDisplay(number++, group));
            }
            SimilarityGroupsList.SelectedItem = _similarityGroups.FirstOrDefault();
            SimilarityStatusText.Text = result.Summary;
        }
        catch (OperationCanceledException)
        {
            SimilarityStatusText.Text = "Similarity scan cancelled; its partial job was removed.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            SimilarityStatusText.Text = $"Similarity review stopped safely: {exception.Message}";
        }
        finally
        {
            if (ReferenceEquals(_similarityScanCancellation, cancellation))
            {
                _similarityScanCancellation.Dispose();
                _similarityScanCancellation = null;
            }
            UpdateSimilarityReviewUi();
        }
    }

    private void CancelSimilarityScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_similarityScanCancellation is null)
        {
            return;
        }

        SimilarityStatusText.Text = "Cancelling similarity scan and cleaning its partial job…";
        _similarityScanCancellation.Cancel();
        UpdateSimilarityReviewUi();
    }

    private void CloseSimilarityReviewButton_Click(object sender, RoutedEventArgs e) => CloseSimilarityReview();

    private void CloseSimilarityReview()
    {
        _similarityScanCancellation?.Cancel();
        SimilarityReviewPanel.Visibility = Visibility.Collapsed;
        FindSimilarVideosButton.Focus();
    }

    private void SimilarityGroupsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _similarityItems.Clear();
        if (SimilarityGroupsList.SelectedItem is VideoSimilarityGroupDisplay selected)
        {
            foreach (VideoSimilarityItem item in selected.Group.Items)
            {
                _similarityItems.Add(item);
            }
        }
        SimilarityItemsList.SelectedItem = _similarityItems.FirstOrDefault();
        UpdateSimilarityReviewUi();
    }

    private void SimilarityItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateSimilarityReviewUi();

    private async void PlaySimilarityItemButton_Click(object sender, RoutedEventArgs e)
    {
        if (SimilarityItemsList.SelectedItem is not VideoSimilarityItem item || !File.Exists(item.Path))
        {
            SimilarityStatusText.Text = "That review file is no longer available.";
            UpdateSimilarityReviewUi();
            return;
        }

        bool opened = await LaunchMediaAsync(item.Path, FindSidecarSubtitle(item.Path), resumeState: null);
        SimilarityStatusText.Text = opened
            ? $"Playing {item.DisplayName}; review results and source files were not changed."
            : $"Could not verify playback for {item.DisplayName}.";
        UpdateSimilarityReviewUi();
    }

    private void UpdateSimilarityReviewUi()
    {
        bool scanning = _similarityScanCancellation is not null;
        SimilarityScanButton.IsEnabled = !scanning &&
            !string.IsNullOrWhiteSpace(_similarityScanRoot) &&
            Directory.Exists(_similarityScanRoot);
        CancelSimilarityScanButton.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        CancelSimilarityScanButton.IsEnabled = scanning &&
            _similarityScanCancellation?.IsCancellationRequested == false;
        SimilarityProgressBar.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        SimilarityIncludeSubfoldersCheckBox.IsEnabled = !scanning;
        SimilarityGroupsEmptyText.Visibility = !scanning && _similarityGroups.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        SimilarityGroupsList.Visibility = _similarityGroups.Count == 0
            ? Visibility.Collapsed
            : Visibility.Visible;
        SimilarityItemsEmptyText.Visibility = _similarityItems.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        SimilarityItemsList.Visibility = _similarityItems.Count == 0
            ? Visibility.Collapsed
            : Visibility.Visible;
        PlaySimilarityItemButton.IsEnabled = !scanning &&
            SimilarityItemsList.SelectedItem is VideoSimilarityItem selected &&
            File.Exists(selected.Path);
    }

    internal void PrepareSimilarityPreview()
    {
        if (PlaylistItemsList.SelectedItem is not StudioPlaylistItem)
        {
            PlaylistItemsList.SelectedItem = _playlistItems.FirstOrDefault();
        }
        if (PlaylistItemsList.SelectedItem is not StudioPlaylistItem selected)
        {
            return;
        }

        FindSimilarVideosButton_Click(FindSimilarVideosButton, new RoutedEventArgs());
        VideoSimilarityItem[] items = _playlistItems
            .Where(item => item.Availability == PlaylistItemAvailability.Ready)
            .Take(3)
            .Select((item, index) => new VideoSimilarityItem(
                Guid.Empty,
                item.MediaPath,
                new FileInfo(item.MediaPath).Length,
                index == 0 ? 100 : 99.8,
                "00:00:12",
                index == 0 ? "1920x1080" : "1280x720",
                "h264",
                "aac",
                "None",
                "00:00:00"))
            .ToArray();
        if (items.Length == 0)
        {
            return;
        }

        Guid groupId = Guid.NewGuid();
        items = items.Select(item => item with { GroupId = groupId }).ToArray();
        _similarityGroups.Add(new VideoSimilarityGroupDisplay(1, new(groupId, items)));
        SimilarityGroupsList.SelectedIndex = 0;
        SimilaritySourceText.Text = selected.DisplayName;
        SimilarityStatusText.Text = $"Found 1 review group containing {items.Length} files. Nothing was deleted or moved.";
        UpdateSimilarityReviewUi();
    }

    private void MovePlaylistItemUpButton_Click(object sender, RoutedEventArgs e) => MoveSelectedPlaylistItem(-1);

    private void MovePlaylistItemDownButton_Click(object sender, RoutedEventArgs e) => MoveSelectedPlaylistItem(1);

    private void MoveSelectedPlaylistItem(int offset)
    {
        if (PlaylistList.SelectedItem is not StudioPlaylist playlist ||
            PlaylistItemsList.SelectedItem is not StudioPlaylistItem item)
        {
            return;
        }

        int index = playlist.Items.ToList().IndexOf(item);
        int destination = index + offset;
        if (index < 0 || destination < 0 || destination >= playlist.Items.Count)
        {
            return;
        }

        List<StudioPlaylistItem> items = [.. playlist.Items];
        items.RemoveAt(index);
        items.Insert(destination, item);
        ReplacePlaylist(playlist, items, item.Id);
        LibraryStatusText.Text = "Playlist order saved";
        UpdatePlaylistUi(preserveStatus: true);
    }

    private void RemovePlaylistItemButton_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistList.SelectedItem is not StudioPlaylist playlist ||
            PlaylistItemsList.SelectedItem is not StudioPlaylistItem item)
        {
            return;
        }

        List<StudioPlaylistItem> items = playlist.Items.Where(candidate => candidate.Id != item.Id).ToList();
        ReplacePlaylist(playlist, items, null);
        LibraryStatusText.Text = "Removed from this list; the media file was not touched";
        UpdatePlaylistUi(preserveStatus: true);
    }

    private void RelinkPlaylistItemButton_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistList.SelectedItem is not StudioPlaylist playlist ||
            PlaylistItemsList.SelectedItem is not StudioPlaylistItem item)
        {
            return;
        }

        string? replacementPath = PickReplacementPath(item.MediaPath);
        if (replacementPath is null)
        {
            return;
        }

        if (playlist.Items.Any(candidate =>
            candidate.Id != item.Id &&
            string.Equals(candidate.MediaPath, replacementPath, StringComparison.OrdinalIgnoreCase)))
        {
            LibraryStatusText.Text = "That file is already in this playlist";
            UpdatePlaylistUi(preserveStatus: true);
            return;
        }

        try
        {
            StudioPlaylistItem relinked = PlaylistStore.Relink(
                item,
                replacementPath,
                FindSidecarSubtitle(replacementPath));
            List<StudioPlaylistItem> items = playlist.Items
                .Select(candidate => candidate.Id == item.Id ? relinked : candidate)
                .ToList();
            ReplacePlaylist(playlist, items, relinked.Id);
            LibraryStatusText.Text = "Moved file reconnected; playlist order was preserved";
            ActionStatusText.Text = "File location fixed";
        }
        catch (InvalidDataException exception)
        {
            LibraryStatusText.Text = exception.Message;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            LibraryStatusText.Text = "That file could not be checked; nothing changed";
        }

        UpdatePlaylistUi(preserveStatus: true);
    }

    private void ReplacePlaylist(
        StudioPlaylist original,
        IReadOnlyList<StudioPlaylistItem> items,
        Guid? selectedItemId)
    {
        int playlistIndex = _playlists.IndexOf(original);
        if (playlistIndex < 0)
        {
            return;
        }

        StudioPlaylist updated = original with
        {
            Items = items,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _playlists[playlistIndex] = updated;
        TryPersistPlaylists();
        string? selectedFolder = (PlaylistFolderList.SelectedItem as PlaylistFolderChoice)?.Name;
        RefreshPlaylistFolders(selectedFolder, updated.Id);
        if (selectedItemId is Guid id)
        {
            PlaylistItemsList.SelectedItem = _playlistItems.FirstOrDefault(item => item.Id == id);
            PlaylistItemsList.ScrollIntoView(PlaylistItemsList.SelectedItem);
        }
    }

    private void UpdatePlaylistUi(bool preserveStatus = false)
    {
        StudioPlaylist? selected = PlaylistList.SelectedItem as StudioPlaylist;
        StudioPlaylistItem? selectedItem = PlaylistItemsList.SelectedItem as StudioPlaylistItem;
        PlaylistEmptyText.Visibility = _visiblePlaylists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PlaylistList.Visibility = _visiblePlaylists.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        PlaylistItemsEmptyText.Visibility = selected is null || selected.Items.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        PlaylistItemsList.Visibility = selected is null || selected.Items.Count == 0
            ? Visibility.Collapsed
            : Visibility.Visible;
        SelectedPlaylistNameText.Text = selected?.Name ?? "Choose a playlist";

        int ready = selected?.Items.Count(item => item.Availability == PlaylistItemAvailability.Ready) ?? 0;
        int missing = selected?.Items.Count(item => item.Availability == PlaylistItemAvailability.Missing) ?? 0;
        int changed = selected?.Items.Count(item => item.Availability == PlaylistItemAvailability.Changed) ?? 0;
        SelectedPlaylistSummaryText.Text = selected is null
            ? "Available files will be added to Up Next."
            : missing == 0 && changed == 0
                ? $"{selected.Folder}  |  {ready} ready  |  all available"
                : $"{selected.Folder}  |  {ready} ready  |  {missing} missing  |  {changed} changed";

        bool editable = selected is not null && !_operationInProgress;
        LoadPlaylistButton.IsEnabled = editable && ready > 0;
        DeletePlaylistButton.IsEnabled = editable;
        bool canMoveFolder = false;
        if (editable && !string.IsNullOrWhiteSpace(MovePlaylistFolderTextBox.Text))
        {
            try
            {
                string destination = PlaylistStore.NormalizeFolder(MovePlaylistFolderTextBox.Text);
                canMoveFolder = !string.Equals(
                    selected!.Folder,
                    destination,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException)
            {
                canMoveFolder = false;
            }
        }

        MovePlaylistFolderButton.IsEnabled = canMoveFolder;
        RemovePlaylistItemButton.IsEnabled = editable && selectedItem is not null;
        PlaylistItemActionButton.IsEnabled = editable &&
            selectedItem?.Availability == PlaylistItemAvailability.Ready;
        FindSimilarVideosButton.IsEnabled = editable &&
            selectedItem?.Availability == PlaylistItemAvailability.Ready;
        RelinkPlaylistItemButton.IsEnabled = editable &&
            selectedItem is not null &&
            selectedItem.Availability != PlaylistItemAvailability.Ready;
        int itemIndex = selectedItem is null ? -1 : _playlistItems.IndexOf(selectedItem);
        MovePlaylistItemUpButton.IsEnabled = editable && itemIndex > 0;
        MovePlaylistItemDownButton.IsEnabled = editable && itemIndex >= 0 && itemIndex < _playlistItems.Count - 1;
        QueueSaveToggleButton.IsEnabled = !_operationInProgress && _queue.Count > 0;
        SavePlaylistButton.IsEnabled = !_operationInProgress &&
            _queue.Count > 0 &&
            !string.IsNullOrWhiteSpace(PlaylistNameTextBox.Text) &&
            !string.IsNullOrWhiteSpace(NewPlaylistFolderTextBox.Text);

        if (!preserveStatus)
        {
            LibraryStatusText.Text = _queue.Count == 0
                ? "Up Next is empty"
                : _queue.Count == 1
                    ? "1 item is ready to save"
                    : $"{_queue.Count} items are ready to save";
        }
    }

    private void TryPersistPlaylists()
    {
        if (!_persistStartupQueue)
        {
            return;
        }

        try
        {
            _playlistStore.Save(_playlists);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LibraryStatusText.Text = "Playlists are usable, but changes could not be saved for restart";
        }
    }

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateRecentUi();

    private async void HistoryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (HistoryList.SelectedItem is StudioRecentItem selected)
        {
            await OpenRecentAsync(selected, resume: true);
        }
    }

    private async void ResumeRecentButton_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is StudioRecentItem selected)
        {
            await OpenRecentAsync(selected, resume: true);
        }
    }

    private async void StartRecentButton_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is StudioRecentItem selected)
        {
            await OpenRecentAsync(selected, resume: false);
        }
    }

    private void RemoveRecentButton_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is not StudioRecentItem selected)
        {
            return;
        }

        int index = HistoryList.SelectedIndex;
        _recent.Remove(selected);
        TryPersistRecent();
        if (_recent.Count > 0)
        {
            HistoryList.SelectedIndex = Math.Min(index, _recent.Count - 1);
        }

        RecentStatusText.Text = "Removed from Recent; the media file was not touched";
        ActionStatusText.Text = "Recent history updated locally";
        UpdateRecentUi(preserveStatus: true);
    }

    private void RelinkRecentButton_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is not StudioRecentItem selected)
        {
            return;
        }

        string? replacementPath = PickReplacementPath(selected.MediaPath);
        if (replacementPath is null)
        {
            return;
        }

        if (_recent.Any(item =>
            item.Id != selected.Id &&
            string.Equals(item.MediaPath, replacementPath, StringComparison.OrdinalIgnoreCase)))
        {
            RecentStatusText.Text = "That file already has a Recent entry";
            UpdateRecentUi(preserveStatus: true);
            return;
        }

        try
        {
            StudioRecentItem relinked = RecentStore.Relink(
                selected,
                replacementPath,
                FindSidecarSubtitle(replacementPath));
            int index = _recent.IndexOf(selected);
            _recent[index] = relinked;
            HistoryList.SelectedItem = relinked;
            TryPersistRecent();
            RecentStatusText.Text = "Moved file reconnected; resume position was preserved";
            ActionStatusText.Text = "File location fixed";
        }
        catch (InvalidDataException exception)
        {
            RecentStatusText.Text = exception.Message;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            RecentStatusText.Text = "That file could not be checked; nothing changed";
        }

        UpdateRecentUi(preserveStatus: true);
    }

    private async Task OpenRecentAsync(StudioRecentItem item, bool resume)
    {
        if (_operationInProgress || item.Availability != PlaylistItemAvailability.Ready)
        {
            RecentStatusText.Text = item.Availability == PlaylistItemAvailability.Missing
                ? "This file is missing. Lowbeam kept the entry instead of guessing."
                : "This file changed since it was opened. Reconfirming changed media is not implemented yet.";
            UpdateRecentUi(preserveStatus: true);
            return;
        }

        RestoreIntent? intent = resume && item.LastPositionMilliseconds >= 3_000
            ? new RestoreIntent(item.LastPositionMilliseconds, item.WasPlaying)
            : null;
        bool opened = await LaunchMediaWithIntentAsync(item.MediaPath, item.SubtitlePath, intent);
        if (opened)
        {
            CloseHistory();
        }
    }

    private void UpdateRecentUi(bool preserveStatus = false)
    {
        StudioRecentItem? selected = HistoryList.SelectedItem as StudioRecentItem;
        HistoryEmptyText.Visibility = _recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryList.Visibility = _recent.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SelectedRecentNameText.Text = selected?.DisplayName ?? "Choose a recent file";

        bool available = selected?.Availability == PlaylistItemAvailability.Ready;
        bool actionable = available && !_operationInProgress && _runtimeValidation.Ready;
        RemoveRecentButton.IsEnabled = selected is not null && !_operationInProgress;
        RelinkRecentButton.IsEnabled = selected is not null &&
            !_operationInProgress &&
            selected.Availability != PlaylistItemAvailability.Ready;
        StartRecentButton.IsEnabled = actionable;
        ResumeRecentButton.IsEnabled = actionable;

        if (!preserveStatus)
        {
            RecentStatusText.Text = selected is null
                ? "Resume and start-over actions appear for available media."
                : selected.Availability switch
                {
                    PlaylistItemAvailability.Ready => $"{selected.FolderName}  ·  {selected.ProgressLabel}",
                    PlaylistItemAvailability.Missing => "File missing; the history entry is preserved for recovery.",
                    PlaylistItemAvailability.Changed => "File changed; Lowbeam will not assume it is the same media.",
                    _ => "Media identity is unavailable."
                };
        }
    }

    private void RecordRecentOpen(
        string mediaPath,
        string? subtitlePath,
        long positionMilliseconds,
        long? totalTimeMilliseconds,
        bool wasPlaying)
    {
        if (!_persistStartupQueue)
        {
            return;
        }

        try
        {
            StudioRecentItem? existing = _recent.FirstOrDefault(item =>
                string.Equals(item.MediaPath, mediaPath, StringComparison.OrdinalIgnoreCase));
            StudioRecentItem updated = RecentStore.RecordOpen(
                existing,
                mediaPath,
                subtitlePath,
                positionMilliseconds,
                totalTimeMilliseconds,
                wasPlaying);
            if (existing is not null)
            {
                _recent.Remove(existing);
            }

            _recent.Insert(0, updated);
            while (_recent.Count > 50)
            {
                _recent.RemoveAt(_recent.Count - 1);
            }

            TryPersistRecent();
            UpdateRecentUi();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ActionStatusText.Text = "Playback opened, but Recent could not be updated";
        }
    }

    private void UpdateRecentProgress(
        string mediaPath,
        long positionMilliseconds,
        long? totalTimeMilliseconds,
        bool wasPlaying)
    {
        StudioRecentItem? existing = _recent.FirstOrDefault(item =>
            string.Equals(item.MediaPath, mediaPath, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return;
        }

        int index = _recent.IndexOf(existing);
        _recent[index] = RecentStore.UpdateProgress(
            existing,
            positionMilliseconds,
            totalTimeMilliseconds,
            wasPlaying);
        UpdateRecentUi();
    }

    private void TryPersistRecent()
    {
        if (!_persistStartupQueue)
        {
            return;
        }

        try
        {
            _recentStore.Save(_recent);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RecentStatusText.Text = "Recent is usable, but changes could not be saved for restart";
        }
    }

    private void TryPersistBookmarks()
    {
        if (!_persistStartupQueue)
        {
            return;
        }

        try
        {
            _bookmarkStore.Save(_bookmarks);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ScenesStatusText.Text = "Bookmarks are usable now, but changes could not be saved for restart.";
        }
    }

    private string? PickReplacementPath(string currentPath)
    {
        OpenFileDialog dialog = new()
        {
            Title = "Locate moved media in Lowbeam",
            CheckFileExists = true,
            Multiselect = false,
            Filter = MediaFileFilter,
            FileName = Path.GetFileName(currentPath)
        };
        string? directory = Path.GetDirectoryName(currentPath);
        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
        {
            dialog.InitialDirectory = directory;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return null;
        }

        return SupportedMediaExtensions.Contains(Path.GetExtension(dialog.FileName))
            ? Path.GetFullPath(dialog.FileName)
            : null;
    }

    private async Task<bool> PlayQueueEntryAsync(StudioQueueEntry entry)
    {
        if (_operationInProgress || !_queue.Contains(entry))
        {
            return false;
        }

        bool opened;
        _launchingFromQueue = true;
        try
        {
            opened = await LaunchMediaAsync(entry.MediaPath, entry.SubtitlePath, resumeState: null);
        }
        finally
        {
            _launchingFromQueue = false;
        }

        if (!opened)
        {
            return false;
        }

        _queueNavigationActive = true;
        // Played items stay in the list (dimmed with a check); only Remove/Clear delete them.
        entry.IsPlayed = true;
        TryPersistQueue();
        QueueList.SelectedItem = entry;
        QueueList.ScrollIntoView(entry);
        UpdateQueueUi();
        int position = _queue.IndexOf(entry) + 1;
        ActionStatusText.Text = $"Playing {position} of {_queue.Count} in Up Next";
        return true;
    }

    private int FindCurrentQueueIndex()
    {
        if (string.IsNullOrWhiteSpace(_ownedMediaPath) || _queue.Count == 0)
        {
            return -1;
        }

        string fullCurrent = Path.GetFullPath(_ownedMediaPath);
        for (int i = 0; i < _queue.Count; i++)
        {
            if (string.Equals(_queue[i].MediaPath, fullCurrent, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private async Task NavigateNextMediaAsync(bool preferQueue = false)
    {
        if (_operationInProgress)
        {
            return;
        }

        if (_activeMode == AppMode.Pictures)
        {
            StepPicture(+1);
            return;
        }

        int curQueueIdx = FindCurrentQueueIndex();
        if ((_queueNavigationActive || preferQueue) && curQueueIdx >= 0 && _queue.Count > 1)
        {
            int nextIdx = (curQueueIdx + 1) % _queue.Count;
            if (nextIdx == 0)
            {
                foreach (StudioQueueEntry entry in _queue)
                {
                    entry.IsPlayed = false;
                }
            }
            await PlayQueueEntryAsync(_queue[nextIdx]);
            return;
        }

        if (preferQueue && NextQueueEntry() is { } queuedNext)
        {
            await PlayQueueEntryAsync(queuedNext);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_ownedMediaPath) && File.Exists(_ownedMediaPath))
        {
            Func<string, bool> predicate = MediaFolderNavigator.GetMatchingCategoryPredicate(_ownedMediaPath);
            MediaFolderNavigator.AdjacentMediaResult? adjacent = MediaFolderNavigator.FindAdjacent(_ownedMediaPath, +1, predicate);
            if (adjacent is not null)
            {
                bool opened = await LaunchMediaAsync(adjacent.TargetPath, FindSidecarSubtitle(adjacent.TargetPath), resumeState: null);
                if (opened)
                {
                    ActionStatusText.Text = $"Next in folder ({adjacent.TargetIndexZeroBased + 1} of {adjacent.TotalCount}): {Path.GetFileName(adjacent.TargetPath)}";
                }
                return;
            }
        }

        if (_queue.Count > 0 && NextQueueEntry() is { } fallback)
        {
            await PlayQueueEntryAsync(fallback);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_ownedMediaPath))
        {
            ActionStatusText.Text = "No other matching media files in this folder.";
        }
    }

    private async Task NavigatePreviousMediaAsync(bool alwaysStepPrevious)
    {
        if (_operationInProgress)
        {
            return;
        }

        if (_activeMode == AppMode.Pictures)
        {
            StepPicture(-1);
            return;
        }

        if (!alwaysStepPrevious)
        {
            long posMs = _engine?.Read()?.PositionMilliseconds ?? (long)TimelineSlider.Value;
            if (posMs > 3000)
            {
                await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, 0));
                ActionStatusText.Text = "Back to start (press again for previous file)";
                return;
            }
        }

        int curQueueIdx = FindCurrentQueueIndex();
        if (_queueNavigationActive && curQueueIdx >= 0 && _queue.Count > 1)
        {
            int prevIdx = (curQueueIdx - 1 + _queue.Count) % _queue.Count;
            await PlayQueueEntryAsync(_queue[prevIdx]);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_ownedMediaPath) && File.Exists(_ownedMediaPath))
        {
            Func<string, bool> predicate = MediaFolderNavigator.GetMatchingCategoryPredicate(_ownedMediaPath);
            MediaFolderNavigator.AdjacentMediaResult? adjacent = MediaFolderNavigator.FindAdjacent(_ownedMediaPath, -1, predicate);
            if (adjacent is not null)
            {
                bool opened = await LaunchMediaAsync(adjacent.TargetPath, FindSidecarSubtitle(adjacent.TargetPath), resumeState: null);
                if (opened)
                {
                    ActionStatusText.Text = $"Previous in folder ({adjacent.TargetIndexZeroBased + 1} of {adjacent.TotalCount}): {Path.GetFileName(adjacent.TargetPath)}";
                }
                return;
            }
        }

        await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, 0));
    }

    /// <summary>First item not yet played; if everything has played, start the list over.</summary>
    private StudioQueueEntry? NextQueueEntry()
    {
        StudioQueueEntry? next = _queue.FirstOrDefault(entry => !entry.IsPlayed);
        if (next is null && _queue.Count > 0)
        {
            foreach (StudioQueueEntry entry in _queue)
            {
                entry.IsPlayed = false;
            }

            next = _queue[0];
        }

        return next;
    }

    private void AddPathsToQueue(
        IEnumerable<string> paths,
        bool persist = true,
        bool announce = true)
    {
        HashSet<string> existing = new(
            _queue.Select(entry => entry.MediaPath),
            StringComparer.OrdinalIgnoreCase);
        int added = 0;

        foreach (string path in MediaRegistry.ExpandDroppedPaths(paths))
        {
            if (!File.Exists(path) || !SupportedMediaExtensions.Contains(Path.GetExtension(path)))
            {
                continue;
            }

            string fullPath = Path.GetFullPath(path);
            if (!existing.Add(fullPath))
            {
                continue;
            }

            _queue.Add(QueueStateStore.CreateEntry(fullPath, FindSidecarSubtitle(fullPath)));
            added++;
        }

        if (added > 0 && persist)
        {
            TryPersistQueue();
        }

        if (announce && added > 0)
        {
            ActionStatusText.Text = added == 1 ? "Added 1 item to Up Next" : $"Added {added} items to Up Next";
        }
        else if (announce)
        {
            ActionStatusText.Text = "No new supported media was added";
        }

        UpdateQueueUi();
    }

    private void RemoveSelectedQueueEntry()
    {
        if (QueueList.SelectedItem is not StudioQueueEntry selected)
        {
            return;
        }

        int index = _queue.IndexOf(selected);
        _queue.Remove(selected);
        _queueUndo.Capture(selected, index);
        TryPersistQueue();
        UpdateQueueUi();
        ActionStatusText.Text = "Removed from Up Next; no media file was deleted";
    }

    private void UndoQueueRemoval()
    {
        StudioQueueEntry? restored = _queueUndo.Restore(_queue);
        if (restored is null)
        {
            UpdateQueueUi();
            return;
        }

        TryPersistQueue();
        UpdateQueueUi();
        QueueList.SelectedItem = restored;
        ActionStatusText.Text = "Restored the last removed Up Next item";
    }

    private void ClearQueue()
    {
        if (_queue.Count == 0)
        {
            return;
        }

        _queue.Clear();
        _queueUndo.Clear();
        TryPersistQueue();
        UpdateQueueUi();
        ActionStatusText.Text = "Up Next cleared; no media files were deleted";
    }

    private void UpdateQueueUi()
    {
        QueueCountText.Text = _queue.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Up next stays out of the way until asked for (More > Up next); adding files never pops it open.
        _drawerQueueCount = _queue.Count;
        QueueEmptyText.Visibility = _queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueList.Visibility = _queue.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        PlayNextButton.IsEnabled = _queue.Count > 0 && !_operationInProgress;
        RemoveQueueButton.IsEnabled = QueueList.SelectedItem is not null && !_operationInProgress;
        ClearQueueButton.IsEnabled = _queue.Count > 0 && !_operationInProgress;
        AddQueueButton.IsEnabled = !_operationInProgress;
        UndoQueueButton.Visibility = _queueUndo.CanUndo ? Visibility.Visible : Visibility.Collapsed;
        UndoQueueButton.IsEnabled = _queueUndo.CanUndo && !_operationInProgress;
        UpdatePlaylistUi();
        UpdateRecentUi();
    }

    private void TryPersistQueue()
    {
        try
        {
            _queueStore.Save(_queue);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ActionStatusText.Text = "Queue is usable, but it could not be saved for restart";
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            paths.Length > 0)
        {
            _ = HandleDroppedPathsAsync(paths);
            e.Handled = true;
        }
    }

    private async Task HandleDroppedPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        if (paths.Count == 1 && File.Exists(paths[0]))
        {
            string single = paths[0];
            if (MediaRegistry.IsImage(single))
            {
                OpenPictureInPicturesMode(single);
                return;
            }
            if (MediaRegistry.IsSubtitle(single))
            {
                _ownedSubtitlePath = single;
                _subsGenerated = false;
                _engine?.ReloadSubtitle(single);
                LoadTranscriptDocument(single, _ownedMediaPath, announce: true);
                return;
            }
            if (MediaRegistry.IsVideo(single) || MediaRegistry.IsAudio(single))
            {
                await LaunchMediaAsync(single, FindSidecarSubtitle(single), resumeState: null);
                return;
            }
        }

        List<string> expanded = MediaRegistry.ExpandDroppedPaths(paths)
            .Where(File.Exists)
            .ToList();
        if (expanded.Count == 0)
        {
            ActionStatusText.Text = "No supported media files were found in that drop.";
            return;
        }

        if (expanded.All(MediaRegistry.IsImage))
        {
            OpenPictureInPicturesMode(expanded[0], expanded.Count > 1 ? expanded : null);
            if (expanded.Count > 1)
            {
                ShowToast($"Opened {expanded.Count} photos — use ← / → to browse", null);
                ActionStatusText.Text = $"Opened {expanded.Count} dropped photos.";
            }
            return;
        }

        List<string> playable = expanded
            .Where(p => MediaRegistry.IsVideo(p) || MediaRegistry.IsAudio(p))
            .ToList();
        if (playable.Count == 0)
        {
            return;
        }

        if (playable.Count == 1)
        {
            await LaunchMediaAsync(playable[0], FindSidecarSubtitle(playable[0]), resumeState: null);
            return;
        }

        await FormPlaylistAndPlayAsync(playable, openDrawer: !_fullscreen);
    }

    private void OpenQueueDrawer()
    {
        CloseLibrary();
        CloseHistory();
        CloseScenes();
        CloseTranscript();
        CloseSettings();
        WatchInspectorPanel.Visibility = Visibility.Collapsed;
        PicturesInspectorPanel.Visibility = Visibility.Collapsed;
        SoundInspectorPanel.Visibility = Visibility.Collapsed;
        QueueCard.Visibility = Visibility.Visible;
        SetDrawerOpen(true);
    }

    private async Task FormPlaylistAndPlayAsync(IReadOnlyList<string> playablePaths, bool openDrawer)
    {
        List<StudioQueueEntry> newEntries = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in playablePaths)
        {
            if (!File.Exists(raw) || (!MediaRegistry.IsVideo(raw) && !MediaRegistry.IsAudio(raw)))
            {
                continue;
            }
            string fullPath = Path.GetFullPath(raw);
            if (!seen.Add(fullPath))
            {
                continue;
            }
            newEntries.Add(QueueStateStore.CreateEntry(fullPath, FindSidecarSubtitle(fullPath)));
        }

        if (newEntries.Count == 0)
        {
            return;
        }

        for (int wait = 0; wait < 40 && _operationInProgress && !_closing; wait++)
        {
            await Task.Delay(50);
        }

        if (_closing)
        {
            return;
        }

        if (_operationInProgress)
        {
            ActionStatusText.Text = "Busy opening another file — drop again in a moment.";
            return;
        }

        _queue.Clear();
        _queueUndo.Clear();
        foreach (StudioQueueEntry entry in newEntries)
        {
            _queue.Add(entry);
        }

        TryPersistQueue();
        UpdateQueueUi();

        bool started = await PlayQueueEntryAsync(_queue[0]);

        if (openDrawer && QueueCard.Visibility != Visibility.Visible)
        {
            OpenQueueDrawer();
        }

        if (_queue.Count > 0)
        {
            QueueList.SelectedItem = _queue[0];
            QueueList.ScrollIntoView(_queue[0]);
        }

        if (started)
        {
            ActionStatusText.Text = $"Playlist formed: playing 1 of {_queue.Count} (rest in Up Next)";
            ShowToast($"Playlist ready: {_queue.Count} files in Up Next", null);
        }
        else
        {
            ActionStatusText.Text = $"Added {_queue.Count} files to Up Next, but the first file could not be opened.";
            ShowToast($"Added {_queue.Count} files to Up Next (first file failed to open)", null);
        }
    }

    internal async Task HandleExternalMediaBatchAsync(IReadOnlyList<string> rawPaths)
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();

        List<string> expanded = MediaRegistry.ExpandDroppedPaths(rawPaths)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (expanded.Count == 0)
        {
            return;
        }

        bool withinStartupBurst = (DateTime.UtcNow - _loadedUtc).TotalSeconds < 6.0 &&
            _startupMediaPath is not null &&
            File.Exists(_startupMediaPath);

        if (expanded.All(MediaRegistry.IsImage))
        {
            if (withinStartupBurst &&
                MediaRegistry.IsImage(_startupMediaPath!) &&
                !expanded.Contains(_startupMediaPath!, StringComparer.OrdinalIgnoreCase))
            {
                expanded.Insert(0, _startupMediaPath!);
            }

            OpenPictureInPicturesMode(expanded[0], expanded.Count > 1 ? expanded : null);
            ActionStatusText.Text = expanded.Count > 1
                ? $"Opened {expanded.Count} selected pictures."
                : $"Opened {Path.GetFileName(expanded[0])}.";
            return;
        }

        List<string> playable = expanded
            .Where(p => MediaRegistry.IsVideo(p) || MediaRegistry.IsAudio(p))
            .ToList();
        if (playable.Count == 0)
        {
            return;
        }

        if (withinStartupBurst &&
            (MediaRegistry.IsVideo(_startupMediaPath!) || MediaRegistry.IsAudio(_startupMediaPath!)) &&
            !playable.Contains(_startupMediaPath!, StringComparer.OrdinalIgnoreCase))
        {
            playable.Insert(0, _startupMediaPath!);
        }

        if (playable.Count >= 2 && !(withinStartupBurst && string.Equals(_ownedMediaPath, _startupMediaPath, StringComparison.OrdinalIgnoreCase)))
        {
            await FormPlaylistAndPlayAsync(playable, openDrawer: !_fullscreen);
            return;
        }

        AddPathsToQueue(playable, persist: true, announce: false);
        if (withinStartupBurst &&
            string.Equals(_ownedMediaPath, _startupMediaPath, StringComparison.OrdinalIgnoreCase))
        {
            if (_queue.FirstOrDefault(entry => string.Equals(entry.MediaPath, _startupMediaPath, StringComparison.OrdinalIgnoreCase)) is { } first)
            {
                first.IsPlayed = true;
                TryPersistQueue();
                UpdateQueueUi();
            }
            _queueNavigationActive = _queue.Count > 1;
            ActionStatusText.Text = playable.Count > 1
                ? $"Playing 1 of {playable.Count} selected files (rest in Up Next)."
                : $"Playing {Path.GetFileName(playable[0])}.";
            return;
        }

        StudioQueueEntry? firstEntry = _queue.FirstOrDefault(entry =>
            string.Equals(entry.MediaPath, playable[0], StringComparison.OrdinalIgnoreCase));
        if (firstEntry is not null)
        {
            await PlayQueueEntryAsync(firstEntry);
        }
        else
        {
            await LaunchEmbeddedAsync(playable[0], FindSidecarSubtitle(playable[0]), null);
        }

        ActionStatusText.Text = playable.Count > 1
            ? $"Playing 1 of {playable.Count} selected files (rest in Up Next)."
            : $"Playing {Path.GetFileName(playable[0])}.";
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        bool hasSupportedMedia = e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] paths &&
            MediaRegistry.HasAnyFastDropCandidate(paths);
        e.Effects = hasSupportedMedia ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_activeMode == AppMode.Pictures && e.Key is Key.Oem5 or Key.OemPipe)
        {
            SetPictureHoldOriginal(false);
        }
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        if (e.Key == Key.Escape && CommandPaletteOverlay.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseCommandPalette();
        }
        else if (e.Key == Key.Escape && ShortcutSheetOverlay is { Visibility: Visibility.Visible })
        {
            e.Handled = true;
            CloseShortcutSheet();
        }
        else if (e.Key == Key.Escape && _mediaInfoHud?.IsOpen == true)
        {
            e.Handled = true;
            _mediaInfoHud.Hide();
        }
        else if (control && !shift && e.Key == Key.I && !IsTypingControlFocused)
        {
            e.Handled = true;
            ToggleMediaInfoHud();
        }
        else if (!control && shift && e.Key == Key.I && !IsTypingControlFocused)
        {
            e.Handled = true;
            ToggleMediaInfoHud();
        }
        else if (control && !shift && e.Key == Key.C && !IsTypingControlFocused && !AnyScreenOpen)
        {
            e.Handled = true;
            CopyCurrentFrameOrPhotoToClipboard();
        }
        else if (!control && shift && e.Key == Key.OemQuestion && !IsTypingControlFocused)
        {
            e.Handled = true;
            ToggleShortcutSheet();
        }
        else if (control && !shift && e.Key == Key.PageUp && !IsTypingControlFocused && !AnyScreenOpen)
        {
            e.Handled = true;
            await JumpChapterAsync(-1);
        }
        else if (control && !shift && e.Key == Key.PageDown && !IsTypingControlFocused && !AnyScreenOpen)
        {
            e.Handled = true;
            await JumpChapterAsync(1);
        }
        else if (_activeMode == AppMode.Pictures && e.Key is Key.Oem5 or Key.OemPipe && !e.IsRepeat)
        {
            SetPictureHoldOriginal(true);
        }
        else if (_activeMode == AppMode.Pictures && e.Key == Key.Escape && EraseToolbar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            PictureCancelErase_Click(EraseToolbar, new RoutedEventArgs());
        }
        else if (_activeMode == AppMode.Pictures && !control && !shift &&
                 e.Key is Key.Left or Key.Right &&
                 EraseToolbar.Visibility != Visibility.Visible &&
                 Keyboard.FocusedElement is not TextBox &&
                 CommandPaletteOverlay.Visibility != Visibility.Visible &&
                 LibraryOverlay.Visibility != Visibility.Visible &&
                 HistoryOverlay.Visibility != Visibility.Visible &&
                 SettingsOverlay.Visibility != Visibility.Visible)
        {
            e.Handled = true;
            StepPicture(e.Key == Key.Right ? 1 : -1);
        }
        else if (control && !shift && e.Key == Key.K)
        {
            e.Handled = true;
            OpenCommandPalette();
        }
        else if (e.Key == Key.Escape && SimilarityReviewPanel.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseSimilarityReview();
        }
        else if (e.Key == Key.Escape && LibraryOverlay.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseLibrary();
        }
        else if (e.Key == Key.Escape && HistoryOverlay.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseHistory();
        }
        else if (e.Key == Key.Escape && ScenesOverlay.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseScenes();
        }
        else if (e.Key == Key.Escape && HardToHearReviewPanel.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseHardToHearReviewButton_Click(HardToHearReviewPanel, new RoutedEventArgs());
        }
        else if (e.Key == Key.Escape && TranscriptOverlay.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseTranscript();
        }
        else if (e.Key == Key.Escape && SettingsOverlay.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseSettings();
        }
        else if (e.Key == Key.Escape && _openInfoToolTip is not null)
        {
            e.Handled = true;
            CloseInfoToolTip();
        }
        else if (control && !shift && e.Key is Key.D1 or Key.NumPad1)
        {
            e.Handled = true;
            NowPlayingRailButton_Click(NowPlayingRailButton, new RoutedEventArgs());
            OpenMediaButton.Focus();
        }
        else if (control && !shift && e.Key is Key.D2 or Key.NumPad2)
        {
            e.Handled = true;
            LibraryRailButton_Click(LibraryRailButton, new RoutedEventArgs());
        }
        else if (control && !shift && e.Key is Key.D3 or Key.NumPad3)
        {
            e.Handled = true;
            QueueRailButton_Click(QueueRailButton, new RoutedEventArgs());
        }
        else if (control && !shift && e.Key is Key.D4 or Key.NumPad4)
        {
            e.Handled = true;
            if (_activeMode != AppMode.Watch)
            {
                ActionStatusText.Text = "Scenes are for videos — switch to Watch mode first.";
                return;
            }
            CloseLibrary();
            CloseHistory();
            CloseTranscript();
            await OpenScenesAsync(forceRefresh: false);
        }
        else if (control && !shift && e.Key is Key.D5 or Key.NumPad5)
        {
            e.Handled = true;
            HistoryRailButton_Click(HistoryRailButton, new RoutedEventArgs());
        }
        else if (control && !shift && e.Key is Key.D6 or Key.NumPad6)
        {
            e.Handled = true;
            TranscriptRailButton_Click(TranscriptRailButton, new RoutedEventArgs());
        }
        else if (control && !shift && e.Key is Key.D7 or Key.NumPad7)
        {
            e.Handled = true;
            SettingsRailButton_Click(SettingsRailButton, new RoutedEventArgs());
        }
        else if (control && !shift && e.Key == Key.S &&
            LibraryOverlay.Visibility == Visibility.Visible &&
            SavePlaylistButton.IsEnabled)
        {
            e.Handled = true;
            SavePlaylistFromQueue();
        }
        else if (control && !shift && e.Key == Key.Z &&
            QueueCard.IsKeyboardFocusWithin && _queueUndo.CanUndo)
        {
            e.Handled = true;
            UndoQueueRemoval();
        }
        else if (control && shift && e.Key == Key.O)
        {
            e.Handled = true;
            await AddQueueFromPickerAsync();
        }
        else if (control && e.Key == Key.O)
        {
            e.Handled = true;
            await OpenMediaPickerAsync();
        }
        else if (control && e.Key == Key.Enter)
        {
            e.Handled = true;
            await NavigateNextMediaAsync(preferQueue: false);
        }
        else if (!control && !shift && e.Key == Key.PageDown && !ShouldSuppressPageMediaNav())
        {
            e.Handled = true;
            await NavigateNextMediaAsync(preferQueue: false);
        }
        else if (!control && !shift && e.Key == Key.PageUp && !ShouldSuppressPageMediaNav())
        {
            e.Handled = true;
            await NavigatePreviousMediaAsync(alwaysStepPrevious: true);
        }
        else if (!control && e.Key == Key.Enter &&
            QueueList.IsKeyboardFocusWithin &&
            QueueList.SelectedItem is StudioQueueEntry selectedQueueItem)
        {
            e.Handled = true;
            await PlayQueueEntryAsync(selectedQueueItem);
        }
        else if (!control && e.Key == Key.Enter &&
            PlaylistList.IsKeyboardFocusWithin &&
            LoadPlaylistButton.IsEnabled)
        {
            e.Handled = true;
            LoadPlaylistButton_Click(LoadPlaylistButton, new RoutedEventArgs());
        }
        else if (!control && e.Key == Key.Enter &&
            HistoryList.IsKeyboardFocusWithin &&
            ResumeRecentButton.IsEnabled)
        {
            e.Handled = true;
            ResumeRecentButton_Click(ResumeRecentButton, new RoutedEventArgs());
        }
        else if (!control && e.Key == Key.Enter &&
            ScenesList.IsKeyboardFocusWithin &&
            GoToSceneButton.IsEnabled)
        {
            e.Handled = true;
            GoToSceneButton_Click(GoToSceneButton, new RoutedEventArgs());
        }
        else if (!control && e.Key == Key.Enter &&
            TranscriptResultsList.IsKeyboardFocusWithin &&
            GoToTranscriptButton.IsEnabled)
        {
            e.Handled = true;
            await GoToSelectedTranscriptAsync();
        }
        else if (e.Key == Key.Delete && QueueList.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            RemoveSelectedQueueEntry();
        }
        else if (e.Key == Key.Delete &&
            PlaylistList.IsKeyboardFocusWithin &&
            DeletePlaylistButton.IsEnabled)
        {
            e.Handled = true;
            DeletePlaylistButton_Click(DeletePlaylistButton, new RoutedEventArgs());
        }
        else if (e.Key == Key.Delete &&
            PlaylistItemsList.IsKeyboardFocusWithin &&
            RemovePlaylistItemButton.IsEnabled)
        {
            e.Handled = true;
            RemovePlaylistItemButton_Click(RemovePlaylistItemButton, new RoutedEventArgs());
        }
        else if (e.Key == Key.Delete && HistoryList.IsKeyboardFocusWithin && RemoveRecentButton.IsEnabled)
        {
            e.Handled = true;
            RemoveRecentButton_Click(RemoveRecentButton, new RoutedEventArgs());
        }
        else if (e.Key == Key.Delete && ScenesList.IsKeyboardFocusWithin && BookmarkActionsButton.IsEnabled)
        {
            e.Handled = true;
            RemoveBookmarkButton_Click(BookmarkActionsButton, new RoutedEventArgs());
        }
    }

    private bool ShouldSuppressPageMediaNav()
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ||
            CommandPaletteOverlay.Visibility == Visibility.Visible ||
            LibraryOverlay.Visibility == Visibility.Visible ||
            HistoryOverlay.Visibility == Visibility.Visible ||
            TranscriptOverlay.Visibility == Visibility.Visible ||
            ScenesOverlay.Visibility == Visibility.Visible ||
            SettingsOverlay.Visibility == Visibility.Visible)
        {
            return true;
        }

        DependencyObject? cur = Keyboard.FocusedElement as DependencyObject;
        while (cur is not null)
        {
            if (cur is System.Windows.Controls.Primitives.TextBoxBase or
                System.Windows.Controls.Primitives.Selector or
                ListBoxItem or ComboBoxItem or Slider)
            {
                return true;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void InfoButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button plain && plain.ToolTip is string words)
        {
            // Plain-text info circles get a wrapped tooltip the first time they are clicked.
            plain.ToolTip = new ToolTip
            {
                Content = new TextBlock { Text = words, TextWrapping = TextWrapping.Wrap, MaxWidth = 344, LineHeight = 17.5 }
            };
        }

        if (sender is not Button button || button.ToolTip is not ToolTip toolTip)
        {
            return;
        }

        bool shouldOpen = !toolTip.IsOpen;
        if (_openInfoToolTip is not null && !ReferenceEquals(_openInfoToolTip, toolTip))
        {
            _openInfoToolTip.IsOpen = false;
        }

        toolTip.PlacementTarget = button;
        toolTip.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        toolTip.HorizontalOffset = 0;
        toolTip.VerticalOffset = 6;
        toolTip.IsOpen = shouldOpen;
        _openInfoToolTip = shouldOpen ? toolTip : null;
        e.Handled = true;
    }

    private void CloseInfoToolTip()
    {
        if (_openInfoToolTip is null)
        {
            return;
        }

        _openInfoToolTip.IsOpen = false;
        _openInfoToolTip = null;
    }

    private async void ResumeSessionButton_Click(object sender, RoutedEventArgs e)
    {
        WorkspaceSessionState? saved = _savedSession;
        if (saved is null || !File.Exists(saved.MediaPath))
        {
            ActionStatusText.Text = "The previous media file is no longer available";
            UpdateResumeAction();
            return;
        }

        string? subtitlePath = saved.SubtitlePath is not null && File.Exists(saved.SubtitlePath)
            ? saved.SubtitlePath
            : FindSidecarSubtitle(saved.MediaPath);
        await LaunchMediaAsync(saved.MediaPath, subtitlePath, saved);
    }

    private Task<bool> LaunchMediaAsync(
        string mediaPath,
        string? subtitlePath,
        WorkspaceSessionState? resumeState) => LaunchMediaWithIntentAsync(
            mediaPath,
            subtitlePath,
            resumeState is null
                ? null
                : new RestoreIntent(resumeState.LastPositionMilliseconds, resumeState.WasPlaying));

    private Task<bool> LaunchMediaWithIntentAsync(
        string mediaPath,
        string? subtitlePath,
        RestoreIntent? restoreIntent)
    {
        if (!string.Equals(_ownedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase))
        {
            SaveCurrentPerFileState();
            ClipClear();
        }

        if (MediaRegistry.IsImage(mediaPath))
        {
            OpenPictureInPicturesMode(mediaPath);
            return Task.FromResult(true);
        }

        // Per-file auto-resume memory (opt-out in Settings): if caller didn't supply an explicit resume spot,
        // check PerFileStateStore for saved position (>5s and <95% through) and start playing seamlessly there.
        if (restoreIntent is null && _perFileStateStore.TryGetResumePositionMs(mediaPath) is long savedPosMs)
        {
            restoreIntent = new RestoreIntent(savedPosMs, WasPlaying: true);
        }

        if (_embedded)
        {
            return LaunchEmbeddedAsync(mediaPath, subtitlePath, restoreIntent);
        }

        // No external player: if the built-in engine is missing, say so in plain words and stop.
        ActionStatusText.Text = VideoEngineMissingMessage;
        return Task.FromResult(false);
    }

    private const string VideoEngineMissingMessage =
        "Lowbeam can't find its video engine. Reinstall Lowbeam to fix this.";

    private async void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        int? status = _lastReport?.Candidates.SingleOrDefault()?.ControlReadback?.PlayStatusCode;
        ControlRequest request = status == 2
            ? new ControlRequest(ControlKind.Pause, 1)
            : new ControlRequest(ControlKind.Play, 2);
        await ExecuteControlAsync(request);
    }

    private async void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        bool muted = _lastReport?.Candidates.SingleOrDefault()?.ControlReadback?.Muted == true;
        await ExecuteControlAsync(new ControlRequest(ControlKind.Mute, muted ? 0 : 1));
    }

    private void SettingsHeatmapToggle_Click(object sender, RoutedEventArgs e)
    {
        _showTimelineHeatmap = SettingsHeatmapToggle.IsChecked == true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TimelineHeatmapOffFlag)!);
            if (_showTimelineHeatmap)
            {
                if (File.Exists(TimelineHeatmapOffFlag)) File.Delete(TimelineHeatmapOffFlag);
                if (_ownedMediaPath is { } m && File.Exists(m))
                {
                    _ = LoadTimelineHeatmapAsync(m, _mediaGeneration);
                }
            }
            else
            {
                File.WriteAllText(TimelineHeatmapOffFlag, "off");
                _heatmapCts?.Cancel();
                _timelineHeatmapPeaks = [];
                RenderTimelineHeatmap(0);
            }
        }
        catch (IOException) { }
    }

    private void OpenMpvUserConf_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string confPath = LowbeamPaths.MpvUserConfPath;
            Directory.CreateDirectory(Path.GetDirectoryName(confPath)!);
            if (!File.Exists(confPath))
            {
                File.WriteAllText(confPath,
                    "# Optional Lowbeam mpv overrides (key=value, one per line; applies on next launch)\n" +
                    "# Example:\n" +
                    "# deband=yes\n" +
                    "# sub-font-size=44\n");
            }
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{confPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"Could not open mpv-user.conf: {ex.Message}", null);
        }
    }

    private void StudioSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not Slider slider || slider == TimelineSlider || slider == VolumeSlider)
        {
            return;
        }
        double defaultValue = slider == PictureStrengthSlider
            ? 100.0
            : slider == SoundRestoreMixSlider || slider == WatchResembleMixSlider
                ? 45.0
                : 0.0;
        slider.Value = defaultValue;
        e.Handled = true;
    }

    private void TimelineHeatmapCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double max = TimelineSlider.Maximum > 0 ? TimelineSlider.Maximum : 1;
        RenderTimelineHeatmap(TimelineSlider.Value / max);
    }

    private async Task LoadTimelineHeatmapAsync(string mediaPath, int generation)
    {
        _heatmapCts?.Cancel();
        CancellationTokenSource myCts = new();
        _heatmapCts = myCts;
        CancellationToken ct = myCts.Token;
        _timelineHeatmapPeaks = [];
        RenderTimelineHeatmap(0);

        if (!_showTimelineHeatmap || !File.Exists(mediaPath))
        {
            if (ReferenceEquals(_heatmapCts, myCts))
            {
                _heatmapCts = null;
            }
            myCts.Dispose();
            return;
        }

        try
        {
            string? cacheFile = TryGetHeatmapCachePath(mediaPath);
            double[]? cached = TryLoadCachedHeatmap(cacheFile);
            double[] peaks;
            if (cached is { Length: > 0 })
            {
                peaks = cached;
            }
            else
            {
                peaks = await Task.Run(() => WaveformService.ExtractPeaksAsync(mediaPath, bucketCount: 120, ct), ct);
                if (!ct.IsCancellationRequested && peaks.Length > 0 && cacheFile is not null)
                {
                    TrySaveCachedHeatmap(cacheFile, peaks);
                }
            }
            if (ct.IsCancellationRequested || generation != _mediaGeneration)
            {
                return;
            }
            _timelineHeatmapPeaks = peaks;
            double max = TimelineSlider.Maximum > 0 ? TimelineSlider.Maximum : 1;
            RenderTimelineHeatmap(TimelineSlider.Value / max);
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (ReferenceEquals(_heatmapCts, myCts))
            {
                _heatmapCts = null;
            }
            myCts.Dispose();
        }
    }

    private static string? TryGetHeatmapCachePath(string mediaPath)
    {
        try
        {
            FileInfo fi = new(mediaPath);
            if (!fi.Exists) return null;
            byte[] hash = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}"));
            string key = Convert.ToHexString(hash)[..16].ToLowerInvariant();
            string dir = Path.Combine(LowbeamPaths.AppDataRoot, "Cache", "Heatmap");
            return Path.Combine(dir, $"{key}.json");
        }
        catch { return null; }
    }

    private static double[]? TryLoadCachedHeatmap(string? cacheFile)
    {
        if (string.IsNullOrEmpty(cacheFile) || !File.Exists(cacheFile)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<double[]>(File.ReadAllText(cacheFile));
        }
        catch { return null; }
    }

    private static void TrySaveCachedHeatmap(string cacheFile, double[] peaks)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            DurableFile.WriteAllTextAtomic(cacheFile, System.Text.Json.JsonSerializer.Serialize(peaks));
        }
        catch { }
    }

    private void RenderTimelineHeatmap(double progressFraction)
    {
        if (TimelineHeatmapCanvas is null)
        {
            return;
        }
        TimelineHeatmapCanvas.Children.Clear();
        _heatmapBars.Clear();
        _heatmapLastPlayedBar = -1;

        if (!_showTimelineHeatmap || _timelineHeatmapPeaks.Length == 0)
        {
            return;
        }

        double w = TimelineHeatmapCanvas.ActualWidth;
        double h = TimelineHeatmapCanvas.ActualHeight;
        if (w < 24 || h < 6)
        {
            return;
        }

        int count = _timelineHeatmapPeaks.Length;
        double slot = w / count;
        double barW = Math.Max(1.0, slot * 0.58);
        double clamped = Math.Clamp(progressFraction, 0.0, 1.0);
        int playedIdx = (int)(clamped * count);
        _heatmapLastPlayedBar = playedIdx;

        for (int i = 0; i < count; i++)
        {
            double barH = Math.Max(2.0, _timelineHeatmapPeaks[i] * (h - 2.0));
            System.Windows.Shapes.Rectangle rect = new()
            {
                Width = barW,
                Height = barH,
                RadiusX = 0.8,
                RadiusY = 0.8,
                Fill = i <= playedIdx ? HeatmapPlayedBrush : HeatmapUnplayedBrush
            };
            Canvas.SetLeft(rect, i * slot);
            Canvas.SetTop(rect, h - barH);
            TimelineHeatmapCanvas.Children.Add(rect);
            _heatmapBars.Add(rect);
        }
    }

    private void UpdateTimelineHeatmapProgress(long positionMs, long durationMs)
    {
        if (!_showTimelineHeatmap || _heatmapBars.Count == 0 || durationMs <= 0)
        {
            return;
        }
        int playedIdx = (int)(Math.Clamp(positionMs / (double)durationMs, 0.0, 1.0) * _heatmapBars.Count);
        if (playedIdx == _heatmapLastPlayedBar)
        {
            return;
        }
        _heatmapLastPlayedBar = playedIdx;
        for (int i = 0; i < _heatmapBars.Count; i++)
        {
            _heatmapBars[i].Fill = i <= playedIdx ? HeatmapPlayedBrush : HeatmapUnplayedBrush;
        }
    }

    private long ComputeTimelineMsFromPointer(MouseEventArgs e)
    {
        double width = Math.Max(1.0, TimelineSlider.ActualWidth);
        double frac = Math.Clamp(e.GetPosition(TimelineSlider).X / width, 0.0, 1.0);
        return Math.Clamp((long)Math.Round(frac * TimelineSlider.Maximum), 0, (long)Math.Max(0, TimelineSlider.Maximum));
    }

    private void UpdateTimelineScrubVisualsAndFastSeek(long targetMs, bool forceSeek)
    {
        long totalMs = (long)Math.Max(0, TimelineSlider.Maximum);
        _lastPlayheadDisplaySec = -1;
        CurrentTimeText.Text = FormatTime(targetMs);
        PositionText.Text = $"{FormatTime(targetMs)} / {FormatTime(totalMs)}";
        UpdateShelfPlayhead(targetMs);
        if (totalMs > 0)
        {
            UpdateSoundWaveformProgress(targetMs, totalMs);
            UpdateTimelineHeatmapProgress(targetMs, totalMs);
        }

        long now = Environment.TickCount64;
        if (forceSeek || now - _lastScrubSeekTickMs >= 40)
        {
            _lastScrubSeekTickMs = now;
            _engine?.SeekFast(targetMs);
        }
    }

    private void TimelineSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!TimelineSlider.IsEnabled || TimelineSlider.Maximum <= 0)
        {
            return;
        }
        e.Handled = true;
        _timelineDragging = true;
        TimelineSlider.Focus();
        TimelineSlider.CaptureMouse();
        long targetMs = ComputeTimelineMsFromPointer(e);
        _syncingControls = true;
        try
        {
            TimelineSlider.Value = targetMs;
        }
        finally
        {
            _syncingControls = false;
        }
        UpdateTimelineScrubVisualsAndFastSeek(targetMs, forceSeek: true);
    }

    private void TimelineSlider_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_timelineDragging)
        {
            UpdateTimelineHoverPreview(e);
            return;
        }
        HideTimelineHoverPreview();
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            CommitTimelineScrub();
            return;
        }
        e.Handled = true;
        long targetMs = ComputeTimelineMsFromPointer(e);
        _syncingControls = true;
        try
        {
            TimelineSlider.Value = targetMs;
        }
        finally
        {
            _syncingControls = false;
        }
        UpdateTimelineScrubVisualsAndFastSeek(targetMs, forceSeek: false);
    }

    private void TimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_timelineDragging || _syncingControls)
        {
            return;
        }

        long targetMs = Math.Clamp((long)Math.Round(TimelineSlider.Value), 0, (long)Math.Max(0, TimelineSlider.Maximum));
        UpdateTimelineScrubVisualsAndFastSeek(targetMs, forceSeek: false);
    }

    private void CommitTimelineScrub()
    {
        if (!_timelineDragging)
        {
            return;
        }

        _timelineDragging = false;
        _lastPlayheadDisplaySec = -1;
        long targetMs = Math.Clamp((long)Math.Round(TimelineSlider.Value), 0, (long)Math.Max(0, TimelineSlider.Maximum));
        _pendingSeekTargetMs = targetMs;
        _seekIssuedAtMs = Environment.TickCount64;
        _seekGraceUntilMs = _seekIssuedAtMs + 1500;
        _seekRestartGenAtCommit = _engine?.PlaybackRestartGeneration ?? 0;
        if (TimelineSlider.IsMouseCaptured)
        {
            TimelineSlider.ReleaseMouseCapture();
        }
        _engine?.Seek(targetMs);
        long totalMs = (long)Math.Max(0, TimelineSlider.Maximum);
        CurrentTimeText.Text = FormatTime(targetMs);
        PositionText.Text = $"{FormatTime(targetMs)} / {FormatTime(totalMs)}";
        UpdateShelfPlayhead(targetMs);
        if (totalMs > 0)
        {
            UpdateTimelineHeatmapProgress(targetMs, totalMs);
        }
    }

    private void TimelineSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_timelineDragging)
        {
            e.Handled = true;
            CommitTimelineScrub();
        }
    }

    private void TimelineSlider_LostMouseCapture(object sender, MouseEventArgs e) => CommitTimelineScrub();

    private void TimelineSlider_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_syncingControls && IsSliderCommitKey(e.Key))
        {
            _timelineKeySeeking = true;
            _seekGraceUntilMs = Environment.TickCount64 + 1200;
        }
    }

    private void TimelineSlider_KeyUp(object sender, KeyEventArgs e)
    {
        if (!_syncingControls && IsSliderCommitKey(e.Key))
        {
            e.Handled = true;
            _timelineKeySeeking = false;
            long targetMs = Math.Clamp((long)Math.Round(TimelineSlider.Value), 0, (long)Math.Max(0, TimelineSlider.Maximum));
            _pendingSeekTargetMs = targetMs;
            _seekIssuedAtMs = Environment.TickCount64;
            _seekRestartGenAtCommit = _engine?.PlaybackRestartGeneration ?? 0;
            _seekGraceUntilMs = _seekIssuedAtMs + 1500;
            _engine?.Seek(targetMs);
            CurrentTimeText.Text = FormatTime(targetMs);
            UpdateShelfPlayhead(targetMs);
        }
    }

    private bool _volumeDragging;

    private void VolumeSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _volumeDragging = true;

    private void VolumeSlider_LostMouseCapture(object sender, MouseEventArgs e) => _volumeDragging = false;

    // While dragging, the volume follows the thumb right away; the poll no longer yanks it back.
    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_volumeDragging && !_syncingControls)
        {
            _engine?.SetVolume((int)Math.Round(VolumeSlider.Value));
        }
    }

    private async void VolumeSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _volumeDragging = false;
        if (!_syncingControls)
        {
            await ExecuteControlAsync(new ControlRequest(ControlKind.Volume, checked((long)Math.Round(VolumeSlider.Value))));
        }
    }

    private async void VolumeSlider_KeyUp(object sender, KeyEventArgs e)
    {
        if (!_syncingControls && IsSliderCommitKey(e.Key))
        {
            e.Handled = true;
            await ExecuteControlAsync(new ControlRequest(
                ControlKind.Volume,
                checked((long)Math.Round(VolumeSlider.Value))));
        }
    }

    internal static bool IsSliderCommitKey(Key key) => key is
        Key.Left or Key.Right or Key.Up or Key.Down or
        Key.PageUp or Key.PageDown or Key.Home or Key.End;

    private async Task<bool> ExecuteControlAsync(ControlRequest request)
    {
        if (_embedded)
        {
            return await ExecuteEmbeddedControlAsync(request);
        }

        ActionStatusText.Text = VideoEngineMissingMessage;
        return false;
    }

    private void TryPersistSession(bool force)
    {
        if (_ownedMediaPath is null || _lastReport?.Status != ProbeStatus.Ready)
        {
            return;
        }

        PlaybackCandidate? candidate = _lastReport.Candidates.SingleOrDefault();
        NumericControlReadback? state = candidate?.ControlReadback;
        if (candidate?.StartTime is null || state is null ||
            !TitleMatchesMedia(candidate.MainWindowTitle, _ownedMediaPath))
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!force && now - _lastSessionSave < SessionSaveInterval)
        {
            return;
        }

        try
        {
            WorkspaceSessionState snapshot = SessionStateStore.Create(
                _ownedMediaPath,
                _ownedSubtitlePath,
                candidate.ProcessId,
                candidate.StartTime.Value,
                state.PositionMilliseconds ?? 0,
                state.PlayStatusCode == 2,
                state.VolumePercent,
                state.Muted,
                state.SpeedRaw);
            _sessionStore.Save(snapshot);
            _savedSession = snapshot;
            _lastSessionSave = now;
            UpdateRecentProgress(
                _ownedMediaPath,
                snapshot.LastPositionMilliseconds,
                state.TotalTimeMilliseconds,
                snapshot.WasPlaying);
            TryPersistRecent();
            UpdateResumeAction(connected: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ActionStatusText.Text = "Playback works, but session recovery could not be saved";
        }
    }

    private void SetControlEnabled(bool enabled)
    {
        NumericControlReadback? state = _lastReport?.Candidates.SingleOrDefault()?.ControlReadback;
        PlayPauseButton.IsEnabled = enabled && !_operationInProgress && state?.PlayStatusCode != -1;
        TimelineSlider.IsEnabled = enabled && !_operationInProgress && state?.TotalTimeMilliseconds > 0;
        VolumeSlider.IsEnabled = enabled && !_operationInProgress && state?.VolumePercent is not null;
        MuteButton.IsEnabled = enabled && !_operationInProgress && state?.Muted is not null;
    }

    private void UpdateResumeAction(bool connected = false)
    {
        bool resumable = _runtimeValidation.Ready && !connected &&
            !_operationInProgress &&
            _savedSession is not null &&
            File.Exists(_savedSession.MediaPath);
        ResumeSessionButton.Visibility = resumable ? Visibility.Visible : Visibility.Collapsed;
        ResumeSessionButton.IsEnabled = resumable;
    }

    private static string? FindSidecarSubtitle(string mediaPath)
    {
        string? directory = Path.GetDirectoryName(mediaPath);
        string baseName = Path.GetFileNameWithoutExtension(mediaPath);
        if (directory is null || string.IsNullOrWhiteSpace(baseName))
        {
            return null;
        }

        foreach (string extension in new[] { ".srt", ".vtt", ".ass", ".ssa" })
        {
            string candidate = Path.Combine(directory, baseName + extension);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool TitleMatchesMedia(string? title, string mediaPath)
    {
        string fileName = Path.GetFileName(mediaPath);
        return !string.IsNullOrWhiteSpace(title) &&
            title.Contains(fileName, StringComparison.OrdinalIgnoreCase);
    }

    private static string CleanWindowTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Equals("Lowbeam", StringComparison.OrdinalIgnoreCase))
        {
            return "Ready";
        }

        const string suffix = " - Lowbeam";
        return title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? title[..^suffix.Length]
            : title;
    }

    private static string FormatPlaybackState(string? state) => state switch
    {
        "running" => "Playing",
        "paused" => "Paused",
        "stopped" => "Stopped",
        "noMedia" => "No media",
        null => "Unavailable",
        _ => "Unknown"
    };

    private static string FormatTime(long? milliseconds)
    {
        if (milliseconds is null || milliseconds < 0)
        {
            return "00:00";
        }

        TimeSpan value = TimeSpan.FromMilliseconds(milliseconds.Value);
        return value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"m\:ss");
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void MainWindow_StateChanged(object? sender, EventArgs e) =>
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
