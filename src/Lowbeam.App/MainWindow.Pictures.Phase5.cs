using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace Lowbeam.App;

/// <summary>
/// Phase 5 Pictures Mode Frontier:
/// - Interactive Crop + Aspect Presets (Free / 16:9 / 4:5 / 1:1 / 3:2) & Angle Straighten
/// - OpenCV Hough Auto-Straighten (CPU, 0 MB VRAM)
/// - OpenCV cv2.createMergeMertens() Exposure Fusion (multi-selected bracketed shots)
/// - Visual Duplicate / Near-Match Finder (dHash)
/// - Multi-Select Batch Folder Queue (N/M progress + Cancel + atomic non-destructive saves)
/// - Right-click Pictures context menu & Cloud Colab offload for heavy photo models (Kandinsky / FaithDiff)
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _pictureBatchCts;

    private void PicturesStage_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_activeMode != AppMode.Pictures || _originalPictureBitmap is null || EraseToolbar.Visibility == Visibility.Visible)
        {
            return;
        }
        if (_pictureCompareMode && PictureBeforeAfter.ZoomFactor > 1.02)
        {
            // Right-drag pans zoomed Before/After compare; skip context menu
            return;
        }
        ShowPicturesContextMenu();
    }

    private void ShowPicturesContextMenu()
    {
        ContextMenu menu = new()
        {
            Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("EdgeBrush"),
            BorderThickness = new Thickness(1)
        };
        menu.Items.Add(MakeCtxItem("Copy Image (Ctrl+C)", () => PictureCopyImage_Click(PictureCopyImageBtn, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Save Copy (EXIF & Format Preserved)", () => PictureSaveCopy_Click(PictureSaveCopyBtn, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCtxItem("Auto-Straighten Horizon (Hough)", () => PictureAutoStraighten_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Auto Fix Color Cast", () => PictureAutoColorFix_Click(PictureAutoColorFixBtn, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Copy Text (OCR)", () => PictureCopyText_Click(PictureCopyTextBtn, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Strip Privacy Info (EXIF)", () => PictureStripExif_Click(this, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCtxItem("Rotate 90°", () => PictureRotate_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Toggle Fit / 100% Zoom", () => PictureZoomToggle_Click(PictureZoomToggleBtn, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Find Visual Duplicates in Folder…", () => PictureFindDuplicates_Click(this, new RoutedEventArgs())));
        menu.PlacementTarget = PicturesStage;
        menu.IsOpen = true;
    }

    private void PictureStraightenSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PictureStraightenValueText is not null)
        {
            PictureStraightenValueText.Text = $"{e.NewValue:+0.0;-0.0;0.0}°";
        }
    }

    private async void PictureAutoStraighten_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPicturePath is not { } path || !File.Exists(path))
        {
            ShowToast("Open a photo first.", null);
            return;
        }
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.PhotoGeometryScript))
        {
            ShowToast("Photo geometry helper is missing.", null);
            return;
        }

        double manualAngle = Math.Round(PictureStraightenSlider?.Value ?? 0.0, 2);
        bool useManual = Math.Abs(manualAngle) >= 0.1;
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) ext = ".png";
        string outPath = Path.Combine(dir, $"{stem} (straightened){ext}");
        for (int n = 2; File.Exists(outPath); n++) outPath = Path.Combine(dir, $"{stem} (straightened {n}){ext}");

        ActionStatusText.Text = useManual ? $"Straightening photo by {manualAngle:+0.0;-0.0}°…" : "Detecting horizon & auto-straightening…";
        try
        {
            List<string> args = ["-I", LowbeamPaths.PhotoGeometryScript, "straighten", "--input", path, "--output", outPath];
            if (useManual)
            {
                args.Add("--angle");
                args.Add(manualAngle.ToString("0.##", CultureInfo.InvariantCulture));
            }
            string stdout = await RunVisionUtilityAsync(args, CancellationToken.None);
            string angleNote = "";
            foreach (string line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("ANGLE|", StringComparison.Ordinal))
                {
                    angleNote = $" ({line[6..]}°)";
                }
            }
            if (File.Exists(outPath))
            {
                RememberCopy(outPath, "Straightened photo");
                RefreshPictureFilmstripAfterOutput(path, outPath);
                OpenPictureInPicturesMode(outPath, preserveCurrentSequence: true);
                ShowToast($"Saved straightened copy{angleNote}: {Path.GetFileName(outPath)}", outPath);
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Straighten failed: {ex.Message}", null);
        }
    }

    private async void PictureApplyCrop_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPicturePath is not { } path || !File.Exists(path) || _originalPictureBitmap is null)
        {
            ShowToast("Open a photo first.", null);
            return;
        }
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.PhotoGeometryScript))
        {
            ShowToast("Photo geometry helper is missing.", null);
            return;
        }

        string aspectTag = (PictureCropRatioCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "16:9";
        double inset = Math.Clamp((PictureCropZoomSlider?.Value ?? 0.0) / 100.0, 0.0, 0.45);
        double imgW = _originalPictureBitmap.PixelWidth;
        double imgH = _originalPictureBitmap.PixelHeight;
        double targetAspect = aspectTag switch
        {
            "16:9" => 16.0 / 9.0,
            "4:5" => 4.0 / 5.0,
            "1:1" => 1.0,
            "3:2" => 3.0 / 2.0,
            _ => imgW / Math.Max(1.0, imgH)
        };

        (double cx, double cy, double cw, double ch) = ComputeNormalizedCropRect(imgW, imgH, targetAspect, inset);
        double angle = Math.Round(PictureStraightenSlider?.Value ?? 0.0, 2);

        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) ext = ".png";
        string tagClean = aspectTag.Replace(':', 'x');
        string outPath = Path.Combine(dir, $"{stem} (crop {tagClean}){ext}");
        for (int n = 2; File.Exists(outPath); n++) outPath = Path.Combine(dir, $"{stem} (crop {tagClean} {n}){ext}");

        ActionStatusText.Text = $"Cropping photo ({aspectTag})…";
        try
        {
            List<string> args =
            [
                "-I", LowbeamPaths.PhotoGeometryScript, "crop",
                "--input", path, "--output", outPath,
                "--x", cx.ToString("0.####", CultureInfo.InvariantCulture),
                "--y", cy.ToString("0.####", CultureInfo.InvariantCulture),
                "--w", cw.ToString("0.####", CultureInfo.InvariantCulture),
                "--h", ch.ToString("0.####", CultureInfo.InvariantCulture),
                "--angle", angle.ToString("0.##", CultureInfo.InvariantCulture)
            ];
            _ = await RunVisionUtilityAsync(args, CancellationToken.None);
            if (File.Exists(outPath))
            {
                RememberCopy(outPath, $"Crop {aspectTag}");
                RefreshPictureFilmstripAfterOutput(path, outPath);
                OpenPictureInPicturesMode(outPath, preserveCurrentSequence: true);
                ShowToast($"Saved cropped copy ({aspectTag}, EXIF preserved): {Path.GetFileName(outPath)}", outPath);
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Crop failed: {ex.Message}", null);
        }
    }

    internal static (double X, double Y, double W, double H) ComputeNormalizedCropRect(
        double imgW, double imgH, double targetAspect, double insetFraction)
    {
        double curAspect = imgW / Math.Max(1.0, imgH);
        double w = 1.0;
        double h = 1.0;
        if (targetAspect > curAspect)
        {
            h = curAspect / targetAspect;
        }
        else if (targetAspect < curAspect)
        {
            w = targetAspect / curAspect;
        }
        double scale = Math.Clamp(1.0 - insetFraction, 0.15, 1.0);
        w *= scale;
        h *= scale;
        double x = (1.0 - w) * 0.5;
        double y = (1.0 - h) * 0.5;
        return (Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1), Math.Clamp(w, 0.05, 1), Math.Clamp(h, 0.05, 1));
    }

    private async void PictureExposureFusion_Click(object sender, RoutedEventArgs e)
    {
        List<string> inputs = PicturesFilmstrip.SelectedItems
            .OfType<PictureFilmstripEntry>()
            .Select(x => x.FilePath)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (inputs.Count < 2)
        {
            OpenFileDialog dlg = new()
            {
                Title = "Select 2+ Bracketed Photos for Mertens Exposure Fusion",
                Filter = "Images|*.jpg;*.jpeg;*.png;*.webp;*.tif;*.tiff;*.bmp|All Files|*.*",
                Multiselect = true,
                InitialDirectory = _currentPicturePath is not null ? Path.GetDirectoryName(_currentPicturePath) ?? string.Empty : string.Empty
            };
            if (dlg.ShowDialog(this) != true || dlg.FileNames.Length < 2)
            {
                ShowToast("Select at least 2 bracketed shots (Ctrl+click in filmstrip or pick 2+ files).", null);
                return;
            }
            inputs = dlg.FileNames.ToList();
        }

        string dir = Path.GetDirectoryName(inputs[0]) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(inputs[0]);
        string outPath = Path.Combine(dir, $"{stem} (HDR fused).jpg");
        for (int n = 2; File.Exists(outPath); n++) outPath = Path.Combine(dir, $"{stem} (HDR fused {n}).jpg");

        ActionStatusText.Text = $"Merging {inputs.Count} exposures (Mertens fusion · 0% GPU)…";
        try
        {
            List<string> args = ["-I", LowbeamPaths.PhotoGeometryScript, "fuse", "--output", outPath, "--inputs", .. inputs];
            _ = await RunVisionUtilityAsync(args, CancellationToken.None);
            if (File.Exists(outPath))
            {
                RememberCopy(outPath, "Mertens Exposure Fusion");
                OpenPictureInPicturesMode(outPath);
                ShowToast($"Merged {inputs.Count} exposures cleanly: {Path.GetFileName(outPath)}", outPath);
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Exposure fusion failed: {ex.Message}", null);
        }
    }

    private async void PictureFindDuplicates_Click(object sender, RoutedEventArgs e)
    {
        string? folder = _currentPicturePath is not null ? Path.GetDirectoryName(_currentPicturePath) : null;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            OpenFolderDialog dlg = new() { Title = "Choose Photo Folder to Scan for Visual Duplicates" };
            if (dlg.ShowDialog(this) != true) return;
            folder = dlg.FolderName;
        }
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.PhotoDedupeScript))
        {
            ShowToast("Photo duplicate finder script is missing.", null);
            return;
        }

        string jsonOut = Path.Combine(Path.GetTempPath(), $"lowbeam_dedupe_{Guid.NewGuid():N}.json");
        ActionStatusText.Text = $"Scanning {Path.GetFileName(folder)} for visual duplicates (dHash)…";
        try
        {
            _ = await RunVisionUtilityAsync(
                ["-I", LowbeamPaths.PhotoDedupeScript, "--folder", folder, "--output", jsonOut, "--max-distance", "8"],
                CancellationToken.None);
            if (!File.Exists(jsonOut))
            {
                ShowToast("Duplicate scan produced no results.", null);
                return;
            }
            using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(jsonOut));
            int scanned = doc.RootElement.GetProperty("scanned").GetInt32();
            List<string> dupFiles = [];
            int groupCount = 0;
            foreach (JsonElement grp in doc.RootElement.GetProperty("groups").EnumerateArray())
            {
                groupCount++;
                foreach (JsonElement item in grp.EnumerateArray())
                {
                    if (item.TryGetProperty("path", out var p) && p.GetString() is { } fp && File.Exists(fp))
                    {
                        dupFiles.Add(fp);
                    }
                }
            }

            if (groupCount == 0 || dupFiles.Count == 0)
            {
                ActionStatusText.Text = $"Scanned {scanned} photos — no duplicates found.";
                ShowToast($"Scanned {scanned} photos — no visual duplicates found.", null);
                return;
            }

            OpenPictureInPicturesMode(dupFiles[0], explicitSelection: dupFiles);
            string msg = $"Found {groupCount} duplicate group(s) ({dupFiles.Count} photos) out of {scanned} — loaded into filmstrip for review (nothing deleted).";
            ActionStatusText.Text = msg;
            ShowToast(msg, null);
        }
        catch (Exception ex)
        {
            ShowToast($"Duplicate scan failed: {ex.Message}", null);
        }
        finally
        {
            try { if (File.Exists(jsonOut)) File.Delete(jsonOut); } catch { }
        }
    }

    private async void PictureBatchQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_pictureBatchCts is not null)
        {
            _pictureBatchCts.Cancel();
            ActionStatusText.Text = "Cancelling photo batch queue…";
            return;
        }

        List<string> batchFiles = PicturesFilmstrip.SelectedItems
            .OfType<PictureFilmstripEntry>()
            .Select(x => x.FilePath)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (batchFiles.Count < 2)
        {
            OpenFileDialog dlg = new()
            {
                Title = "Select 2+ Photos for Batch Processing",
                Filter = "Images|*.jpg;*.jpeg;*.png;*.webp;*.tif;*.tiff;*.bmp;*.heic;*.dng;*.cr2;*.nef;*.arw|All Files|*.*",
                Multiselect = true,
                InitialDirectory = _currentPicturePath is not null ? Path.GetDirectoryName(_currentPicturePath) ?? string.Empty : string.Empty
            };
            if (dlg.ShowDialog(this) != true || dlg.FileNames.Length == 0) return;
            batchFiles = dlg.FileNames.ToList();
        }

        string recipe = (PictureBatchRecipeCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "strip_exif";
        using CancellationTokenSource cts = new();
        _pictureBatchCts = cts;
        if (PictureBatchRunBtn is not null) PictureBatchRunBtn.Content = "Cancel Batch";
        if (PictureAiProgressPanel is not null) PictureAiProgressPanel.Visibility = Visibility.Visible;

        int ok = 0;
        int failed = 0;
        string? lastOut = null;
        try
        {
            for (int i = 0; i < batchFiles.Count; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                string file = batchFiles[i];
                double pct = ((i + 1) * 100.0) / batchFiles.Count;
                if (PictureAiProgressBar is not null) { PictureAiProgressBar.IsIndeterminate = false; PictureAiProgressBar.Value = pct; }
                if (PictureAiProgressText is not null) PictureAiProgressText.Text = $"Batch {i + 1}/{batchFiles.Count}: {Path.GetFileName(file)}";
                ActionStatusText.Text = $"Batch {i + 1}/{batchFiles.Count}: {Path.GetFileName(file)}";

                try
                {
                    if (recipe == "strip_exif")
                    {
                        lastOut = await Task.Run(() => ExifStripService.StripToCopy(file), cts.Token);
                        ok++;
                    }
                    else if (recipe == "straighten")
                    {
                        string dir = Path.GetDirectoryName(file) ?? string.Empty;
                        string outP = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(file)} (straightened){Path.GetExtension(file)}");
                        for (int n = 2; File.Exists(outP); n++) outP = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(file)} (straightened {n}){Path.GetExtension(file)}");
                        _ = await RunVisionUtilityAsync(["-I", LowbeamPaths.PhotoGeometryScript, "straighten", "--input", file, "--output", outP], cts.Token);
                        lastOut = outP;
                        ok++;
                    }
                    else if (recipe is "faces" or "upscale" or "clean" or "deblur" or "cutout" or "colour")
                    {
                        OpenPictureInPicturesMode(file, preserveCurrentSequence: true);
                        await RunPictureAiPythonToolAsync(recipe, file, maskPath: null, externalCancellation: cts.Token, rethrowOnFailure: true);
                        lastOut = _currentEnhancedPicturePath;
                        ok++;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { failed++; }
            }

            string summary = failed == 0
                ? $"Batch finished: {ok}/{batchFiles.Count} photos saved cleanly (originals untouched)."
                : $"Batch finished: {ok} succeeded, {failed} failed.";
            ActionStatusText.Text = summary;
            ShowToast(summary, lastOut);
        }
        catch (OperationCanceledException)
        {
            ShowToast($"Batch cancelled after {ok}/{batchFiles.Count} photos.", lastOut);
        }
        finally
        {
            _pictureBatchCts = null;
            if (PictureBatchRunBtn is not null) PictureBatchRunBtn.Content = "Run Batch Queue";
            if (PictureAiProgressPanel is not null) PictureAiProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void PictureCloudGpuToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingCloudGpuUi || PictureCloudGpuToggle is null) return;
        ApplyCloudGpuEnabled(PictureCloudGpuToggle.IsChecked == true);
    }

    private async void PictureFaithDiffCloud_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPicturePath is not { } path || !File.Exists(path))
        {
            ShowToast("Open a photo first.", null);
            return;
        }
        if (!CloudGpuService.IsCloudEnabledAndReady())
        {
            ShowToast("FaithDiff (SDXL 6+ GB) runs on Cloud GPU (Colab) — set up rclone & your Colab URL in Settings → Cloud GPU & Logs.", null);
            return;
        }
        await RunPictureCloudOffloadAsync("faithdiff", "FaithDiff Photo Rescue (Cloud Colab)", path);
    }

    private async Task RunPictureCloudOffloadAsync(string toolId, string label, string inputPath, Dictionary<string, object>? toolParams = null)
    {
        string dir = Path.GetDirectoryName(inputPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(inputPath);
        string outPath = Path.Combine(dir, $"{stem} ({toolId} cloud).png");
        for (int n = 2; File.Exists(outPath); n++) outPath = Path.Combine(dir, $"{stem} ({toolId} cloud {n}).png");

        if (PictureAiProgressPanel is not null) PictureAiProgressPanel.Visibility = Visibility.Visible;
        if (PictureAiProgressBar is not null) PictureAiProgressBar.IsIndeterminate = true;
        if (PictureAiProgressText is not null) PictureAiProgressText.Text = $"Sending {Path.GetFileName(inputPath)} to Cloud Colab ({toolId})…";

        try
        {
            // Non-blocking Cloud GPU job: NEVER holds local RTX 4070 SUPER gate!
            string saved = await CloudGpuService.RunCloudImageJobAsync(
                toolId,
                label,
                inputPath,
                outPath,
                toolParams,
                msg => Dispatcher.BeginInvoke(() =>
                {
                    if (PictureAiProgressText is not null) PictureAiProgressText.Text = msg;
                    ActionStatusText.Text = msg;
                }),
                CancellationToken.None);
            RememberCopy(saved, label);
            RefreshPictureFilmstripAfterOutput(inputPath, saved);
            if (string.Equals(_currentPicturePath, Path.GetFullPath(inputPath), StringComparison.OrdinalIgnoreCase))
            {
                _currentEnhancedPicturePath = saved;
                _enhancedPictureBitmap = LoadBitmapWithFfmpegFallback(saved, maxWidth: 0);
                if (_enhancedPictureBitmap is not null && _originalPictureBitmap is not null)
                {
                    _activeEnhancedLabel = label;
                    _pictureBlendCache = PictureBlendCache.Create(_originalPictureBitmap, _enhancedPictureBitmap);
                    PictureBeforeAfter.OriginalSource = PictureBlendService.AlignToSize(_originalPictureBitmap, _enhancedPictureBitmap.PixelWidth, _enhancedPictureBitmap.PixelHeight);
                    PictureBeforeAfter.EnhancedSource = _enhancedPictureBitmap;
                    PictureBeforeAfter.EnhancedLabel = label;
                    PictureRestoreBar.Visibility = Visibility.Visible;
                    PictureCompareToggleBtn.Visibility = Visibility.Visible;
                    _pictureCompareMode = true;
                    PictureBeforeAfter.Visibility = Visibility.Visible;
                    PictureScrollViewer.Visibility = Visibility.Collapsed;
                    RenderActivePictureVisual();
                    UpdatePictureMeta();
                }
            }
            ShowToast($"Cloud Colab finished (0 MB local VRAM): {Path.GetFileName(saved)}", saved);
        }
        catch (Exception ex)
        {
            ShowToast($"{label} failed: {ex.Message}", null);
        }
        finally
        {
            if (PictureAiProgressPanel is not null) PictureAiProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private static async Task<string> RunVisionUtilityAsync(List<string> args, CancellationToken ct)
    {
        ProcessStartInfo psi = new()
        {
            FileName = LowbeamPaths.VisionPython,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start vision helper.");
        GpuJobCoordinator.Shared.RegisterProcess(p.Id);
        try
        {
            Task<string> outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            string stdout = await outTask.ConfigureAwait(false);
            string stderr = (await errTask.ConfigureAwait(false)).Trim();
            if (p.ExitCode != 0)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? $"Helper exited {p.ExitCode}." : stderr);
            }
            return stdout;
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        finally
        {
            GpuJobCoordinator.Shared.UnregisterProcess(p.Id);
        }
    }
}
