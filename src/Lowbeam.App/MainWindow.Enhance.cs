using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Lowbeam.App;

internal enum EnhanceScopeMode
{
    Preview10s,
    MarkedRange,
    WholeVideo
}

/// <summary>"Make a better copy": unified range markers + one button per AI tool. Original is never touched.</summary>
public partial class MainWindow
{
    private CancellationTokenSource? _enhCancellation;
    private string? _enhResult;
    private EnhanceTool? _enhActiveTool;
    private string? _propainterResult;
    private EnhanceScopeMode _videoEnhanceScope = EnhanceScopeMode.Preview10s;
    private EnhanceScopeMode _audioEnhanceScope = EnhanceScopeMode.WholeVideo;

    internal static (double StartSec, double DurationSec) ComputeEnhanceRange(
        EnhanceScopeMode scope,
        long? clipInMs,
        long? clipOutMs,
        double currentPosSec,
        double totalDurationSec,
        double previewSec = 10.0)
    {
        if (scope == EnhanceScopeMode.MarkedRange && (clipInMs is not null || clipOutMs is not null))
        {
            double start = Math.Max(0.0, (clipInMs ?? 0L) / 1000.0);
            double end = clipOutMs is long oMs
                ? oMs / 1000.0
                : (totalDurationSec > start ? totalDurationSec : start + previewSec);
            return (start, Math.Max(1.0, end - start));
        }

        if (scope == EnhanceScopeMode.WholeVideo || (scope == EnhanceScopeMode.MarkedRange && totalDurationSec > 0))
        {
            return (0.0, totalDurationSec > 0 ? totalDurationSec : previewSec);
        }

        double cur = Math.Max(0.0, currentPosSec);
        double dur = totalDurationSec > 0
            ? Math.Min(previewSec, Math.Max(1.0, totalDurationSec - cur))
            : previewSec;
        return (cur, dur);
    }

    private (double StartSec, double DurationSec) ResolveScopeRange(EnhanceScopeMode scope)
    {
        double posSec = (_engine?.Read()?.PositionMilliseconds ?? 0) / 1000.0;
        double totalSec = Math.Max(0.0, TimelineSlider?.Maximum ?? 0) / 1000.0;
        return ComputeEnhanceRange(scope, _clipIn, _clipOut, posSec, totalSec, _darkIrSeconds);
    }

    private string FormatScopeSummary(EnhanceScopeMode scope)
    {
        long rawMs = _engine?.Read()?.LengthMilliseconds ?? 0;
        double totalSec = (rawMs > 0 ? rawMs : Math.Max(0.0, TimelineSlider?.Maximum ?? 0)) / 1000.0;
        bool hasMarkers = _clipIn is not null || _clipOut is not null;
        if (scope == EnhanceScopeMode.MarkedRange && hasMarkers)
        {
            string a = _clipIn is long i ? ClipTime(i) : "start";
            string b = _clipOut is long o ? ClipTime(o) : "end";
            var (_, d) = ResolveScopeRange(EnhanceScopeMode.MarkedRange);
            return $"Marked: {a} → {b} ({Math.Round(d):0}s)";
        }
        if (scope == EnhanceScopeMode.WholeVideo)
        {
            return totalSec >= 1.0
                ? (totalSec > EnhanceCopyService.MaxVideoSeconds
                    ? $"Whole video ({ClipTime((long)(totalSec * 1000.0))}) — first {EnhanceCopyService.MaxVideoSeconds / 60:0} min only"
                    : $"Whole video ({ClipTime((long)(totalSec * 1000.0))})")
                : "Whole video";
        }
        return $"Next {_darkIrSeconds}s from current spot";
    }

    private void SyncEnhanceRangeUi()
    {
        bool hasMarkers = _clipIn is not null || _clipOut is not null;
        if (CutSectionSummaryText is not null)
        {
            if (hasMarkers)
            {
                string a = _clipIn is long i ? ClipTime(i) : "start";
                string b = _clipOut is long o ? ClipTime(o) : "end";
                var (_, d) = ResolveScopeRange(EnhanceScopeMode.MarkedRange);
                CutSectionSummaryText.Text = $"Marked section: {a} → {b} ({Math.Round(d):0}s)";
            }
            else
            {
                CutSectionSummaryText.Text = "No markers set — press I (start) and O (end) anytime";
            }
        }
        if (VideoRangeSummaryText is not null) VideoRangeSummaryText.Text = FormatScopeSummary(_videoEnhanceScope);
        if (AudioRangeSummaryText is not null) AudioRangeSummaryText.Text = FormatScopeSummary(_audioEnhanceScope);
        if (SoundScopeSummaryText is not null) SoundScopeSummaryText.Text = FormatScopeSummary(_audioEnhanceScope);

        System.Windows.Media.Brush gold = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xED, 0xBF, 0x58));
        System.Windows.Media.Brush muted = (System.Windows.Media.Brush)FindResource("MutedTextBrush");
        if (VideoScope10sBtn is not null) VideoScope10sBtn.Foreground = _videoEnhanceScope == EnhanceScopeMode.Preview10s ? gold : muted;
        if (VideoScopeMarkedBtn is not null) VideoScopeMarkedBtn.Foreground = _videoEnhanceScope == EnhanceScopeMode.MarkedRange ? gold : muted;
        if (VideoScopeWholeBtn is not null) VideoScopeWholeBtn.Foreground = _videoEnhanceScope == EnhanceScopeMode.WholeVideo ? gold : muted;

        if (AudioScopeWholeBtn is not null) AudioScopeWholeBtn.Foreground = _audioEnhanceScope == EnhanceScopeMode.WholeVideo ? gold : muted;
        if (AudioScopeMarkedBtn is not null) AudioScopeMarkedBtn.Foreground = _audioEnhanceScope == EnhanceScopeMode.MarkedRange ? gold : muted;
        if (AudioScope10sBtn is not null) AudioScope10sBtn.Foreground = _audioEnhanceScope == EnhanceScopeMode.Preview10s ? gold : muted;

        if (SoundScopeWholeBtn is not null) SoundScopeWholeBtn.Foreground = _audioEnhanceScope == EnhanceScopeMode.WholeVideo ? gold : muted;
        if (SoundScopeMarkedBtn is not null) SoundScopeMarkedBtn.Foreground = _audioEnhanceScope == EnhanceScopeMode.MarkedRange ? gold : muted;
        if (SoundScope10sBtn is not null) SoundScope10sBtn.Foreground = _audioEnhanceScope == EnhanceScopeMode.Preview10s ? gold : muted;

        UpdateAutoRecommendPill();
        UpdateEnhStackButtonUi();
    }

    internal static string? BuildAutoRecommendMessage(int videoHeight)
    {
        if (videoHeight <= 0) return null;
        if (videoHeight <= 480)
        {
            return $"Tip ({videoHeight}p clip): Start with Quick Clean & Sharpen (2× · ~6s), or Rescue Blurry Video for heavy blur. Click Preview 1 Frame first.";
        }
        if (videoHeight <= 720)
        {
            return $"Tip ({videoHeight}p clip): Quick Clean & Sharpen (2×) or Grain Clean works great here. Test with Preview 1 Frame (~1s).";
        }
        return $"Tip ({videoHeight}p HD clip): Already sharp — try Grain Clean or Brighten Dark if needed.";
    }

    private void UpdateAutoRecommendPill()
    {
        if (EnhAutoRecommendBanner is null || EnhAutoRecommendText is null) return;
        int vh = _engine?.Read()?.VideoHeight ?? 0;
        string? msg = _ownedMediaPath is not null && !MediaRegistry.IsAudio(_ownedMediaPath)
            ? BuildAutoRecommendMessage(vh)
            : null;
        if (string.IsNullOrWhiteSpace(msg))
        {
            EnhAutoRecommendBanner.Visibility = Visibility.Collapsed;
        }
        else
        {
            EnhAutoRecommendText.Text = msg;
            EnhAutoRecommendBanner.Visibility = Visibility.Visible;
        }
    }

    private void VideoScope_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        if (tag == "marked" && _clipIn is null && _clipOut is null)
        {
            ShowToast("Set Start (I) or End (O) markers first to target a section.", null);
            return;
        }
        _videoEnhanceScope = tag switch
        {
            "marked" => EnhanceScopeMode.MarkedRange,
            "whole" => EnhanceScopeMode.WholeVideo,
            _ => EnhanceScopeMode.Preview10s
        };
        SyncEnhanceRangeUi();
    }

    private void AudioScope_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        if (tag == "marked" && _clipIn is null && _clipOut is null)
        {
            ShowToast("Set Start (I) or End (O) markers first to target a section.", null);
            return;
        }
        _audioEnhanceScope = tag switch
        {
            "marked" => EnhanceScopeMode.MarkedRange,
            "10s" => EnhanceScopeMode.Preview10s,
            _ => EnhanceScopeMode.WholeVideo
        };
        SyncEnhanceRangeUi();
    }

    private void ClipClearEnhance_Click(object sender, RoutedEventArgs e) => ClipClear();

    private void EnhTab_Changed(object sender, RoutedEventArgs e)
    {
        if (EnhClipPanel is null || EnhFramePanel is null) return;
        bool clip = EnhTabClip.IsChecked == true;
        bool fx = EnhTabFx?.IsChecked == true;
        EnhClipPanel.Visibility = clip ? Visibility.Visible : Visibility.Collapsed;
        if (EnhFxPanel is not null)
        {
            EnhFxPanel.Visibility = fx ? Visibility.Visible : Visibility.Collapsed;
        }
        EnhFramePanel.Visibility = (!clip && !fx) ? Visibility.Visible : Visibility.Collapsed;
        if (StudioRangeBar is not null)
        {
            StudioRangeBar.Visibility = (clip || fx) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private Button[] EnhButtons => [EnhVoicesButton, EnhLavaSrButton, EnhResembleButton, EnhMossFormerButton, EnhStemsButton, EnhCleanButton, EnhDeblurButton, EnhFacesButton, EnhColourButton, EnhCutoutButton];
    private System.Windows.Controls.CheckBox[] EnhStackChecks => [EnhStabilizeCheck, EnhDenoiseCheck, EnhDarkIrCheck, EnhFastSharperCheck, EnhSharperCheck, EnhSeedVr2Check, EnhCodeFormerCheck, EnhSmootherCheck, EnhCleanAudioCheck];
    private string? _enhStackResult;

    private void EnhStackCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (sender == EnhSeedVr2Check && EnhSeedVr2Check.IsChecked == true)
        {
            if (EnhSharperCheck is not null) EnhSharperCheck.IsChecked = false;
            if (EnhFastSharperCheck is not null) EnhFastSharperCheck.IsChecked = false;
            if (EnhDenoiseCheck is not null) EnhDenoiseCheck.IsChecked = false;
        }
        else if (sender == EnhSharperCheck && EnhSharperCheck.IsChecked == true)
        {
            if (EnhSeedVr2Check is not null) EnhSeedVr2Check.IsChecked = false;
            if (EnhFastSharperCheck is not null) EnhFastSharperCheck.IsChecked = false;
        }
        else if (sender == EnhFastSharperCheck && EnhFastSharperCheck.IsChecked == true)
        {
            if (EnhSeedVr2Check is not null) EnhSeedVr2Check.IsChecked = false;
            if (EnhSharperCheck is not null) EnhSharperCheck.IsChecked = false;
        }
        if (EnhCodeFormerFidelityBox is not null)
        {
            EnhCodeFormerFidelityBox.Visibility = EnhCodeFormerCheck?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
        _enhStackResult = null;
        if (_enhCancellation is null && EnhStatus is not null)
        {
            EnhStatus.Text = EnhSeedVr2Check?.IsChecked == true
                ? "Potato Rescue (SeedVR2 FP8) cleans grain natively without pre-blurring faces. Max 2 min — test a 10s preview first."
                : "One GPU job at a time.";
        }
        UpdateEnhStackButtonUi();
    }

    private void EnhCodeFormerFidelity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double w = Math.Round(e.NewValue, 2);
        EnhanceCopyService.CodeFormerFidelity = w;
        if (EnhCodeFormerFidelityText is not null)
        {
            string tag = w >= 0.70 ? "Strict" : (w >= 0.55 ? "Natural" : "Strong");
            EnhCodeFormerFidelityText.Text = $"{w:0.00} · {tag}";
        }
    }

    private void EnhSam2BlurStrength_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (EnhSam2BlurStrengthText is not null)
        {
            EnhSam2BlurStrengthText.Text = ((int)Math.Round(e.NewValue)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private void UpdateEnhStackButtonUi()
    {
        if (EnhRunStackButton is null || EnhRunStackButtonText is null)
        {
            return;
        }
        bool hasFastPreviewTool =
            EnhDenoiseCheck?.IsChecked == true ||
            EnhDarkIrCheck?.IsChecked == true ||
            EnhFastSharperCheck?.IsChecked == true ||
            EnhSharperCheck?.IsChecked == true ||
            EnhCodeFormerCheck?.IsChecked == true;
        if (EnhPreviewFrameBtn is not null)
        {
            EnhPreviewFrameBtn.IsEnabled = _enhCancellation is null && hasFastPreviewTool;
        }
        if (_enhCancellation is not null && _enhActiveTool is null)
        {
            EnhRunStackButtonText.Text = "Cancel";
            EnhRunStackButton.IsEnabled = true;
            return;
        }
        if (_enhStackResult is { } ready && File.Exists(ready))
        {
            EnhRunStackButtonText.Text = "Watch enhanced copy";
            EnhRunStackButton.IsEnabled = true;
            return;
        }
        int count = EnhStackChecks.Count(c => c?.IsChecked == true);
        if (count == 0)
        {
            EnhRunStackButtonText.Text = "Pick 1 or more fixes above";
            EnhRunStackButton.IsEnabled = false;
            return;
        }
        string scopeWord = _videoEnhanceScope switch
        {
            EnhanceScopeMode.WholeVideo => "whole video",
            EnhanceScopeMode.MarkedRange => "marked section",
            _ => "10s preview"
        };
        EnhRunStackButtonText.Text = count == 1
            ? $"Run 1 fix on {scopeWord}"
            : $"Run {count} fixes in tandem on {scopeWord}";
        EnhRunStackButton.IsEnabled = _enhCancellation is null;
    }

    private async void EnhPreviewFrame_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready || MediaRegistry.IsAudio(media))
        {
            EnhStatus.Text = "Play a video first.";
            return;
        }
        string? prevBusy = null;
        if (_enhCancellation is not null || !TryBeginGpuWorkflow("Preview 1 Frame", out prevBusy))
        {
            EnhStatus.Text = prevBusy ?? "Another GPU job is already running.";
            return;
        }

        List<string> selected = EnhStackChecks
            .Where(c => c?.IsChecked == true && c.Tag is string)
            .Select(c => (string)c.Tag)
            .ToList();
        double posSec = Math.Max(0, (_engine?.Read()?.PositionMilliseconds ?? 0) / 1000.0);

        using CancellationTokenSource cancellation = new();
        _enhCancellation = cancellation;
        foreach (Button b in EnhButtons) b.IsEnabled = false;
        foreach (System.Windows.Controls.CheckBox cb in EnhStackChecks) cb.IsEnabled = false;
        if (EnhPreviewFrameBtn is not null) EnhPreviewFrameBtn.IsEnabled = false;
        if (EnhRunStackButton is not null) EnhRunStackButton.IsEnabled = false;
        EnhProgress.IsIndeterminate = true;
        EnhProgress.Visibility = Visibility.Visible;
        EnhStatus.Text = "Testing current frame (~1–2s)…";

        string? previewDir = null;
        bool runClip = false;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready)
            {
                EnhStatus.Text = "FFmpeg is not ready on this PC.";
                return;
            }
            (string beforePng, string afterPng, string summary) = await EnhanceCopyService.CreateFramePreviewAsync(
                selected, media, posSec, ffmpeg,
                msg => Dispatcher.BeginInvoke(() => EnhStatus.Text = msg),
                cancellation.Token);
            previewDir = Path.GetDirectoryName(beforePng);
            EnhStatus.Text = $"Preview ready ({summary}).";
            FramePreviewWindow dlg = new(beforePng, afterPng, summary) { Owner = this };
            dlg.ShowDialog();
            runClip = dlg.RunClipRequested;
        }
        catch (OperationCanceledException)
        {
            EnhStatus.Text = "Preview cancelled.";
        }
        catch (Exception ex)
        {
            EnhStatus.Text = $"Preview failed: {ex.Message}";
        }
        finally
        {
            _enhCancellation = null;
            EndGpuWorkflow("Preview 1 Frame");
            EnhProgress.Visibility = Visibility.Collapsed;
            ResetEnhButtons();
            if (!string.IsNullOrWhiteSpace(previewDir) && Directory.Exists(previewDir))
            {
                try { Directory.Delete(previewDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        if (runClip && EnhRunStackButton is not null)
        {
            EnhRunStack_Click(EnhRunStackButton, new RoutedEventArgs());
        }
    }

    private async void EnhRunStack_Click(object sender, RoutedEventArgs e)
    {
        if (_enhCancellation is not null)
        {
            if (_enhActiveTool is null)
            {
                _enhCancellation.Cancel();
            }
            return;
        }

        if (_enhStackResult is { } ready && File.Exists(ready))
        {
            _enhStackResult = null;
            UpdateEnhStackButtonUi();
            await LaunchMediaAsync(ready, null, null);
            return;
        }

        List<string> selected = _forcedStackIds ?? EnhStackChecks
            .Where(c => c?.IsChecked == true && c.Tag is string)
            .Select(c => (string)c.Tag)
            .ToList();
        _forcedStackIds = null;
        if (selected.Count == 0)
        {
            UpdateEnhStackButtonUi();
            return;
        }

        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready || MediaRegistry.IsAudio(media))
        {
            EnhStatus.Text = "Play a video first.";
            ActionStatusText.Text = "Play a video first.";
            return;
        }
        bool useCloud = CloudGpuService.IsCloudEnabledAndReady() && selected.Any(id => id is "sharper" or "smoother" or "darkir");
        bool allCloud = useCloud && selected.All(CloudGpuService.IsSupportedTool);
        foreach (string id in selected)
        {
            if (id == "darkir")
            {
                if (!useCloud && !DarkIrCopyService.FindRuntime().Ready)
                {
                    EnhStatus.Text = "The DarkIR model is not on this PC yet.";
                    return;
                }
            }
            else if (EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == id) is { } t)
            {
                bool cloudForTool = useCloud && id is "sharper" or "smoother";
                if (!cloudForTool && EnhanceCopyService.WhyNot(t) is { } missing)
                {
                    EnhStatus.Text = missing;
                    ActionStatusText.Text = missing;
                    return;
                }
            }
        }
        bool holdsLocalGpuLock = !allCloud;
        if (holdsLocalGpuLock && !TryBeginGpuWorkflow("Studio AI Pipeline", out string? busyReason))
        {
            EnhStatus.Text = busyReason!;
            ActionStatusText.Text = EnhStatus.Text;
            return;
        }

        (double start, double durationSec) = ResolveScopeRange(_videoEnhanceScope);
        bool isWholeVideo = _videoEnhanceScope == EnhanceScopeMode.WholeVideo;
        using CancellationTokenSource cancellation = new();
        _enhCancellation = cancellation;
        _enhActiveTool = null;
        _enhResult = null;
        _enhStackResult = null;
        foreach (Button b in EnhButtons) b.IsEnabled = false;
        foreach (System.Windows.Controls.CheckBox cb in EnhStackChecks) cb.IsEnabled = false;
        EnhRunStackButtonText.Text = "Cancel";
        EnhRunStackButton.IsEnabled = true;
        EnhProgress.IsIndeterminate = true;
        EnhProgress.Value = 0;
        EnhProgress.Visibility = Visibility.Visible;
        EnhStatus.Text = selected.Count == 1 ? "Starting…" : $"Starting {selected.Count}-tool tandem pipeline…";

        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready)
            {
                EnhStatus.Text = "The video tools (ffmpeg) are not set up on this PC yet.";
                ActionStatusText.Text = "The video tools (ffmpeg) are not set up on this PC yet.";
                return;
            }

            bool deflicker = EnhDeflickerCheck?.IsChecked == true;
            bool deinterlace = EnhDeinterlaceCheck?.IsChecked == true;
            bool ivtc = EnhIvtcCheck?.IsChecked == true;
            string builtFilter = ColorCastAnalyzer.BuildFfmpegFilter(
                EnhIncludeLookCheck?.IsChecked == true ? CurrentLook : PictureLook.Neutral,
                EnhIncludeLookCheck?.IsChecked == true ? _activeLutPath : null,
                _activeLutStrength,
                deflicker: deflicker,
                deinterlace: deinterlace,
                ivtc: ivtc);
            string? lookVf = builtFilter != "null" ? builtFilter : null;
            string result = await EnhanceCopyService.CreatePipelineAsync(
                selected, media, start, durationSec, isWholeVideo, ffmpeg,
                message => Dispatcher.BeginInvoke(() => EnhStatus.Text = message),
                cancellation.Token, useCloudGpu: useCloud, lookFilter: lookVf);
            _enhStackResult = result;
            RememberCopy(result, selected.Count == 1 ? selected[0] : $"{selected.Count}× Tandem AI");
            EnhStatus.Text = $"Ready: {Path.GetFileName(result)}. Your original is untouched.";
            if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                OfferWatchCompare(result, isWholeVideo);
            }
        }
        catch (OperationCanceledException)
        {
            EnhStatus.Text = "Cancelled. Nothing changed.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or TimeoutException or
            System.ComponentModel.Win32Exception)
        {
            EnhStatus.Text = $"It could not finish: {exception.Message}";
        }
        finally
        {
            _enhCancellation = null;
            if (holdsLocalGpuLock)
            {
                EndGpuWorkflow("Studio AI Pipeline");
            }
            EnhProgress.Visibility = Visibility.Collapsed;
            ResetEnhButtons();
            UpdateEnhStackButtonUi();
        }
    }

    private async void FrameCopyText_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open a video first.", null);
            return;
        }

        string tempFrame = Path.Combine(Path.GetTempPath(), $"lowbeam_ocr_{Guid.NewGuid():N}.png");
        FrameCopyTextBtn.IsEnabled = false;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready)
            {
                ShowToast("FFmpeg is not ready on this PC.", null);
                return;
            }
            double posSec = Math.Max(0, (_engine?.Read()?.PositionMilliseconds ?? 0) / 1000.0);
            System.Diagnostics.ProcessStartInfo psi = new()
            {
                FileName = ffmpeg.FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(posSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(media);
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add(tempFrame);
            using (System.Diagnostics.Process? p = System.Diagnostics.Process.Start(psi))
            {
                if (p is not null)
                {
                    await p.WaitForExitAsync();
                }
            }
            if (!File.Exists(tempFrame))
            {
                ShowToast("Could not grab the current frame.", null);
                return;
            }

            OcrResult res = await OcrService.RecognizeAsync(tempFrame);
            if (string.IsNullOrWhiteSpace(res.Text))
            {
                ShowToast("No text found in this frame.", null);
                return;
            }
            Clipboard.SetText(res.Text);
            ShowToast($"Copied {res.Text.Length} chars ({res.Lines.Count} lines) from frame.", null);
        }
        catch (Exception ex)
        {
            ShowToast($"Frame OCR failed: {ex.Message}", null);
        }
        finally
        {
            FrameCopyTextBtn.IsEnabled = true;
            try { if (File.Exists(tempFrame)) File.Delete(tempFrame); } catch (IOException) { }
        }
    }

    private EnhanceTool? ToolFor(Button button) =>
        EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == (button.Tag as string));

    private void ResetEnhButtons()
    {
        foreach (Button b in EnhButtons)
        {
            EnhanceTool? tool = ToolFor(b);
            b.Content = new TextBlock
            {
                Text = tool?.Label ?? string.Empty,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            b.IsEnabled = tool is not null && EnhanceCopyService.WhyNot(tool) is null;
            if (tool is not null && EnhanceCopyService.WhyNot(tool) is { } why)
            {
                b.ToolTip = why;
            }
        }
        foreach (System.Windows.Controls.CheckBox cb in EnhStackChecks)
        {
            if (cb is null) continue;
            string? tag = cb.Tag as string;
            if (tag == "darkir")
            {
                cb.IsEnabled = true;
                continue;
            }
            EnhanceTool? stackTool = tag is not null ? EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == tag) : null;
            string? missing = stackTool is not null ? EnhanceCopyService.WhyNot(stackTool) : null;
            cb.IsEnabled = missing is null;
            if (missing is not null)
            {
                cb.IsChecked = false;
                cb.ToolTip = missing;
            }
        }
        UpdateEnhStackButtonUi();
    }

    private async void Enh_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ToolFor(button) is not { } tool)
        {
            return;
        }

        if (_enhCancellation is not null)
        {
            // While a job runs, the active tool's button becomes Cancel; other buttons do nothing.
            if (_enhActiveTool == tool)
            {
                _enhCancellation.Cancel();
            }

            return;
        }

        if (_enhResult is { } ready && _enhActiveTool == tool && File.Exists(ready))
        {
            string path = ready;
            _enhResult = null;
            _enhActiveTool = null;
            ResetEnhButtons();
            await LaunchMediaAsync(path, null, null);
            return;
        }

        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready)
        {
            EnhStatus.Text = "Play a video first."; _musicOffAuto = false; ActionStatusText.Text = "Play a video first.";
            return;
        }

        bool useCloud = CloudGpuService.IsCloudEnabledAndReady() && tool.Id is "sharper" or "smoother";
        if (!useCloud && EnhanceCopyService.WhyNot(tool) is { } missing)
        {
            EnhStatus.Text = missing; _musicOffAuto = false; ActionStatusText.Text = missing;
            return;
        }
        if (!useCloud && !TryBeginGpuWorkflow(tool.Label, out string? busyReason))
        {
            EnhStatus.Text = busyReason!; _musicOffAuto = false; ActionStatusText.Text = busyReason!;
            return;
        }

        bool isAudioTool = tool.Id is "voices" or "lavasr" or "resemble" or "mossformer" or "stems";
        (double start, double durationSec) = ResolveScopeRange(isAudioTool ? _audioEnhanceScope : _videoEnhanceScope);
        using CancellationTokenSource cancellation = new();
        _enhCancellation = cancellation;
        _enhActiveTool = tool;
        _enhResult = null;
        foreach (Button b in EnhButtons)
        {
            b.IsEnabled = b == button;
        }
        foreach (System.Windows.Controls.CheckBox cb in EnhStackChecks)
        {
            cb.IsEnabled = false;
        }
        if (EnhRunStackButton is not null)
        {
            EnhRunStackButton.IsEnabled = false;
        }

        button.Content = "Cancel";
        EnhProgress.IsIndeterminate = true;
        EnhProgress.Value = 0;
        EnhProgress.Visibility = Visibility.Visible;
        if (AudioEnhProgress is not null && isAudioTool)
        {
            AudioEnhProgress.IsIndeterminate = true;
            AudioEnhProgress.Value = 0;
            AudioEnhProgress.Visibility = Visibility.Visible;
        }
        EnhStatus.Text = "Starting…";
        if (AudioEnhStatus is not null && isAudioTool) AudioEnhStatus.Text = "Starting…";

        string? readyButtonLabel = null;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready)
            {
                EnhStatus.Text = "The video tools (ffmpeg) are not set up on this PC yet."; _musicOffAuto = false; ActionStatusText.Text = "The video tools (ffmpeg) are not set up on this PC yet.";
                _enhActiveTool = null;
                return;
            }
            // Run on a worker thread so folder cleanup and process waits never freeze the window.
            string result = await Task.Run(() => EnhanceCopyService.CreateAsync(
                tool, media, start, durationSec, ffmpeg,
                text => Dispatcher.BeginInvoke(() =>
                {
                    EnhStatus.Text = text;
                    if (AudioEnhStatus is not null && isAudioTool) AudioEnhStatus.Text = text;
                }), cancellation.Token, useCloudGpu: useCloud));
            _enhResult = result;
            RememberCopy(result, tool.Label);
            string readyMsg = $"Ready: {Path.GetFileName(result)}. Your original is untouched.";
            EnhStatus.Text = readyMsg;
            if (AudioEnhStatus is not null && isAudioTool) AudioEnhStatus.Text = readyMsg;
            if (tool.Id == "stems" && _musicOffAuto)
            {
                _musicOffAuto = false;
                _enhResult = null;
                _enhActiveTool = null;
                await LaunchMediaAsync(result, null, null);
                ActionStatusText.Text = "Music off: playing the voices-only copy";
                return;
            }

            readyButtonLabel = result.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "Open the new picture" : "Watch the new copy";
        }
        catch (OperationCanceledException)
        {
            EnhStatus.Text = "Cancelled. Nothing changed.";
            if (AudioEnhStatus is not null && isAudioTool) AudioEnhStatus.Text = "Cancelled. Nothing changed.";
            _enhActiveTool = null;
            _musicOffAuto = false;
        }
        catch (Exception exception)
        {
            EnhStatus.Text = $"It could not finish: {exception.Message}";
            if (AudioEnhStatus is not null && isAudioTool) AudioEnhStatus.Text = $"It could not finish: {exception.Message}";
            _enhActiveTool = null;
        }
        finally
        {
            _enhCancellation = null;
            if (!useCloud)
            {
                EndGpuWorkflow(tool.Label);
            }
            EnhProgress.Visibility = Visibility.Collapsed;
            if (AudioEnhProgress is not null) AudioEnhProgress.Visibility = Visibility.Collapsed;
            ResetEnhButtons();
            if (readyButtonLabel is not null)
            {
                button.Content = readyButtonLabel;
            }
        }
    }

    private CancellationTokenSource? _propainterCts;

    private async void EnhProPainter_Click(object sender, RoutedEventArgs e)
    {
        if (_propainterCts is not null)
        {
            _propainterCts.Cancel();
            EnhStatus.Text = "Cancelling ProPainter…";
            return;
        }
        if (_propainterResult is { } ppReady && File.Exists(ppReady))
        {
            _propainterResult = null;
            EnhProPainterButton.Content = new TextBlock { Text = "Erase Moving Object (ProPainter)", TextTrimming = TextTrimming.CharacterEllipsis };
            await LaunchMediaAsync(ppReady, null, null);
            return;
        }
        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready || MediaRegistry.IsAudio(media))
        {
            EnhStatus.Text = "Play a video first.";
            return;
        }
        bool useCloud = CloudGpuService.IsCloudEnabledAndReady();
        string? ppBusy = null;
        if (_enhCancellation is not null || (!useCloud && !TryBeginGpuWorkflow("ProPainter Erase", out ppBusy)))
        {
            EnhStatus.Text = ppBusy ?? "Another GPU job is already running. One graphics-card job at a time.";
            return;
        }

        if (!useCloud)
        {
            string compProPainter = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "ProPainter", "inference_propainter.py");
            string legacyProPainter = Path.Combine(LowbeamPaths.ToolsRoot, "propainter", "inference_propainter.py");
            if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.ProPainterScript) ||
                (!File.Exists(compProPainter) && !File.Exists(legacyProPainter)))
            {
                EndGpuWorkflow("ProPainter Erase");
                string msg = "ProPainter local erasure weights/environment are not installed on this PC (enable Cloud GPU in Settings or install tools/propainter).";
                EnhStatus.Text = msg;
                ShowToast(msg, null);
                return;
            }
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            if (!useCloud) EndGpuWorkflow("ProPainter Erase");
            EnhStatus.Text = "FFmpeg is not ready on this PC.";
            return;
        }

        var (startSec, ppDuration) = ResolveScopeRange(_videoEnhanceScope);
        if (ppDuration > 60.0)
        {
            EnhStatus.Text = "Object eraser processes up to 60 seconds per clip — using the first 60s.";
        }
        ppDuration = Math.Clamp(ppDuration, 1.0, 60.0);
        string framePath = Path.Combine(Path.GetTempPath(), $"lowbeam_pp_frame_{Guid.NewGuid():N}.png");
        string? maskPath = null;
        try
        {
            System.Diagnostics.ProcessStartInfo grabPsi = new()
            {
                FileName = ffmpeg.FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            grabPsi.ArgumentList.Add("-hide_banner");
            grabPsi.ArgumentList.Add("-loglevel");
            grabPsi.ArgumentList.Add("error");
            grabPsi.ArgumentList.Add("-y");
            grabPsi.ArgumentList.Add("-ss");
            grabPsi.ArgumentList.Add(startSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            grabPsi.ArgumentList.Add("-i");
            grabPsi.ArgumentList.Add(media);
            grabPsi.ArgumentList.Add("-frames:v");
            grabPsi.ArgumentList.Add("1");
            grabPsi.ArgumentList.Add(framePath);
            using (System.Diagnostics.Process? p = System.Diagnostics.Process.Start(grabPsi))
            {
                if (p is not null)
                {
                    await p.WaitForExitAsync();
                }
            }

            if (!File.Exists(framePath))
            {
                EnhStatus.Text = "Could not grab a frame from this video.";
                return;
            }

            string sam2ModelDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "SAM2", "sam2.1-hiera-tiny");
            bool sam2Ready = File.Exists(LowbeamPaths.Sam2TrackScript) && Directory.Exists(sam2ModelDir);
            VideoMaskWindow dlg = new(framePath, sam2Ready && !useCloud) { Owner = this };
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.MaskOutputPath) || !File.Exists(dlg.MaskOutputPath))
            {
                return;
            }
            maskPath = dlg.MaskOutputPath;
            bool trackMoving = dlg.TrackMovingObject && sam2Ready && !useCloud;

            string dir = Path.GetDirectoryName(media) ?? string.Empty;
            string stem = Path.GetFileNameWithoutExtension(media);
            string outPath = Path.Combine(dir, $"{stem} (erased).mp4");
            for (int n = 2; File.Exists(outPath); n++)
            {
                outPath = Path.Combine(dir, $"{stem} (erased {n}).mp4");
            }

            using CancellationTokenSource ppCts = new();
            _propainterCts = ppCts;
            EnhProPainterButton.Content = "Cancel Erase";
            EnhProPainterButton.IsEnabled = true;
            EnhProgress.IsIndeterminate = true;
            EnhProgress.Value = 0;
            EnhProgress.Visibility = Visibility.Visible;
            EnhStatus.Text = useCloud
                ? "Uploading clip + mask to Colab Cloud GPU (0 MB local VRAM)…"
                : trackMoving
                    ? "SAM 2.1 tracking moving object + ProPainter erasing on GPU…"
                    : "ProPainter erasing object on GPU…";

            if (useCloud)
            {
                outPath = await CloudGpuService.RunCloudVideoJobAsync(
                    "propainter",
                    "Erase object in video (ProPainter)",
                    media,
                    startSec,
                    ppDuration,
                    outPath,
                    maskPath,
                    ffmpeg,
                    text => Dispatcher.BeginInvoke(() => EnhStatus.Text = text),
                    ppCts.Token);
            }
            else
            {
                await GpuJobCoordinator.Shared.EnqueueAsync(
                    "Erase object in video (ProPainter)",
                    Path.GetFileName(media),
                    async (ctx, ct) =>
                    {
                        ctx.ReportProgress(10, "Starting ProPainter…");
                        System.Diagnostics.ProcessStartInfo psi = new()
                        {
                            FileName = LowbeamPaths.VisionPython,
                            WorkingDirectory = LowbeamPaths.PythonScriptsDir,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        };
                        List<string> ppArgs =
                        [
                            LowbeamPaths.ProPainterScript,
                            "--input", media,
                            "--mask", maskPath,
                            "--output", outPath,
                            "--start", startSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "--duration", ppDuration.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                        ];
                        if (trackMoving)
                        {
                            ppArgs.Add("--track-moving");
                        }
                        foreach (string a in ppArgs)
                        {
                            psi.ArgumentList.Add(a);
                        }

                        using System.Diagnostics.Process proc = new() { StartInfo = psi };
                        if (!proc.Start())
                        {
                            throw new InvalidOperationException("Could not start ProPainter worker.");
                        }
                        ctx.TrackProcess(proc);
                        using CancellationTokenRegistration reg = ct.Register(() =>
                        {
                            try { if (!proc.HasExited) proc.Kill(true); } catch { }
                        });
                        Task<string> errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                        while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                        {
                            if (line.StartsWith("PROGRESS ", StringComparison.Ordinal))
                            {
                                string rest = line[9..].Trim();
                                int sp = rest.IndexOf(' ');
                                string numPart = sp > 0 ? rest[..sp] : rest;
                                string detail = sp > 0 ? rest[(sp + 1)..].Trim() : "ProPainter inpainting…";
                                if (double.TryParse(numPart, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pct))
                                {
                                    ctx.ReportProgress(pct, detail);
                                    _ = Dispatcher.BeginInvoke(() => EnhStatus.Text = $"{Math.Round(pct):0}% · {detail}");
                                }
                            }
                        }
                        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                        string err = await errTask.ConfigureAwait(false);
                        ctx.UntrackProcess(proc);
                        if (proc.ExitCode != 0 || !File.Exists(outPath))
                        {
                            throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "ProPainter failed." : err.Trim());
                        }
                        ctx.ReportProgress(100, "Done");
                        return outPath;
                    },
                    ppCts.Token);
            }

            RememberCopy(outPath, "Erased object (ProPainter)");
            RefreshRecentCopies();
            _propainterResult = outPath;
            EnhProPainterButton.Content = "Watch the new copy";
            EnhStatus.Text = $"Ready: {Path.GetFileName(outPath)}. Original untouched.";
            ShowToast($"Erased object: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException)
        {
            EnhProPainterButton.Content = new TextBlock { Text = "Erase Moving Object (ProPainter)", TextTrimming = TextTrimming.CharacterEllipsis };
            EnhStatus.Text = "ProPainter cancelled.";
        }
        catch (Exception ex)
        {
            EnhProPainterButton.Content = new TextBlock { Text = "Erase Moving Object (ProPainter)", TextTrimming = TextTrimming.CharacterEllipsis };
            EnhStatus.Text = $"ProPainter failed: {ex.Message}";
        }
        finally
        {
            _propainterCts = null;
            if (!useCloud)
            {
                EndGpuWorkflow("ProPainter Erase");
            }
            EnhProPainterButton.IsEnabled = true;
            EnhProgress.Visibility = Visibility.Collapsed;
            try { if (File.Exists(framePath)) File.Delete(framePath); } catch (IOException) { }
            try { if (maskPath is not null && File.Exists(maskPath)) File.Delete(maskPath); } catch (IOException) { }
        }
    }

    private async void OpenVideoRepair_Click(object sender, RoutedEventArgs e)
    {
        VideoRepairWindow dlg = new(_ownedMediaPath) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.RepairedOutputPath) && File.Exists(dlg.RepairedOutputPath))
        {
            ShowToast($"Repaired copy saved: {Path.GetFileName(dlg.RepairedOutputPath)}", dlg.RepairedOutputPath);
            await LaunchMediaAsync(dlg.RepairedOutputPath, null, null);
        }
    }

    private CancellationTokenSource? _studioFxCts;
    private string? _studioFxActiveId;
    private bool _studioFxPreparing;

    private void SetStudioFxButtonsState(string? activeId)
    {
        bool idle = activeId is null;
        if (EnhSam2BlurBtn is not null) EnhSam2BlurBtn.IsEnabled = idle || activeId == "blur";
        if (EnhMatAnyoneBtn is not null) EnhMatAnyoneBtn.IsEnabled = idle || activeId == "matanyone";
        if (EnhDepthBokehBtn is not null) EnhDepthBokehBtn.IsEnabled = idle || activeId == "depth";
        if (EnhSam2ReframeBtn is not null) EnhSam2ReframeBtn.IsEnabled = idle || activeId == "reframe";
        if (EnhProPainterButton is not null) EnhProPainterButton.IsEnabled = idle;
    }

    private async Task<string?> GrabFrameAndPaintMaskAsync(
        string media, double startSec, FfmpegRuntimeValidation ffmpeg,
        string windowTitle, string heading, string subheading, string applyLabel)
    {
        string framePath = Path.Combine(Path.GetTempPath(), $"lowbeam_fx_frame_{Guid.NewGuid():N}.png");
        try
        {
            System.Diagnostics.ProcessStartInfo grabPsi = new()
            {
                FileName = ffmpeg.FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            grabPsi.ArgumentList.Add("-hide_banner");
            grabPsi.ArgumentList.Add("-loglevel");
            grabPsi.ArgumentList.Add("error");
            grabPsi.ArgumentList.Add("-y");
            grabPsi.ArgumentList.Add("-ss");
            grabPsi.ArgumentList.Add(startSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            grabPsi.ArgumentList.Add("-i");
            grabPsi.ArgumentList.Add(media);
            grabPsi.ArgumentList.Add("-frames:v");
            grabPsi.ArgumentList.Add("1");
            grabPsi.ArgumentList.Add(framePath);
            using (System.Diagnostics.Process? p = System.Diagnostics.Process.Start(grabPsi))
            {
                if (p is not null) await p.WaitForExitAsync();
            }
            if (!File.Exists(framePath))
            {
                EnhStatus.Text = "Could not grab a frame from this video.";
                return null;
            }
            VideoMaskWindow dlg = new(
                framePath,
                sam2Available: true,
                windowTitle: windowTitle,
                heading: heading,
                subheading: subheading,
                applyLabel: applyLabel,
                showTrackToggle: false)
            { Owner = this };
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.MaskOutputPath) || !File.Exists(dlg.MaskOutputPath))
            {
                return null;
            }
            return dlg.MaskOutputPath;
        }
        finally
        {
            try { if (File.Exists(framePath)) File.Delete(framePath); } catch (IOException) { }
        }
    }

    private async void EnhSam2Blur_Click(object sender, RoutedEventArgs e)
    {
        if (_studioFxCts is not null && _studioFxActiveId == "blur")
        {
            _studioFxCts.Cancel();
            EnhStatus.Text = "Cancelling tracking blur…";
            return;
        }
        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready || MediaRegistry.IsAudio(media))
        {
            EnhStatus.Text = "Play a video first.";
            return;
        }
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.Sam2FxScript) || EnhanceCopyService.FindSam2ModelDir() is null)
        {
            EnhStatus.Text = "SAM 2.1 tracking model is not installed in Components\\Models\\SAM2.";
            ShowToast(EnhStatus.Text, null);
            return;
        }
        string? busyReason = null;
        if (_studioFxCts is not null || _studioFxPreparing || _enhCancellation is not null || !TryBeginGpuWorkflow("SAM 2.1 Blur / Pixelate", out busyReason))
        {
            EnhStatus.Text = busyReason ?? "Another GPU job is already running. One graphics-card job at a time.";
            return;
        }
        _studioFxPreparing = true;
        SetStudioFxButtonsState("blur");
        string? maskPath = null;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready) { EnhStatus.Text = "FFmpeg is not ready on this PC."; return; }

            var (startSec, durSec) = ResolveScopeRange(_videoEnhanceScope);
            bool isWhole = _videoEnhanceScope == EnhanceScopeMode.WholeVideo;
            string mode = (EnhSam2BlurModeCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "blur";
            int strength = (int)Math.Round(EnhSam2BlurStrengthSlider?.Value ?? 28);
            maskPath = await GrabFrameAndPaintMaskAsync(
                media, startSec, ffmpeg,
                mode == "pixelate" ? "Paint Face or Object to Pixelate (SAM 2.1)" : "Paint Face or Object to Blur (SAM 2.1)",
                mode == "pixelate" ? "Paint over the face, plate, or object to pixelate" : "Paint over the face, plate, or object to blur",
                "SAM 2.1 tracks the painted subject smoothly from frame to frame (~390 MB VRAM). Original stays untouched.",
                mode == "pixelate" ? "Pixelate Tracked Object" : "Blur Tracked Object");
            if (maskPath is null) return;

            using CancellationTokenSource cts = new();
            _studioFxCts = cts;
            _studioFxActiveId = "blur";
            _studioFxPreparing = false;
            EnhSam2BlurBtn.Content = "Cancel Blur / Pixelate";
            EnhProgress.IsIndeterminate = true;
            EnhProgress.Value = 0;
            EnhProgress.Visibility = Visibility.Visible;
            string outPath = await EnhanceCopyService.RunSam2FxAsync(
                media, maskPath, mode, strength, startSec, durSec,
                msg => Dispatcher.BeginInvoke(() => EnhStatus.Text = msg),
                cts.Token);
            RememberCopy(outPath, mode == "pixelate" ? "Pixelated object (SAM 2.1)" : "Blurred object (SAM 2.1)");
            RefreshRecentCopies();
            if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                OfferWatchCompare(outPath, isWhole);
            }
            EnhStatus.Text = $"Ready: {Path.GetFileName(outPath)}. Original untouched.";
            ShowToast($"Saved: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException) { EnhStatus.Text = "Blur / Pixelate cancelled."; }
        catch (Exception ex) { EnhStatus.Text = $"Blur / Pixelate failed: {ex.Message}"; }
        finally
        {
            _studioFxPreparing = false;
            _studioFxCts = null;
            _studioFxActiveId = null;
            EndGpuWorkflow("SAM 2.1 Blur / Pixelate");
            EnhSam2BlurBtn.Content = "Paint & Blur / Pixelate Object";
            SetStudioFxButtonsState(null);
            EnhProgress.Visibility = Visibility.Collapsed;
            try { if (maskPath is not null && File.Exists(maskPath)) File.Delete(maskPath); } catch (IOException) { }
        }
    }

    private async void EnhMatAnyone_Click(object sender, RoutedEventArgs e)
    {
        if (_studioFxCts is not null && _studioFxActiveId == "matanyone")
        {
            _studioFxCts.Cancel();
            EnhStatus.Text = "Cancelling person cutout…";
            return;
        }
        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready || MediaRegistry.IsAudio(media))
        {
            EnhStatus.Text = "Play a video first.";
            return;
        }
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.MatAnyoneCutoutScript) ||
            EnhanceCopyService.FindMatAnyone2Dir() is null || EnhanceCopyService.FindSam2ModelDir() is null)
        {
            EnhStatus.Text = "MatAnyone 2 or SAM 2.1 weights are not installed in Components\\Models.";
            ShowToast(EnhStatus.Text, null);
            return;
        }
        string? busyReason = null;
        if (_studioFxCts is not null || _studioFxPreparing || _enhCancellation is not null || !TryBeginGpuWorkflow("MatAnyone 2 Cutout", out busyReason))
        {
            EnhStatus.Text = busyReason ?? "Another GPU job is already running. One graphics-card job at a time.";
            return;
        }
        _studioFxPreparing = true;
        SetStudioFxButtonsState("matanyone");
        string? maskPath = null;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready) { EnhStatus.Text = "FFmpeg is not ready on this PC."; return; }

            var (startSec, durSec) = ResolveScopeRange(_videoEnhanceScope);
            bool isWhole = _videoEnhanceScope == EnhanceScopeMode.WholeVideo;
            string bgMode = (EnhMatAnyoneBgCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "green";
            maskPath = await GrabFrameAndPaintMaskAsync(
                media, startSec, ffmpeg,
                "Paint Person to Cut Out (MatAnyone 2)",
                "Roughly paint over the person you want to cut out",
                "SAM 2.1 snaps your stroke to the person and MatAnyone 2 preserves fine hair strands (~470 MB VRAM).",
                "Cut Out Person");
            if (maskPath is null) return;

            using CancellationTokenSource cts = new();
            _studioFxCts = cts;
            _studioFxActiveId = "matanyone";
            _studioFxPreparing = false;
            EnhMatAnyoneBtn.Content = "Cancel Cutout";
            EnhProgress.IsIndeterminate = true;
            EnhProgress.Value = 0;
            EnhProgress.Visibility = Visibility.Visible;
            string outPath = await EnhanceCopyService.RunMatAnyoneCutoutAsync(
                media, maskPath, bgMode, startSec, durSec,
                msg => Dispatcher.BeginInvoke(() => EnhStatus.Text = msg),
                cts.Token);
            RememberCopy(outPath, "MatAnyone 2 person cutout");
            RefreshRecentCopies();
            if (bgMode != "alpha" && string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                OfferWatchCompare(outPath, isWhole);
            }
            EnhStatus.Text = $"Ready: {Path.GetFileName(outPath)}. Original untouched.";
            ShowToast($"Saved cutout: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException) { EnhStatus.Text = "Person cutout cancelled."; }
        catch (Exception ex) { EnhStatus.Text = $"Person cutout failed: {ex.Message}"; }
        finally
        {
            _studioFxPreparing = false;
            _studioFxCts = null;
            _studioFxActiveId = null;
            EndGpuWorkflow("MatAnyone 2 Cutout");
            EnhMatAnyoneBtn.Content = "Paint Person & Cut Out";
            SetStudioFxButtonsState(null);
            EnhProgress.Visibility = Visibility.Collapsed;
            try { if (maskPath is not null && File.Exists(maskPath)) File.Delete(maskPath); } catch (IOException) { }
        }
    }

    private async void EnhDepthBokeh_Click(object sender, RoutedEventArgs e)
    {
        if (_studioFxCts is not null && _studioFxActiveId == "depth")
        {
            _studioFxCts.Cancel();
            EnhStatus.Text = "Cancelling portrait blur…";
            return;
        }
        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready || MediaRegistry.IsAudio(media))
        {
            EnhStatus.Text = "Play a video first.";
            return;
        }
        if (EnhanceCopyService.FindDepthV2ModelDir() is null || !File.Exists(LowbeamPaths.DepthBokehScript))
        {
            EnhStatus.Text = "Depth-Anything-V2 model is not installed in Components\\Models\\DepthV2.";
            ShowToast(EnhStatus.Text, null);
            return;
        }
        string? busyReason = null;
        if (_studioFxCts is not null || _studioFxPreparing || _enhCancellation is not null || !TryBeginGpuWorkflow("Cinematic Portrait Blur", out busyReason))
        {
            EnhStatus.Text = busyReason ?? "Another GPU job is already running. One graphics-card job at a time.";
            return;
        }
        _studioFxPreparing = true;
        SetStudioFxButtonsState("depth");
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready) { EnhStatus.Text = "FFmpeg is not ready on this PC."; return; }

            var (startSec, durSec) = ResolveScopeRange(_videoEnhanceScope);
            bool isWhole = _videoEnhanceScope == EnhanceScopeMode.WholeVideo;
            EnhanceCopyService.DepthBokehStrength = (EnhDepthStrengthCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "medium";
            EnhanceTool tool = EnhanceCopyService.Tools.First(t => t.Id == "depth_bokeh");

            using CancellationTokenSource cts = new();
            _studioFxCts = cts;
            _studioFxActiveId = "depth";
            _studioFxPreparing = false;
            EnhDepthBokehBtn.Content = "Cancel Portrait Blur";
            EnhProgress.IsIndeterminate = true;
            EnhProgress.Value = 0;
            EnhProgress.Visibility = Visibility.Visible;
            string outPath = await EnhanceCopyService.CreateAsync(
                tool, media, startSec, durSec, ffmpeg,
                msg => Dispatcher.BeginInvoke(() => EnhStatus.Text = msg),
                cts.Token);
            RememberCopy(outPath, "Cinematic Portrait Blur");
            RefreshRecentCopies();
            if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                OfferWatchCompare(outPath, isWhole);
            }
            EnhStatus.Text = $"Ready: {Path.GetFileName(outPath)}. Original untouched.";
            ShowToast($"Saved portrait blur: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException) { EnhStatus.Text = "Portrait blur cancelled."; }
        catch (Exception ex) { EnhStatus.Text = $"Portrait blur failed: {ex.Message}"; }
        finally
        {
            _studioFxPreparing = false;
            _studioFxCts = null;
            _studioFxActiveId = null;
            EndGpuWorkflow("Cinematic Portrait Blur");
            EnhDepthBokehBtn.Content = "Add Portrait Background Blur";
            SetStudioFxButtonsState(null);
            EnhProgress.Visibility = Visibility.Collapsed;
        }
    }

    private async void EnhSam2Reframe_Click(object sender, RoutedEventArgs e)
    {
        if (_studioFxCts is not null && _studioFxActiveId == "reframe")
        {
            _studioFxCts.Cancel();
            EnhStatus.Text = "Cancelling 9:16 auto-reframe…";
            return;
        }
        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready || MediaRegistry.IsAudio(media))
        {
            EnhStatus.Text = "Play a video first.";
            return;
        }
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.Sam2FxScript) || EnhanceCopyService.FindSam2ModelDir() is null)
        {
            EnhStatus.Text = "SAM 2.1 tracking model is not installed in Components\\Models\\SAM2.";
            ShowToast(EnhStatus.Text, null);
            return;
        }
        string? busyReason = null;
        if (_studioFxCts is not null || _studioFxPreparing || _enhCancellation is not null || !TryBeginGpuWorkflow("Smart 9:16 Auto-Reframe", out busyReason))
        {
            EnhStatus.Text = busyReason ?? "Another GPU job is already running. One graphics-card job at a time.";
            return;
        }
        _studioFxPreparing = true;
        SetStudioFxButtonsState("reframe");
        string? maskPath = null;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready) { EnhStatus.Text = "FFmpeg is not ready on this PC."; return; }

            var (startSec, durSec) = ResolveScopeRange(_videoEnhanceScope);
            maskPath = await GrabFrameAndPaintMaskAsync(
                media, startSec, ffmpeg,
                "Paint Subject for Smart 9:16 Vertical Auto-Reframe",
                "Paint over the person or subject you want centered in vertical 9:16",
                "SAM 2.1 tracks your subject and smoothly pans a 9:16 vertical crop for Shorts/Reels.",
                "Auto-Reframe to 9:16");
            if (maskPath is null) return;

            using CancellationTokenSource cts = new();
            _studioFxCts = cts;
            _studioFxActiveId = "reframe";
            _studioFxPreparing = false;
            EnhSam2ReframeBtn.Content = "Cancel 9:16 Auto-Reframe";
            EnhProgress.IsIndeterminate = true;
            EnhProgress.Value = 0;
            EnhProgress.Visibility = Visibility.Visible;
            string outPath = await EnhanceCopyService.RunSam2FxAsync(
                media, maskPath, "reframe", 28, startSec, durSec,
                msg => Dispatcher.BeginInvoke(() => EnhStatus.Text = msg),
                cts.Token);
            RememberCopy(outPath, "Smart 9:16 Vertical Auto-Reframe");
            RefreshRecentCopies();
            EnhStatus.Text = $"Ready: {Path.GetFileName(outPath)}. Original untouched.";
            ShowToast($"Saved 9:16 clip: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException) { EnhStatus.Text = "9:16 auto-reframe cancelled."; }
        catch (Exception ex) { EnhStatus.Text = $"9:16 auto-reframe failed: {ex.Message}"; }
        finally
        {
            _studioFxPreparing = false;
            _studioFxCts = null;
            _studioFxActiveId = null;
            EndGpuWorkflow("Smart 9:16 Auto-Reframe");
            EnhSam2ReframeBtn.Content = new TextBlock { Text = "Smart 9:16 Vertical Auto-Reframe", TextTrimming = TextTrimming.CharacterEllipsis };
            SetStudioFxButtonsState(null);
            EnhProgress.Visibility = Visibility.Collapsed;
            try { if (maskPath is not null && File.Exists(maskPath)) File.Delete(maskPath); } catch (IOException) { }
        }
    }

    private CancellationTokenSource? _cloudHeavyVideoCts;

    private async void EnhCloudHeavyVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_cloudHeavyVideoCts is not null)
        {
            _cloudHeavyVideoCts.Cancel();
            EnhStatus.Text = "Cancelling Cloud Colab heavy video job…";
            return;
        }
        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready || MediaRegistry.IsAudio(media))
        {
            EnhStatus.Text = "Play a video first.";
            return;
        }
        if (!CloudGpuService.IsCloudEnabledAndReady())
        {
            string msg = "SeedVR2 7B, STAR, and FlashVSR run on Google Colab (24–48 GB VRAM). Set up rclone + your Colab URL in Settings → Cloud GPU & Logs.";
            EnhStatus.Text = msg;
            ShowToast(msg, null);
            return;
        }

        string toolId = (EnhCloudHeavyModelCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "seedvr2_7b";
        string label = toolId switch
        {
            "star" => "STAR Diffusion Rescue",
            "flashvsr" => "FlashVSR Diffusion Upscale",
            _ => "SeedVR2 7B Rescue"
        };

        var (startSec, durSec) = ResolveScopeRange(_videoEnhanceScope);
        string dir = Path.GetDirectoryName(media) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(media);
        string outPath = Path.Combine(dir, $"{stem} ({toolId} cloud).mp4");
        for (int n = 2; File.Exists(outPath); n++) outPath = Path.Combine(dir, $"{stem} ({toolId} cloud {n}).mp4");

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            EnhStatus.Text = "FFmpeg is not ready on this PC.";
            return;
        }

        using CancellationTokenSource cts = new();
        _cloudHeavyVideoCts = cts;
        if (EnhCloudHeavyRunBtn is not null) EnhCloudHeavyRunBtn.Content = "Cancel";
        EnhStatus.Text = $"Sending {label} to Google Colab (local RTX stays 100% free)…";
        try
        {
            string saved = await CloudGpuService.RunCloudVideoJobAsync(
                toolId,
                label,
                media,
                startSec,
                Math.Clamp(durSec, 1.0, EnhanceCopyService.MaxVideoSeconds),
                outPath,
                maskPath: null,
                ffmpeg,
                msg => Dispatcher.BeginInvoke(() => EnhStatus.Text = msg),
                cts.Token);
            RememberCopy(saved, $"{label} (Cloud Colab)");
            RefreshRecentCopies();
            EnhStatus.Text = $"Cloud Colab finished (0 MB local VRAM): {Path.GetFileName(saved)}";
            if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                OfferWatchCompare(saved, _videoEnhanceScope == EnhanceScopeMode.WholeVideo);
            }
            ShowToast($"Cloud Colab ready: {Path.GetFileName(saved)}", saved);
        }
        catch (OperationCanceledException)
        {
            EnhStatus.Text = $"{label} (Cloud) cancelled.";
        }
        catch (Exception ex)
        {
            EnhStatus.Text = $"{label} (Cloud) failed: {ex.Message}";
            ShowToast(EnhStatus.Text, null);
        }
        finally
        {
            _cloudHeavyVideoCts = null;
            if (EnhCloudHeavyRunBtn is not null) EnhCloudHeavyRunBtn.Content = "Send to Colab";
        }
    }
}
