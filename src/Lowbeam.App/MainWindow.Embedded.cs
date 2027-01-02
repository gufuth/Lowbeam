using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Lowbeam.App;

/// <summary>
/// One-window playback: video plays inside the center panel through the embedded engine.
/// The engine state is turned into the same probe report the rest of the window already reads,
/// so queue, recent, bookmarks, scenes and transcripts keep working unchanged.
/// </summary>
public partial class MainWindow
{
    private IPlaybackEngine? _engine;
    private VideoSurfaceHost? _videoHost;
    private bool _embedded;
    private bool _closing;
    private int _mediaGeneration;
    private string? _embeddedUnavailableReason;

    private int _drawerQueueCount;

    private async void RefreshToolStatus()
    {
        void Show(System.Windows.Controls.TextBlock label, bool ready, string plainSummary, string? detail = null)
        {
            label.Text = ready ? "Ready" : "Needs setup";
            label.Foreground = (System.Windows.Media.Brush)FindResource(ready ? "TextBrush" : "MutedTextBrush");
            label.ToolTip = string.IsNullOrWhiteSpace(detail)
                ? plainSummary
                : $"{plainSummary}\n\nDetails: {detail}";
        }

        ToolHealthReport report = await Task.Run(ToolHealthService.Inspect);
        Show(ToolStatusEngine, _embedded && report.LibMpv.Ready,
            _embedded && report.LibMpv.Ready ? "Built-in video player is ready." : "Video player needs setup.",
            report.LibMpv.Detail);
        Show(ToolStatusFfmpeg, report.Ffmpeg.Ready,
            report.Ffmpeg.Ready ? "FFmpeg media engine is ready for clips, repairs, and thumbnails." : "FFmpeg needs setup.",
            report.Ffmpeg.Detail);
        Show(ToolStatusWhisper, report.WhisperCuda.Ready,
            report.WhisperCuda.Ready ? "Offline subtitle engine is ready on this PC." : "Offline subtitle engine needs setup.",
            report.WhisperCuda.Detail);
        Show(ToolStatusSimilar, report.VisionPython.Ready && report.AudioPython.Ready,
            report.VisionPython.Ready && report.AudioPython.Ready ? "Local photo, video, and audio AI environments are ready." : "One of the local AI environments needs setup.",
            $"{report.VisionPython.Detail} | {report.AudioPython.Detail}");
        Show(ToolStatusNvenc, report.EnhanceBinaries.Ready,
            report.EnhanceBinaries.Ready ? "Installed AI photo, video, and sound tools are ready." : "Some AI tools are missing.",
            report.EnhanceBinaries.Detail);
        Show(ToolStatusCompare, report.LocalLlm.Ready,
            report.LocalLlm.Ready ? "Offline English translation and summaries are ready." : "Offline translation/summary engine needs setup.",
            report.LocalLlm.Detail);
    }

    private bool _videoPlaying;

    private bool AnyScreenOpen =>
        LibraryOverlay.IsVisible || HistoryOverlay.IsVisible ||
        TranscriptOverlay.IsVisible || SettingsOverlay.IsVisible ||
        CommandPaletteOverlay.IsVisible ||
        (ShortcutSheetOverlay is { IsVisible: true });

    // The video surface is a native window and always draws above WPF, so it must step aside
    // whenever another screen or non-Watch mode is open on top of it.
    private void UpdateVideoStageVisibility()
    {
        bool watchMode = _activeMode == AppMode.Watch;
        bool modalOverVideo = watchMode && _videoPlaying && AnyScreenOpen && !_audioOnly;
        VideoStage.Visibility = watchMode && _videoPlaying && !AnyScreenOpen && !_audioOnly ? Visibility.Visible : Visibility.Collapsed;
        AudioStage.Visibility = watchMode && _videoPlaying && !AnyScreenOpen && _audioOnly ? Visibility.Visible : Visibility.Collapsed;
        if (VideoFrozenBackdropImage is not null)
        {
            if (!modalOverVideo)
            {
                VideoFrozenBackdropImage.Visibility = Visibility.Collapsed;
            }
            else if (VideoFrozenBackdropImage.Source is not null)
            {
                VideoFrozenBackdropImage.Visibility = Visibility.Visible;
            }
        }
        if (VideoStage.Visibility != Visibility.Visible)
        {
            _zoomBoxOverlay?.Hide();
        }
    }

    private void SetDrawerOpen(bool open)
    {
        _inspectorOpen = open;
        SideDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        DrawerGapColumn.Width = new GridLength(0);
        DrawerColumn.Width = new GridLength(open ? 332 : 0);
    }

    private void InitializeEmbeddedEngine()
    {
        _engine = MpvEngine.TryCreate(out string reason);
        if (_engine is null)
        {
            _embeddedUnavailableReason = reason;
            _runtimeValidation = new RuntimeValidation(
                _runtimeValidation.Root,
                false,
                "VIDEO ENGINE MISSING",
                VideoEngineMissingMessage);
            RuntimeModeText.Text = _runtimeValidation.ModeLabel;
            RuntimeModeText.Foreground = WarningBrush;
            return;
        }

        _embedded = true;
        _runtimeValidation = new RuntimeValidation(
            _runtimeValidation.Root,
            true,
            "ONE WINDOW  |  LIBMPV",
            "Video plays inside this window.");
        _videoHost = new VideoSurfaceHost();
        VideoStage.Child = _videoHost;
        _videoHost.VideoClicked += OnVideoClicked;
        _videoHost.VideoRightClicked += (_, _) => ShowVideoContextMenu();
        _videoHost.VideoWheel += HandleVideoWheel;
        _videoHost.FilesDropped += paths => Dispatcher.BeginInvoke(() => _ = HandleDroppedPathsAsync(paths));
        EnsureFullscreenTimer();
        Closing += (_, _) =>
        {
            _closing = true;
            SaveCurrentPerFileState();
            _mediaInfoHud?.Hide();
            _refreshTimer.Stop();
            ShutdownEmbeddedEngine();
        };
        foreach (System.Windows.UIElement overlay in new System.Windows.UIElement[]
        {
            LibraryOverlay, HistoryOverlay, TranscriptOverlay, SettingsOverlay, CommandPaletteOverlay, ShortcutSheetOverlay
        }.Where(o => o is not null))
        {
            overlay.IsVisibleChanged += (_, _) => UpdateVideoStageVisibility();
        }
        RuntimeModeText.Text = _runtimeValidation.ModeLabel;
        RuntimeModeText.Foreground = (System.Windows.Media.Brush)FindResource("MutedTextBrush");
    }

    private DispatcherTimer? _clickTimer;

    // One click pauses or plays; two quick clicks go fullscreen (the single click waits to see which).
    private void OnVideoClicked(bool doubled)
    {
        if (_closing || AnyScreenOpen)
        {
            return;
        }

        _clickTimer?.Stop();
        if (doubled)
        {
            // When zoomed in, double-click puts the picture back; otherwise it toggles full screen.
            if (_zCurZoom > 1.001 && !_fullscreen)
            {
                ResetZoom();
            }
            else
            {
                SetFullscreen(!_fullscreen);
            }

            return;
        }

        _clickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        _clickTimer.Tick += (_, _) =>
        {
            _clickTimer?.Stop();
            if (!_closing && !AnyScreenOpen && !_zoomDragMoved)
            {
                PlayPauseButton_Click(PlayPauseButton, new RoutedEventArgs());
            }
        };
        _clickTimer.Start();
    }

    private void ShutdownEmbeddedEngine()
    {
        if (!_embedded)
        {
            return;
        }

        SyncEmbeddedReport();
        // Stop the engine while its window still exists, then let go of the window.
        _engine?.Dispose();
        _engine = null;
        VideoStage.Child = null;
        _embedded = false;
    }

    private async Task<bool> LaunchEmbeddedAsync(
        string mediaPath,
        string? subtitlePath,
        RestoreIntent? restoreIntent)
    {
        if (_closing)
        {
            return false;
        }

        if (MediaRegistry.IsImage(mediaPath))
        {
            _engine?.Pause();
            _autoTranscriptCancellation?.Cancel();
            _transcriptionCancellation?.Cancel();
            _stemsCts?.Cancel();
            _voiceDubCts?.Cancel();
            _studioFxCts?.Cancel();
            _hdrExportCts?.Cancel();
            _propainterCts?.Cancel();
            _samAudioCts?.Cancel();
            _soundAudioEnhanceCts?.Cancel();
            _enhCancellation?.Cancel();
            _samAudioLiveActive = false;
            _samAudioLiveWavPath = null;
            OpenPictureInPicturesMode(mediaPath);
            return true;
        }

        int generation = Interlocked.Increment(ref _mediaGeneration);
        _autoTranscriptCancellation?.Cancel();
        _transcriptionCancellation?.Cancel();

        await _refreshGate.WaitAsync();
        if (_closing || generation != _mediaGeneration)
        {
            _refreshGate.Release();
            return false;
        }

        _refreshTimer.Stop();
        _operationInProgress = true;
        UpdateQueueUi();
        SetControlEnabled(false);
        OpenMediaButton.IsEnabled = false;
        ResumeSessionButton.IsEnabled = false;
        ActionStatusText.Text = restoreIntent is null ? "Opening..." : "Restoring session...";

        try
        {
            if (_engine is null || _videoHost is null)
            {
                ActionStatusText.Text = _embeddedUnavailableReason ?? "Video engine is not available";
                return false;
            }

            if (!File.Exists(mediaPath))
            {
                ActionStatusText.Text = "That file could not be found";
                return false;
            }

            subtitlePath ??= FindSidecarSubtitle(mediaPath);
            bool mediaChanged = _ownedMediaPath?.Equals(mediaPath, StringComparison.OrdinalIgnoreCase) != true;
            _ownedMediaPath = mediaPath;
            _queueNavigationActive = _launchingFromQueue;
            _ownedSubtitlePath = subtitlePath;
            _subsGenerated = false;
            if (mediaChanged)
            {
                _stemsCts?.Cancel();
                _voiceDubCts?.Cancel();
                _studioFxCts?.Cancel();
                _hdrExportCts?.Cancel();
                _propainterCts?.Cancel();
                _samAudioCts?.Cancel();
                _soundAudioEnhanceCts?.Cancel();
                _enhCancellation?.Cancel();
                _samAudioLiveActive = false;
                _samAudioLiveWavPath = null;
                _hardToHearResult = null;
                _hardToHearBookmark = null;
                HardToHearReviewPanel.Visibility = Visibility.Collapsed;
                ResetZoom();
                _orientRot = 0;
                _orientFlip = false;
                ApplyOrientation();
                ClipClear();
                _enhStackResult = null;
                _enhResult = null;
                _propainterResult = null;
                _watchCompareWipeOn = false;
                _geminiConfirmedKey = null;
                ResetLiveVoiceRescueForNewMedia();
                if (EnhAutoRecommendBanner is not null) EnhAutoRecommendBanner.Visibility = Visibility.Collapsed;
                if (WatchCompareBar is not null) WatchCompareBar.Visibility = Visibility.Collapsed;
                if (WatchCompareSplitRow is not null) WatchCompareSplitRow.Visibility = Visibility.Collapsed;
                if (WatchCompareSplitSlider is not null) WatchCompareSplitSlider.Value = 0.5;
                if (WatchCompareWipeBtn is not null) WatchCompareWipeBtn.Content = "Split Wipe: OFF";
                if (_enhCancellation is null)
                {
                    _enhActiveTool = null;
                    ResetEnhButtons();
                }
                if (WatchTextFilterBox is not null)
                {
                    WatchTextFilterBox.Text = string.Empty;
                }
                _liveNoiseReduction = false;
                if (WatchRemoveNoiseToggle is not null)
                {
                    WatchRemoveNoiseToggle.IsChecked = false;
                }
                _engine.NoiseReduction = false;
                ClearTranscriptDocument(
                    "No subtitles loaded yet",
                    "Turn on Auto Subtitles or click Generate Subtitles.",
                    "Waiting for media…");
            }

            _stemVoiceOn = true;
            _stemMusicOn = true;
            _stemMedia = null;
            _originalAudioTrackId = -1;
            if (WatchRemoveMusicToggle is not null)
            {
                WatchRemoveMusicToggle.IsChecked = false;
            }
            RefreshStemUi();
            _videoPlaying = true;
            _audioOnly = AudioExtensions.Contains(Path.GetExtension(mediaPath));
            if (_audioOnly)
            {
                SwitchMode(AppMode.Sound);
            }
            else if (_activeMode != AppMode.Watch)
            {
                SwitchMode(AppMode.Watch);
            }
            else
            {
                UpdateVideoStageVisibility();
            }
            UpdateTopBarFilename();
            SessionTitlePanel.Visibility = Visibility.Collapsed;
            UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            for (int wait = 0; wait < 20 && !_closing && _videoHost is not null && _videoHost.ChildHandle == nint.Zero; wait++)
            {
                await Task.Delay(25);
                UpdateLayout();
            }
            if (_closing || _engine is null || _videoHost is null)
            {
                return false;
            }

            if (_videoHost.ChildHandle == nint.Zero)
            {
                ActionStatusText.Text = "Video surface could not be created";
                return false;
            }

            long startAt = restoreIntent?.PositionMilliseconds ?? 0;
            bool startPaused = restoreIntent is { WasPlaying: false };
            if (!_engine.Open(mediaPath, subtitlePath, _videoHost.ChildHandle, startAt, startPaused))
            {
                _videoPlaying = false;
                ActionStatusText.Text = "The video engine could not open that file";
                SyncEmbeddedReport();
                return false;
            }

            if (!await WaitForEngineAsync(
                    snapshot => snapshot.StateCode == 7 ||
                        snapshot.StateCode == EngineSnapshot.StatePlaying ||
                        snapshot.StateCode == EngineSnapshot.StatePaused ||
                        snapshot.StateCode == EngineSnapshot.StateEnded,
                    8000,
                    generation)
                || _closing || _engine is null || generation != _mediaGeneration)
            {
                if (!_closing && generation == _mediaGeneration)
                {
                    _videoPlaying = false;
                    ActionStatusText.Text = "The file opened but did not start playing";
                    SyncEmbeddedReport();
                }

                return false;
            }

            if (_engine.Read() is { StateCode: 7 })
            {
                _videoPlaying = false;
                ActionStatusText.Text = "Lowbeam could not play that file (it may be damaged or a type it cannot read)";
                SyncEmbeddedReport();
                return false;
            }

            _videoHost.EnsureDropPassthrough();

            bool restoreMissed = false;
            if (startPaused)
            {
                // The film opens paused at the saved spot, so nothing plays out loud. A player that
                // cannot open paused gets paused here instead.
                if (!await WaitForEngineAsync(snapshot => snapshot.StateCode == EngineSnapshot.StatePaused, 1500))
                {
                    _engine?.Pause();
                    await WaitForEngineAsync(snapshot => snapshot.StateCode == EngineSnapshot.StatePaused, 1500);
                }
            }

            if (startAt > 0)
            {
                restoreMissed = !await WaitForEngineAsync(
                    snapshot => Math.Abs(snapshot.PositionMilliseconds - startAt) <= 3000 ||
                        (snapshot.LengthMilliseconds > 0 && startAt >= snapshot.LengthMilliseconds),
                    2500);
            }

            if (_closing || _engine is null || generation != _mediaGeneration)
            {
                return false;
            }

            SyncEmbeddedReport();
            ApplySavedPerFileState(mediaPath);
            LoadNativeChaptersForMedia();
            RefreshTimingReadout();
            RefreshDualSubtracksCombo();
            UpdateActiveAudioChainPill();
            EngineSnapshot? opened = _engine.Read();
            RecordRecentOpen(
                mediaPath,
                subtitlePath,
                opened?.PositionMilliseconds ?? 0,
                opened?.LengthMilliseconds,
                opened?.IsPlaying == true);
            TryPersistSession(force: true);
            ActionStatusText.Text = restoreIntent is null ? "" : restoreMissed ? "Opened, but could not return to the exact spot" : "Picked up where you left off";
            _ = ShowAudioStageAsync(mediaPath, generation);
            if (!_audioOnly && _activeMode != AppMode.Sound)
            {
                _ = LoadTimelineHeatmapAsync(mediaPath, generation);
            }
            if (_audioOnly || _activeMode == AppMode.Sound)
            {
                _ = LoadSoundStageForMediaAsync(mediaPath);
            }
            if (subtitlePath is not null && File.Exists(subtitlePath))
            {
                LoadTranscriptDocument(subtitlePath, mediaPath, announce: false);
            }
            RefreshLockedSubtitlesUi();
            _ = StartAutoTranscriptAsync(mediaPath, subtitlePath);
            return true;
        }
        finally
        {
            _operationInProgress = false;
            OpenMediaButton.IsEnabled = true;
            ResumeSessionButton.IsEnabled = true;
            SetControlEnabled(_lastReport?.Status == ProbeStatus.Ready);
            UpdateResumeAction(_lastReport?.Status == ProbeStatus.Ready);
            UpdateQueueUi();
            _refreshGate.Release();
            if (!_closing)
            {
                _refreshTimer.Start();
            }
        }
    }

    private async Task<bool> ExecuteEmbeddedControlAsync(ControlRequest request)
    {
        if (_engine is not { HasMedia: true })
        {
            ActionStatusText.Text = "Nothing is playing yet";
            return false;
        }

        EngineSnapshot? before = _engine.Read();
        switch (request.Kind)
        {
            case ControlKind.Play:
                _engine.Play();
                break;
            case ControlKind.Pause:
                _engine.Pause();
                break;
            case ControlKind.Toggle:
                if (before?.IsPlaying == true)
                {
                    _engine.Pause();
                }
                else
                {
                    _engine.Play();
                }

                break;
            case ControlKind.Seek:
                _seekRestartGenAtCommit = _engine.PlaybackRestartGeneration;
                _seekGraceUntilMs = Environment.TickCount64 + 1200;
                _engine.Seek(request.Value);
                break;
            case ControlKind.Volume:
                _engine.SetVolume((int)request.Value);
                break;
            case ControlKind.Mute:
                _engine.SetMuted(request.Value != 0);
                break;
            case ControlKind.Speed:
                _engine.SetRate(Math.Clamp(request.Value / 100.0, 0.25, 4.0));
                break;
            case ControlKind.FrameStep:
                _engine.StepFrame(request.Value >= 0, before?.PositionMilliseconds ?? 0, before?.FramesPerSecond ?? 24.0);
                break;
        }

        bool verified = await WaitForEngineAsync(snapshot => request.Kind switch
        {
            ControlKind.Play => snapshot.IsPlaying,
            ControlKind.Pause => snapshot.StateCode == EngineSnapshot.StatePaused,
            ControlKind.Toggle => before is not null && snapshot.IsPlaying != before.IsPlaying,
            ControlKind.Seek => Math.Abs(snapshot.PositionMilliseconds - request.Value) <= 700 ||
                (snapshot.LengthMilliseconds > 0 && request.Value >= snapshot.LengthMilliseconds &&
                 snapshot.PositionMilliseconds >= snapshot.LengthMilliseconds - 1500),
            ControlKind.Volume => Math.Abs(snapshot.VolumePercent - request.Value) <= 2,
            ControlKind.Mute => snapshot.Muted == (request.Value != 0),
            ControlKind.Speed => Math.Abs(snapshot.Rate - Math.Clamp(request.Value / 100.0, 0.25, 4.0)) < 0.02,
            ControlKind.FrameStep => snapshot.StateCode == EngineSnapshot.StatePaused &&
                (before is null || snapshot.PositionMilliseconds != before.PositionMilliseconds ||
                 (request.Value < 0 && before.PositionMilliseconds < 100) ||
                 (request.Value >= 0 && before.LengthMilliseconds > 0 && before.PositionMilliseconds >= before.LengthMilliseconds - 100)),
            _ => false
        }, 1500);

        SyncEmbeddedReport();
        ActionStatusText.Text = verified ? "Done" : "That change did not take effect";
        TryPersistSession(force: true);
        return verified;
    }

    private async Task<bool> WaitForEngineAsync(Func<EngineSnapshot, bool> condition, int timeoutMilliseconds, int? expectedGeneration = null)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (_closing || (expectedGeneration is int gen && gen != _mediaGeneration))
            {
                return false;
            }
            if (_engine?.Read() is { } snapshot && condition(snapshot))
            {
                return true;
            }

            await Task.Delay(40);
        }

        return false;
    }

    private void SyncEmbeddedReport()
    {
        ProbeReport report = BuildEmbeddedReport(_engine?.Read());
        _lastReport = report;
        RenderReport(report);
    }

    private ProbeReport BuildEmbeddedReport(EngineSnapshot? snapshot)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (snapshot is null || _ownedMediaPath is null)
        {
            return new ProbeReport(
                ProbeStatus.NotFound,
                "Open a video and it plays right here.",
                now,
                _runtimeValidation.Root,
                ProbeTimeoutMilliseconds,
                []);
        }

        int statusCode = snapshot.StateCode switch
        {
            1 or 2 or EngineSnapshot.StatePlaying => 2,
            EngineSnapshot.StatePaused => 1,
            7 => -1,
            _ => 0
        };
        string status = statusCode switch
        {
            2 => "running",
            1 => "paused",
            -1 => "noMedia",
            _ => "stopped"
        };

        using Process self = Process.GetCurrentProcess();
        var readback = new NumericControlReadback(
            snapshot.VolumePercent,
            snapshot.LengthMilliseconds,
            snapshot.PositionMilliseconds,
            snapshot.PositionMilliseconds,
            statusCode,
            status,
            snapshot.Muted,
            (int)Math.Round(snapshot.Rate * 100),
            snapshot.Rate,
            snapshot.VideoWidth,
            snapshot.VideoHeight,
            (int)Math.Round(snapshot.FramesPerSecond * 1000),
            snapshot.FramesPerSecond);
        var candidate = new PlaybackCandidate(
            Environment.ProcessId,
            "Lowbeam",
            Environment.ProcessPath,
            null,
            true,
            null,
            new DateTimeOffset(self.StartTime),
            null,
            Path.GetFileName(_ownedMediaPath) + " - Lowbeam",
            "LowbeamVideo",
            true,
            true,
            null,
            null,
            null,
            readback,
            null);
        return new ProbeReport(
            ProbeStatus.Ready,
            "Playing inside Lowbeam.",
            now,
            _runtimeValidation.Root,
            ProbeTimeoutMilliseconds,
            [candidate]);
    }

    private void ApplyEmbeddedChrome(ProbeReport report)
    {
        bool playing = report.Status == ProbeStatus.Ready;
        NumericControlReadback? state = playing ? report.Candidates[0].ControlReadback : null;
        _videoPlaying = playing;
        UpdateVideoStageVisibility();
        SessionTitlePanel.Visibility = (_activeMode == AppMode.Watch && !playing) ? Visibility.Visible : Visibility.Collapsed;
        ConnectionText.Text = playing
            ? $"{(state?.PlayStatusCode == 2 ? "PLAYING" : state?.PlayStatusCode == 1 ? "PAUSED" : "ENDED")}  |  {Path.GetFileName(_ownedMediaPath)}"
            : "READY";
        ProcessChipText.Text = "ONE WINDOW";
        if (!playing)
        {
            MediaTitleText.Text = "Ready for media";
            SessionSubtitleText.Text = "Open a video and it plays right here in this window.";
        }
    }
}
