using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Lowbeam.App;

/// <summary>"Make a better copy": one simple button per AI tool in the Brighter drawer. Saves a new
/// improved copy of the next N seconds beside the video; the original is never touched.</summary>
public partial class MainWindow
{
    private CancellationTokenSource? _enhCancellation;
    private string? _enhResult;
    private EnhanceTool? _enhActiveTool;
    private string? _propainterResult;

    private void EnhTab_Changed(object sender, RoutedEventArgs e)
    {
        if (EnhClipPanel is null || EnhFramePanel is null) return;
        bool clip = EnhTabClip.IsChecked == true;
        EnhClipPanel.Visibility = clip ? Visibility.Visible : Visibility.Collapsed;
        EnhFramePanel.Visibility = clip ? Visibility.Collapsed : Visibility.Visible;
    }

    private Button[] EnhButtons => [EnhSharperButton, EnhSmootherButton, EnhDenoiseButton, EnhVoicesButton, EnhResembleButton, EnhMossFormerButton, EnhStemsButton, EnhCleanButton, EnhDeblurButton, EnhFacesButton, EnhColourButton, EnhCutoutButton];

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
            b.Content = tool?.Label ?? string.Empty;
            b.IsEnabled = tool is not null && EnhanceCopyService.WhyNot(tool) is null;
            if (tool is not null && EnhanceCopyService.WhyNot(tool) is { } why)
            {
                b.ToolTip = why;
            }
        }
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

        if (_picDarkIrCancellation is not null)
        {
            EnhStatus.Text = "The low-light copy is still being made. One graphics-card job at a time."; _musicOffAuto = false; ActionStatusText.Text = "The low-light copy is still being made. One graphics-card job at a time.";
            return;
        }

        bool useCloud = CloudGpuSettingsStore.Load().Enabled && tool.Id is "sharper" or "smoother";
        if (!useCloud && EnhanceCopyService.WhyNot(tool) is { } missing)
        {
            EnhStatus.Text = missing; _musicOffAuto = false; ActionStatusText.Text = missing;
            return;
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            EnhStatus.Text = "The video tools (ffmpeg) are not set up on this PC yet."; _musicOffAuto = false; ActionStatusText.Text = "The video tools (ffmpeg) are not set up on this PC yet.";
            return;
        }

        double start = (_engine?.Read()?.PositionMilliseconds ?? 0) / 1000d;
        using CancellationTokenSource cancellation = new();
        _enhCancellation = cancellation;
        _enhActiveTool = tool;
        _enhResult = null;
        foreach (Button b in EnhButtons)
        {
            b.IsEnabled = b == button;
        }

        button.Content = "Cancel";
        EnhProgress.Visibility = Visibility.Visible;
        EnhStatus.Text = "Starting…";
        try
        {
            // Run on a worker thread so folder cleanup and process waits never freeze the window.
            double darkIrSeconds = _darkIrSeconds;
            string result = await Task.Run(() => EnhanceCopyService.CreateAsync(
                tool, media, start, darkIrSeconds, ffmpeg,
                text => Dispatcher.BeginInvoke(() => EnhStatus.Text = text), cancellation.Token, useCloudGpu: useCloud));
            _enhResult = result;
            RememberCopy(result, tool.Label);
            EnhStatus.Text = $"Ready: {Path.GetFileName(result)}. Your original is untouched.";
            _enhCancellation = null;
            ResetEnhButtons();
            if (tool.Id == "stems" && _musicOffAuto)
            {
                _musicOffAuto = false;
                _enhResult = null;
                _enhActiveTool = null;
                ResetEnhButtons();
                await LaunchMediaAsync(result, null, null);
                ActionStatusText.Text = "Music off: playing the voices-only copy";
                return;
            }

            button.Content = result.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "Open the new picture" : "Watch the new copy";
        }
        catch (OperationCanceledException)
        {
            EnhStatus.Text = "Cancelled. Nothing changed.";
            _enhActiveTool = null;
            _enhCancellation = null;
            _musicOffAuto = false;
            ResetEnhButtons();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or TimeoutException or
            System.ComponentModel.Win32Exception)
        {
            EnhStatus.Text = $"It could not finish: {exception.Message}";
            _enhActiveTool = null;
            _enhCancellation = null;
            ResetEnhButtons();
        }
        finally
        {
            _enhCancellation = null;
            EnhProgress.Visibility = Visibility.Collapsed;
        }
    }

    private async void EnhProPainter_Click(object sender, RoutedEventArgs e)
    {
        if (_propainterResult is { } ppReady && File.Exists(ppReady))
        {
            _propainterResult = null;
            EnhProPainterButton.Content = new TextBlock { Text = "Erase Object in Video", TextTrimming = TextTrimming.CharacterEllipsis };
            await LaunchMediaAsync(ppReady, null, null);
            return;
        }
        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready || MediaRegistry.IsAudio(media))
        {
            EnhStatus.Text = "Play a video first.";
            return;
        }
        if (_enhCancellation is not null || _picDarkIrCancellation is not null || GpuJobCoordinator.Shared.IsBusy)
        {
            EnhStatus.Text = "Another GPU job is already running. One graphics-card job at a time.";
            return;
        }

        bool useCloud = CloudGpuSettingsStore.Load().Enabled;
        if (!useCloud)
        {
            string propainterPy = Path.Combine(LowbeamPaths.ToolsRoot, "propainter", "venv", "Scripts", "python.exe");
            string propainterEntry = Path.Combine(LowbeamPaths.ToolsRoot, "propainter", "inference_propainter.py");
            if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.ProPainterScript) ||
                !File.Exists(propainterPy) || !File.Exists(propainterEntry))
            {
                string msg = "ProPainter local erasure weights/environment are not installed on this PC (enable Cloud GPU in Settings or install tools/propainter).";
                EnhStatus.Text = msg;
                ShowToast(msg, null);
                return;
            }
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            EnhStatus.Text = "FFmpeg is not ready on this PC.";
            return;
        }

        double startSec = (_engine?.Read()?.PositionMilliseconds ?? 0) / 1000d;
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

            VideoMaskWindow dlg = new(framePath) { Owner = this };
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.MaskOutputPath) || !File.Exists(dlg.MaskOutputPath))
            {
                return;
            }
            maskPath = dlg.MaskOutputPath;

            string dir = Path.GetDirectoryName(media) ?? string.Empty;
            string stem = Path.GetFileNameWithoutExtension(media);
            string outPath = Path.Combine(dir, $"{stem} (erased).mp4");
            for (int n = 2; File.Exists(outPath); n++)
            {
                outPath = Path.Combine(dir, $"{stem} (erased {n}).mp4");
            }

            EnhProPainterButton.IsEnabled = false;
            EnhProgress.Visibility = Visibility.Visible;
            EnhStatus.Text = useCloud
                ? "Uploading clip + mask to Colab Cloud GPU (0 MB local VRAM)…"
                : "ProPainter erasing object on GPU…";

            if (useCloud)
            {
                outPath = await CloudGpuService.RunCloudVideoJobAsync(
                    "propainter",
                    "Erase object in video (ProPainter)",
                    media,
                    startSec,
                    _darkIrSeconds,
                    outPath,
                    maskPath,
                    ffmpeg,
                    text => Dispatcher.BeginInvoke(() => EnhStatus.Text = text),
                    CancellationToken.None);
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
                        foreach (string a in new[]
                        {
                            LowbeamPaths.ProPainterScript,
                            "--input", media,
                            "--mask", maskPath,
                            "--output", outPath,
                            "--start", startSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "--duration", _darkIrSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        })
                        {
                            psi.ArgumentList.Add(a);
                        }

                        using System.Diagnostics.Process proc = new() { StartInfo = psi };
                        if (!proc.Start())
                        {
                            throw new InvalidOperationException("Could not start ProPainter worker.");
                        }
                        ctx.TrackProcess(proc);
                        Task<string> errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                        while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                        {
                            if (line.StartsWith("PROGRESS ", StringComparison.Ordinal) &&
                                double.TryParse(line.AsSpan(9).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pct))
                            {
                                ctx.ReportProgress(pct, "ProPainter inpainting…");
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
                    });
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
            EnhStatus.Text = "ProPainter cancelled.";
        }
        catch (Exception ex)
        {
            EnhStatus.Text = $"ProPainter failed: {ex.Message}";
        }
        finally
        {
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
}
