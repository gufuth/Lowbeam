using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Lowbeam.App;

/// <summary>The Brighter drawer: live picture sliders that change what you are watching right now,
/// plus the DarkIR low-light model as its own separate button.</summary>
public partial class MainWindow
{
    private System.Windows.Threading.DispatcherTimer? _statusFade;

    /// <summary>Short notices in the control bar ("Done", "Louder voices on") fade after a few seconds
    /// instead of sitting there forever; problems stay until the next change.</summary>
    private void WatchActionStatus()
    {
        _statusFade = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _statusFade.Tick += (_, _) => { _statusFade!.Stop(); ActionStatusText.Text = string.Empty; };
        System.ComponentModel.DependencyPropertyDescriptor
            .FromProperty(TextBlock.TextProperty, typeof(TextBlock))
            .AddValueChanged(ActionStatusText, (_, _) =>
            {
                _statusFade!.Stop();
                string text = ActionStatusText.Text;
                bool keepVisible = text.Contains("could not", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("not available", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("did not", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("failed", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("stalled", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("...", StringComparison.Ordinal)
                    || text.Contains('…')
                    || text.Contains('%')
                    || text.StartsWith("Open a video", StringComparison.Ordinal);
                if (text.Length > 0 && !keepVisible)
                {
                    _statusFade.Start();
                }
            });
    }

    private bool _picLoading;

    private Slider[] PictureSliders => [PicShadows, PicBrightness, PicContrast, PicColour, PicTemp, PicTint, PicHue, PicGrain, PicSharp, PicBanding, PicClarity];

    private PictureLook CurrentLook => new(
        PicShadows.Value, PicBrightness.Value, PicContrast.Value, PicColour.Value,
        PicGrain.Value, PicSharp.Value, PicBanding.Value, PicClarity.Value,
        PicTemp.Value, PicTint.Value, PicHue.Value);

    private bool PictureOpen => LookTabContent.Visibility == Visibility.Visible;

    private void ShowPictureCard(bool show)
    {
        if (show)
        {
            SelectWatchInspectorTab(InspectorTabLook);
        }
        PictureRailButton.Tag = show ? "Active" : null;
    }

    private void PictureRailButton_Click(object sender, RoutedEventArgs e) => TogglePicture();

    private void TogglePicture()
    {
        CloseLibrary();
        CloseHistory();
        CloseScenes();
        CloseTranscript();
        CloseSettings();
        ShowPictureCard(true);
        SetDrawerOpen(true);
        UpdatePictureLabels();
        RefreshRecentCopies();
        SyncEnhanceRangeUi();
        if (_enhCancellation is null && _enhResult is null)
        {
            ResetEnhButtons();
        }

        PicShadows.Focus();
    }

    private void ClosePicture()
    {
        ShowPictureCard(false);
        SetDrawerOpen(false);
    }

    private void ClosePicture_Click(object sender, RoutedEventArgs e) => ClosePicture();

    private void UpdatePictureLabels()
    {
        foreach (Slider slider in PictureSliders.Append(PicVoices))
        {
            if (FindName(slider.Name + "Value") is TextBlock label)
            {
                label.Text = Math.Round(slider.Value).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        if (SoundInspectorVoicesValueText is not null)
        {
            SoundInspectorVoicesValueText.Text = Math.Round(PicVoices.Value).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        SyncLookCarryOverUi();
    }

    private bool HasActiveLookAdjustments =>
        ColorCastAnalyzer.BuildFfmpegFilter(CurrentLook, _activeLutPath, _activeLutStrength) != "null";

    private void SyncLookCarryOverUi()
    {
        Visibility vis = HasActiveLookAdjustments ? Visibility.Visible : Visibility.Collapsed;
        if (ClipIncludeLookCheck is not null)
        {
            ClipIncludeLookCheck.Visibility = vis;
        }
        if (EnhIncludeLookCheck is not null)
        {
            EnhIncludeLookCheck.Visibility = vis;
        }
    }

    private System.Windows.Threading.DispatcherTimer? _picApplyTimer;

    private System.Windows.Threading.DispatcherTimer CreatePicApplyTimer()
    {
        System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(60) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _engine?.SetPicture(_comparing ? PictureLook.Neutral : CurrentLook);
        };
        return timer;
    }

    private void PicSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_picLoading || !IsLoaded)
        {
            return;
        }

        UpdatePictureLabels();
        // Apply once the slider has paused for a moment: every tick used to reload the video
        // filters and shaders, which made the picture stutter while dragging.
        _picApplyTimer ??= CreatePicApplyTimer();
        _picApplyTimer.Stop();
        _picApplyTimer.Start();
        RefreshBrighterLamp();
    }

    private void PicVoices_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_picLoading || !IsLoaded || _engine is null)
        {
            return;
        }

        UpdatePictureLabels();
        bool wantOn = PicVoices.Value > 0;
        if (wantOn != _voiceBoost)
        {
            VoiceBoostButton_Click(VoiceBoostButton, new RoutedEventArgs());
        }

        _engine.VoiceAmount = PicVoices.Value;
        if (SoundInspectorVoicesSlider is not null && Math.Abs(SoundInspectorVoicesSlider.Value - PicVoices.Value) > 0.5)
        {
            SoundInspectorVoicesSlider.Value = PicVoices.Value;
        }
    }

    private void PicRtx_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null)
        {
            return;
        }

        bool turnOn = !_rtxOn;
        string? note = _engine.SetRtx(turnOn);
        _rtxOn = turnOn;
        bool active = _engine.RtxActive;
        PicRtxButton.Content = turnOn ? (active ? "Live RTX upscale: on (not confirmed)" : "Live RTX upscale: waiting") : "Live RTX upscale: off";
        PicRtxButton.Foreground = turnOn && active ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xED, 0xBF, 0x58)) : (System.Windows.Media.Brush)FindResource("TextBrush");
        if (CutRtxQuickBtn is not null)
        {
            CutRtxQuickBtn.Content = turnOn ? "Live RTX upscale: on" : "Live RTX upscale: off";
            CutRtxQuickBtn.Foreground = turnOn && active ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xED, 0xBF, 0x58)) : (System.Windows.Media.Brush)FindResource("TextBrush");
        }
        PicRtxStatus.Text = note ?? (turnOn
            ? "Asked the graphics card to sharpen. I cannot see it working yet: switch Super Resolution on in the NVIDIA app, then use Hold to see the original."
            : "Needs Super Resolution switched on in the NVIDIA app.");
        UpdateRtxSettingsRows();
    }

    private bool _rtxOn;
    private int _darkIrSeconds = 10;

    private void PicLen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out int seconds))
        {
            return;
        }

        _darkIrSeconds = seconds;
        foreach (Button b in new[] { PicLen10, PicLen20, PicLen30, PicLen60 })
        {
            b.Foreground = (string)b.Tag == tag
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xED, 0xBF, 0x58))
                : (System.Windows.Media.Brush)FindResource("MutedTextBrush");
        }
        SyncEnhanceRangeUi();
    }

    private async void WatchAutoColorFix_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media) || MediaRegistry.IsAudio(media))
        {
            ShowToast("Open a video first.", null);
            return;
        }

        WatchAutoColorFixBtn.IsEnabled = false;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready)
            {
                ShowToast("FFmpeg is not ready on this PC.", null);
                return;
            }
            double posSec = Math.Max(0, (_engine?.Read()?.PositionMilliseconds ?? 0) / 1000.0);
            ColorCastResult res = await Task.Run(() => ColorCastAnalyzer.AnalyzeVideoFrameAsync(ffmpeg.FfmpegPath, media, posSec, CancellationToken.None));
            if (!string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _picLoading = true;
            try
            {
                PicTemp.Value = res.SuggestedTemp;
                PicTint.Value = res.SuggestedTint;
            }
            finally
            {
                _picLoading = false;
            }
            UpdatePictureLabels();
            _engine?.SetPicture(CurrentLook);
            RefreshBrighterLamp();
            ActionStatusText.Text = res.Summary;
            ShowToast(res.Summary, null);
        }
        catch (Exception ex)
        {
            ShowToast($"Auto color fix failed: {ex.Message}", null);
        }
        finally
        {
            WatchAutoColorFixBtn.IsEnabled = true;
        }
    }

    private CancellationTokenSource? _colorExportCts;

    private async void WatchExportColorFix_Click(object sender, RoutedEventArgs e)
    {
        if (_colorExportCts is not null)
        {
            _colorExportCts.Cancel();
            ActionStatusText.Text = "Cancelling color export…";
            return;
        }
        if (_ownedMediaPath is not { } media || !File.Exists(media) || MediaRegistry.IsAudio(media))
        {
            ShowToast("Open a video first.", null);
            return;
        }
        if (ColorCastAnalyzer.BuildFfmpegFilter(CurrentLook, _activeLutPath, _activeLutStrength) == "null")
        {
            ShowToast("Adjust color, light, LUT, grain, or sharpness sliders first.", null);
            return;
        }
        if (!TryBeginGpuWorkflow("Export Color-Fixed", out string? busy))
        {
            ShowToast(busy ?? "Another GPU job is already running.", null);
            return;
        }

        _colorExportCts = new CancellationTokenSource();
        CancellationToken ct = _colorExportCts.Token;
        object? origLabel = WatchExportColorFixBtn.Content;
        WatchExportColorFixBtn.Content = "Cancel Color Export";
        ActionStatusText.Text = "Exporting color-fixed video copy…";
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate(), ct);
            if (!ffmpeg.Ready)
            {
                ShowToast("FFmpeg is not ready on this PC.", null);
                return;
            }
            PictureLook look = CurrentLook;
            string? lut = _activeLutPath;
            double lutStrength = _activeLutStrength;
            string outPath = await Task.Run(() => ColorCastAnalyzer.ExportColorFixedVideoAsync(ffmpeg.FfmpegPath, media, look, ct, lut, lutStrength), ct);
            RememberCopy(outPath, "Color-fixed copy");
            RefreshRecentCopies();
            ActionStatusText.Text = $"Saved {Path.GetFileName(outPath)}";
            ShowToast($"Saved color-fixed copy: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException)
        {
            ActionStatusText.Text = "Color export cancelled.";
        }
        catch (Exception ex)
        {
            ShowToast($"Color export failed: {ex.Message}", null);
        }
        finally
        {
            _colorExportCts?.Dispose();
            _colorExportCts = null;
            WatchExportColorFixBtn.Content = origLabel;
            EndGpuWorkflow("Export Color-Fixed");
        }
    }

    private CancellationTokenSource? _hdrExportCts;

    private async void WatchHdrToSdr_Click(object sender, RoutedEventArgs e)
    {
        if (_hdrExportCts is not null)
        {
            _hdrExportCts.Cancel();
            ActionStatusText.Text = "Cancelling HDR → SDR tone-map…";
            return;
        }
        if (_ownedMediaPath is not { } media || !File.Exists(media) || MediaRegistry.IsAudio(media))
        {
            ShowToast("Open a video first.", null);
            return;
        }
        if (!TryBeginGpuWorkflow("HDR → SDR Tone-Map", out string? busyReason))
        {
            ShowToast(busyReason!, null);
            return;
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            EndGpuWorkflow("HDR → SDR Tone-Map");
            ShowToast("FFmpeg is not ready on this PC.", null);
            return;
        }

        long rawDurMs = _engine?.Read()?.LengthMilliseconds ?? 0;
        long durMs = rawDurMs > 0 ? rawDurMs : (long)Math.Max(0, TimelineSlider.Maximum);
        double totalSec = Math.Max(1.0, durMs / 1000.0);
        using CancellationTokenSource cts = new();
        _hdrExportCts = cts;
        WatchHdrToSdrBtn.Content = "Cancel HDR → SDR";
        ActionStatusText.Text = "Tone-mapping washed-out HDR video to SDR…";
        try
        {
            string outPath = await EnhanceCopyService.ExportHdrToSdrAsync(
                media,
                totalSec,
                ffmpeg,
                msg => Dispatcher.BeginInvoke(() => ActionStatusText.Text = msg),
                cts.Token);
            RememberCopy(outPath, "HDR → SDR tone-mapped");
            RefreshRecentCopies();
            if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                OfferWatchCompare(outPath, isWholeVideo: true);
            }
            ActionStatusText.Text = $"Saved {Path.GetFileName(outPath)}";
            ShowToast($"Saved SDR tone-mapped copy: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException)
        {
            ActionStatusText.Text = "HDR → SDR export cancelled.";
        }
        catch (Exception ex)
        {
            ShowToast($"HDR → SDR export failed: {ex.Message}", null);
        }
        finally
        {
            _hdrExportCts = null;
            EndGpuWorkflow("HDR → SDR Tone-Map");
            WatchHdrToSdrBtn.Content = "Fix Washed-Out HDR (SDR Export)";
        }
    }

    private void UpdateRtxSettingsRows()
    {
        RtxConfigurationText.Text = _rtxOn ? "REQUESTED" : "OFF";
        RtxConfigurationText.Foreground = (System.Windows.Media.Brush)FindResource(_rtxOn ? "TextBrush" : "MutedTextBrush");
        bool active = _engine?.RtxActive == true;
        RtxActivityText.Text = active ? "ACTIVE" : "INACTIVE";
        RtxActivityText.Foreground = active ? ReadyBrush : (System.Windows.Media.Brush)FindResource("MutedTextBrush");
        RtxSummaryText.Text = active
            ? "RTX Super Resolution has been requested inside Lowbeam. A visible change is not confirmed yet."
            : "RTX Super Resolution runs inside Lowbeam. Turn it on from the Picture panel. It is off until you do.";
    }

    private void RefreshBrighterLamp()
    {
        // The rail button glows mint while any picture slider is moved off zero.
        bool active = !CurrentLook.IsNeutral;
        PictureRailButton.Tag = PictureOpen || active ? "Active" : null;
    }

    private bool _comparing;

    private void PicCompare_Down(object sender, MouseButtonEventArgs e)
    {
        _comparing = true;
        _engine?.SetPicture(PictureLook.Neutral);
        _engine?.SetHoldOriginalLut(true);
    }

    private void PicCompare_Up(object sender, MouseButtonEventArgs e)
    {
        _comparing = false;
        _engine?.SetPicture(CurrentLook);
        _engine?.SetHoldOriginalLut(false);
    }

    private void PicReset_Click(object sender, RoutedEventArgs e)
    {
        _picLoading = true;
        foreach (Slider slider in PictureSliders)
        {
            slider.Value = 0;
        }

        _picLoading = false;
        ClearActiveLutInternal();
        UpdatePictureLabels();
        _engine?.SetPicture(PictureLook.Neutral);
        RefreshBrighterLamp();
    }

    internal List<string>? _forcedStackIds;

    /// <summary>Quick brighten from the shortcut / command palette: runs DarkIR alone and never touches the checkboxes.</summary>
    private void PicDarkIr_Click(object sender, RoutedEventArgs e)
    {
        if (_enhCancellation is not null)
        {
            ShowToast("Another AI job is running. Wait for it or cancel it first.", null);
            return;
        }
        _enhStackResult = null;
        _forcedStackIds = ["darkir"];
        EnhRunStack_Click(EnhRunStackButton, new RoutedEventArgs());
    }
}
