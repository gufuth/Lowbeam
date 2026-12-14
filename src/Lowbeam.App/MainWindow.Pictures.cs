using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace Lowbeam.App;

public partial class MainWindow
{
    private sealed record PictureFilmstripEntry(string FilePath, BitmapSource Thumbnail);

    private readonly ObservableCollection<PictureFilmstripEntry> _pictureFilmstrip = [];
    private string? _currentPicturePath;
    private string? _currentEnhancedPicturePath;
    private BitmapSource? _originalPictureBitmap;
    private BitmapSource? _enhancedPictureBitmap;
    private PictureBlendCache? _pictureBlendCache;
    private bool _pictureHoldingOriginal;
    private bool _syncingPictureStrength;
    private int _pictureRotationDeg;
    private bool _pictureZoom100;
    private bool _pictureCompareMode;
    private bool _erasePainting;
    private Point _eraseLastPt;
    private DispatcherTimer? _pictureAdjustTimer;
    private bool _pictureFilmstripSyncing;

    private void OpenPictureInPicturesMode(string imagePath, IReadOnlyList<string>? explicitSelection = null)
    {
        if (!File.Exists(imagePath))
        {
            return;
        }

        _engine?.Pause();
        _currentPicturePath = imagePath;
        _currentEnhancedPicturePath = null;
        _enhancedPictureBitmap = null;
        _pictureBlendCache = null;
        _pictureHoldingOriginal = false;
        _pictureRotationDeg = 0;
        _pictureZoom100 = false;
        _pictureCompareMode = false;
        PictureRestoreBar.Visibility = Visibility.Collapsed;
        PictureCompareToggleBtn.Visibility = Visibility.Collapsed;
        PictureBeforeAfter.Visibility = Visibility.Collapsed;
        PictureScrollViewer.Visibility = Visibility.Visible;
        EraseMaskCanvas.Children.Clear();
        EraseMaskCanvas.Visibility = Visibility.Collapsed;
        EraseToolbar.Visibility = Visibility.Collapsed;

        SwitchMode(AppMode.Pictures);

        _originalPictureBitmap = LoadBitmapWithFfmpegFallback(imagePath, maxWidth: 0);
        if (_originalPictureBitmap is null)
        {
            PicturesMetaText.Text = "Could not decode image";
            ShowToast("Could not open that image format.", null);
            return;
        }

        PictureMainImage.Source = _originalPictureBitmap;
        PictureMainImage.Stretch = Stretch.Uniform;
        PictureShadowsSlider.Value = 0;
        PictureWarmthSlider.Value = 0;
        PictureSharpnessSlider.Value = 0;

        LoadPictureFilmstrip(imagePath, explicitSelection);
        UpdatePictureMeta();
    }

    private void UpdatePictureMeta()
    {
        if (_originalPictureBitmap is null || _currentPicturePath is null)
        {
            PicturesMetaText.Text = "No photo open";
            return;
        }
        int idx = -1;
        for (int i = 0; i < _pictureFilmstrip.Count; i++)
        {
            if (string.Equals(_pictureFilmstrip[i].FilePath, _currentPicturePath, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        string pos = idx >= 0 ? $"Photo {idx + 1} of {_pictureFilmstrip.Count} · " : string.Empty;
        PicturesMetaText.Text = $"{pos}{_originalPictureBitmap.PixelWidth}×{_originalPictureBitmap.PixelHeight}";
        TopBarFilenameText.Text = Path.GetFileName(_currentPicturePath);
    }

    private void LoadPictureFilmstrip(string currentPath, IReadOnlyList<string>? explicitSelection = null)
    {
        string[] files;
        if (explicitSelection is { Count: > 0 })
        {
            files = explicitSelection
                .Where(f => File.Exists(f) && MediaRegistry.IsImage(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(80)
                .ToArray();
        }
        else
        {
            string? dir = Path.GetDirectoryName(currentPath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                return;
            }
            files = Directory.EnumerateFiles(dir)
                .Where(MediaRegistry.IsImage)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(80)
                .ToArray();
        }

        _pictureFilmstripSyncing = true;
        try
        {
            _pictureFilmstrip.Clear();
            PicturesFilmstrip.ItemsSource = _pictureFilmstrip;

            int selectIndex = -1;
            for (int i = 0; i < files.Length; i++)
            {
                string f = files[i];
                BitmapSource? thumb = LoadBitmapWithFfmpegFallback(f, maxWidth: 160);
                if (thumb is not null)
                {
                    _pictureFilmstrip.Add(new PictureFilmstripEntry(f, thumb));
                    if (string.Equals(f, currentPath, StringComparison.OrdinalIgnoreCase))
                    {
                        selectIndex = _pictureFilmstrip.Count - 1;
                    }
                }
            }

            if (selectIndex >= 0)
            {
                PicturesFilmstrip.SelectedIndex = selectIndex;
            }
        }
        finally
        {
            _pictureFilmstripSyncing = false;
        }
    }

    private static BitmapSource? LoadBitmapWithFfmpegFallback(string path, int maxWidth)
    {
        try
        {
            BitmapImage bi = new();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.UriSource = new Uri(path);
            if (maxWidth > 0)
            {
                bi.DecodePixelWidth = maxWidth;
            }
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or FileFormatException)
        {
            FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
            if (!ffmpeg.Ready)
            {
                return null;
            }

            string tmp = Path.Combine(Path.GetTempPath(), $"lowbeam_img_{Guid.NewGuid():N}.png");
            try
            {
                ProcessStartInfo psi = new()
                {
                    FileName = ffmpeg.FfmpegPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                string[] args = maxWidth > 0
                    ? ["-hide_banner", "-loglevel", "error", "-y", "-i", path, "-frames:v", "1", "-vf", $"scale={maxWidth}:-2", tmp]
                    : ["-hide_banner", "-loglevel", "error", "-y", "-i", path, "-frames:v", "1", tmp];
                foreach (string a in args)
                {
                    psi.ArgumentList.Add(a);
                }

                using Process? p = Process.Start(psi);
                p?.WaitForExit(15_000);
                if (!File.Exists(tmp))
                {
                    return null;
                }

                BitmapImage bi = new();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(tmp);
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            }
        }
    }

    private void PicturesFilmstrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_pictureFilmstripSyncing || PicturesFilmstrip.SelectedItem is not PictureFilmstripEntry entry)
        {
            return;
        }
        if (!string.Equals(entry.FilePath, _currentPicturePath, StringComparison.OrdinalIgnoreCase))
        {
            OpenPictureInPicturesMode(entry.FilePath);
        }
    }

    private void PictureRotate_Click(object sender, RoutedEventArgs e)
    {
        if (_originalPictureBitmap is null)
        {
            return;
        }
        _pictureRotationDeg = (_pictureRotationDeg + 90) % 360;
        PictureMainImage.LayoutTransform = new RotateTransform(_pictureRotationDeg);
    }

    private void PictureZoomToggle_Click(object sender, RoutedEventArgs e)
    {
        _pictureZoom100 = !_pictureZoom100;
        PictureMainImage.Stretch = _pictureZoom100 ? Stretch.None : Stretch.Uniform;
        PictureZoomToggleBtn.Content = _pictureZoom100 ? "Fit to Window" : "Zoom 100%";
    }

    private void PictureCompareToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_enhancedPictureBitmap is null || _originalPictureBitmap is null)
        {
            return;
        }
        _pictureCompareMode = !_pictureCompareMode;
        PictureBeforeAfter.Visibility = _pictureCompareMode ? Visibility.Visible : Visibility.Collapsed;
        PictureScrollViewer.Visibility = _pictureCompareMode ? Visibility.Collapsed : Visibility.Visible;
        PictureCompareToggleBtn.Content = _pictureCompareMode ? "Single View" : "Compare Before / After";
    }

    private BitmapSource? GetActivePictureBaseBitmap()
    {
        if (_originalPictureBitmap is null)
        {
            return null;
        }
        if (_enhancedPictureBitmap is null)
        {
            return _originalPictureBitmap;
        }
        if (_pictureHoldingOriginal)
        {
            return _originalPictureBitmap;
        }
        double strength = Math.Clamp((PictureStrengthSlider?.Value ?? 100.0) / 100.0, 0.0, 1.0);
        if (strength >= 0.999)
        {
            return _enhancedPictureBitmap;
        }
        if (strength <= 0.001)
        {
            return PictureBlendService.AlignToSize(_originalPictureBitmap, _enhancedPictureBitmap.PixelWidth, _enhancedPictureBitmap.PixelHeight);
        }
        return _pictureBlendCache is not null
            ? _pictureBlendCache.RenderPreview(strength)
            : PictureBlendService.Blend(_originalPictureBitmap, _enhancedPictureBitmap, strength);
    }

    private void RefreshPictureStrengthDisplay()
    {
        if (_enhancedPictureBitmap is null || _originalPictureBitmap is null)
        {
            return;
        }
        int pct = (int)Math.Round(PictureStrengthSlider.Value);
        PictureStrengthValueText.Text = $"{pct}%";
        PictureBeforeAfter.EnhancedLabel = _pictureHoldingOriginal
            ? "Original (peek)"
            : pct >= 100 ? "Restored" : $"Restored {pct}%";

        BitmapSource blended = GetActivePictureBaseBitmap() ?? _enhancedPictureBitmap;
        PictureBeforeAfter.EnhancedSource = blended;

        double shadows = PictureShadowsSlider.Value;
        double warmth = PictureWarmthSlider.Value;
        double sharp = PictureSharpnessSlider.Value;
        PictureMainImage.Source = (Math.Abs(shadows) < 0.5 && Math.Abs(warmth) < 0.5 && Math.Abs(sharp) < 0.5)
            ? blended
            : ApplyQuickLightAndColor(blended, shadows, warmth, sharp, previewMaxDim: 1200);
    }

    private void PictureStrengthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _syncingPictureStrength || _enhancedPictureBitmap is null)
        {
            return;
        }
        RefreshPictureStrengthDisplay();
    }

    private void SetPictureHoldOriginal(bool hold)
    {
        if (_enhancedPictureBitmap is null || _pictureHoldingOriginal == hold)
        {
            return;
        }
        _pictureHoldingOriginal = hold;
        RefreshPictureStrengthDisplay();
    }

    private void PictureHoldOriginal_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el)
        {
            el.CaptureMouse();
        }
        SetPictureHoldOriginal(true);
    }

    private void PictureHoldOriginal_Up(object sender, MouseButtonEventArgs e)
    {
        if (sender is UIElement el && el.IsMouseCaptured)
        {
            el.ReleaseMouseCapture();
        }
        SetPictureHoldOriginal(false);
    }

    private void PictureHoldOriginal_LostCapture(object sender, MouseEventArgs e) => SetPictureHoldOriginal(false);

    private void PictureResetRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_originalPictureBitmap is null)
        {
            return;
        }
        _currentEnhancedPicturePath = null;
        _enhancedPictureBitmap = null;
        _pictureBlendCache = null;
        _pictureHoldingOriginal = false;
        _pictureCompareMode = false;
        PictureRestoreBar.Visibility = Visibility.Collapsed;
        PictureCompareToggleBtn.Visibility = Visibility.Collapsed;
        PictureBeforeAfter.Visibility = Visibility.Collapsed;
        PictureScrollViewer.Visibility = Visibility.Visible;
        OnPictureAdjustTimerTick(null, EventArgs.Empty);
        ActionStatusText.Text = "Reverted to original photo";
    }

    private void PictureAdjustReset_Click(object sender, RoutedEventArgs e)
    {
        PictureShadowsSlider.Value = 0;
        PictureWarmthSlider.Value = 0;
        PictureSharpnessSlider.Value = 0;
        if (PictureShadowsValueText is not null) PictureShadowsValueText.Text = "0";
        if (PictureWarmthValueText is not null) PictureWarmthValueText.Text = "0";
        if (PictureSharpnessValueText is not null) PictureSharpnessValueText.Text = "0";
        BitmapSource? baseSrc = GetActivePictureBaseBitmap();
        if (baseSrc is not null)
        {
            PictureMainImage.Source = baseSrc;
        }
    }

    private void PictureAdjustSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PictureShadowsValueText is not null) PictureShadowsValueText.Text = $"{Math.Round(PictureShadowsSlider.Value):0}";
        if (PictureWarmthValueText is not null) PictureWarmthValueText.Text = $"{Math.Round(PictureWarmthSlider.Value):+0;-0;0}";
        if (PictureSharpnessValueText is not null) PictureSharpnessValueText.Text = $"{Math.Round(PictureSharpnessSlider.Value):0}";
        if (!IsLoaded || (_originalPictureBitmap is null && _enhancedPictureBitmap is null))
        {
            return;
        }
        _pictureAdjustTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
        _pictureAdjustTimer.Stop();
        _pictureAdjustTimer.Tick -= OnPictureAdjustTimerTick;
        _pictureAdjustTimer.Tick += OnPictureAdjustTimerTick;
        _pictureAdjustTimer.Start();
    }

    private void OnPictureAdjustTimerTick(object? sender, EventArgs e)
    {
        _pictureAdjustTimer?.Stop();
        BitmapSource? src = GetActivePictureBaseBitmap();
        if (src is null)
        {
            return;
        }
        double shadows = PictureShadowsSlider.Value;
        double warmth = PictureWarmthSlider.Value;
        double sharp = PictureSharpnessSlider.Value;
        if (Math.Abs(shadows) < 0.5 && Math.Abs(warmth) < 0.5 && Math.Abs(sharp) < 0.5)
        {
            PictureMainImage.Source = src;
            return;
        }

        PictureMainImage.Source = ApplyQuickLightAndColor(src, shadows, warmth, sharp, previewMaxDim: 1200);
    }

    private static BitmapSource ApplyQuickLightAndColor(BitmapSource source, double shadows, double warmth, double sharpness, int previewMaxDim)
    {
        BitmapSource work = source;
        if (previewMaxDim > 0 && Math.Max(source.PixelWidth, source.PixelHeight) > previewMaxDim)
        {
            double scale = previewMaxDim / (double)Math.Max(source.PixelWidth, source.PixelHeight);
            work = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        }

        FormatConvertedBitmap bgra = new(work, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        byte[] pixels = new byte[h * stride];
        bgra.CopyPixels(pixels, stride, 0);

        double shadowGain = shadows / 100.0 * 0.55;
        double rWarm = 1.0 + Math.Max(0, warmth) / 100.0 * 0.30;
        double bWarm = 1.0 + Math.Max(0, -warmth) / 100.0 * 0.30;
        if (warmth > 0) bWarm = Math.Max(0.75, 1.0 - warmth / 100.0 * 0.20);
        if (warmth < 0) rWarm = Math.Max(0.75, 1.0 + warmth / 100.0 * 0.20);

        byte[] output = new byte[pixels.Length];
        Buffer.BlockCopy(pixels, 0, output, 0, pixels.Length);

        for (int i = 0; i < output.Length; i += 4)
        {
            double b = pixels[i] / 255.0;
            double g = pixels[i + 1] / 255.0;
            double r = pixels[i + 2] / 255.0;

            if (shadowGain > 0)
            {
                double luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                double lift = Math.Pow(1.0 - luma, 2.2) * shadowGain;
                r = Math.Min(1.0, r + lift);
                g = Math.Min(1.0, g + lift);
                b = Math.Min(1.0, b + lift);
            }

            r = Math.Clamp(r * rWarm, 0.0, 1.0);
            b = Math.Clamp(b * bWarm, 0.0, 1.0);

            output[i] = (byte)(b * 255.0);
            output[i + 1] = (byte)(g * 255.0);
            output[i + 2] = (byte)(r * 255.0);
        }

        if (sharpness > 1.0 && w > 2 && h > 2)
        {
            double k = sharpness / 100.0 * 0.85;
            byte[] copy = (byte[])output.Clone();
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * stride;
                for (int x = 1; x < w - 1; x++)
                {
                    int idx = row + x * 4;
                    for (int c = 0; c < 3; c++)
                    {
                        double center = copy[idx + c];
                        double avg = (copy[idx - 4 + c] + copy[idx + 4 + c] + copy[idx - stride + c] + copy[idx + stride + c]) * 0.25;
                        output[idx + c] = (byte)Math.Clamp(center + (center - avg) * k, 0, 255);
                    }
                }
            }
        }

        WriteableBitmap wb = new(w, h, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), output, stride, 0);
        wb.Freeze();
        return wb;
    }

    private void PictureStripExif_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPicturePath is not { } path || !File.Exists(path))
        {
            ShowToast("Open a photo first.", null);
            return;
        }
        try
        {
            string outPath = ExifStripService.StripToCopy(path);
            RememberCopy(outPath, "EXIF stripped");
            ShowToast($"Privacy info stripped: {Path.GetFileName(outPath)}", outPath);
        }
        catch (Exception ex)
        {
            ShowToast($"Could not strip metadata: {ex.Message}", null);
        }
    }

    private void PictureSaveCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPicturePath is not { } path || _originalPictureBitmap is null)
        {
            ShowToast("Open a photo first.", null);
            return;
        }
        try
        {
            BitmapSource baseSrc = _enhancedPictureBitmap is not null
                ? PictureBlendService.Blend(_originalPictureBitmap, _enhancedPictureBitmap, PictureStrengthSlider.Value / 100.0)
                : _originalPictureBitmap;
            BitmapSource finalImg = Math.Abs(PictureShadowsSlider.Value) > 0.5 ||
                                    Math.Abs(PictureWarmthSlider.Value) > 0.5 ||
                                    Math.Abs(PictureSharpnessSlider.Value) > 0.5
                ? ApplyQuickLightAndColor(baseSrc, PictureShadowsSlider.Value, PictureWarmthSlider.Value, PictureSharpnessSlider.Value, previewMaxDim: 0)
                : baseSrc;

            if (_pictureRotationDeg != 0)
            {
                finalImg = new TransformedBitmap(finalImg, new RotateTransform(_pictureRotationDeg));
            }

            string dir = Path.GetDirectoryName(path) ?? string.Empty;
            string stem = Path.GetFileNameWithoutExtension(path);
            string target = Path.Combine(dir, $"{stem} (edited).png");
            for (int n = 2; File.Exists(target); n++)
            {
                target = Path.Combine(dir, $"{stem} (edited {n}).png");
            }

            using FileStream fs = File.Create(target);
            PngBitmapEncoder enc = new();
            enc.Frames.Add(BitmapFrame.Create(finalImg));
            enc.Save(fs);
            RememberCopy(target, "Edited photo");
            LoadPictureFilmstrip(path);
            ShowToast($"Saved copy: {Path.GetFileName(target)}", target);
        }
        catch (Exception ex)
        {
            ShowToast($"Could not save photo copy: {ex.Message}", null);
        }
    }

    private async void PictureAiTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }
        if (_currentPicturePath is not { } path || !File.Exists(path) || _originalPictureBitmap is null)
        {
            ShowToast("Open a photo first.", null);
            return;
        }

        if (tag == "erase")
        {
            EraseMaskCanvas.Children.Clear();
            EraseMaskCanvas.Width = PictureMainImage.ActualWidth > 10 ? PictureMainImage.ActualWidth : _originalPictureBitmap.PixelWidth;
            EraseMaskCanvas.Height = PictureMainImage.ActualHeight > 10 ? PictureMainImage.ActualHeight : _originalPictureBitmap.PixelHeight;
            EraseMaskCanvas.Visibility = Visibility.Visible;
            EraseToolbar.Visibility = Visibility.Visible;
            PictureCompareToggleBtn.Visibility = Visibility.Collapsed;
            PictureBeforeAfter.Visibility = Visibility.Collapsed;
            PictureScrollViewer.Visibility = Visibility.Visible;
            return;
        }

        await RunPictureAiPythonToolAsync(tag, path, maskPath: null);
    }

    private void EraseMaskCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _erasePainting = true;
        _eraseLastPt = e.GetPosition(EraseMaskCanvas);
        EraseMaskCanvas.CaptureMouse();
        DrawEraseDot(_eraseLastPt);
    }

    private void EraseMaskCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_erasePainting || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }
        Point p = e.GetPosition(EraseMaskCanvas);
        Line line = new()
        {
            X1 = _eraseLastPt.X,
            Y1 = _eraseLastPt.Y,
            X2 = p.X,
            Y2 = p.Y,
            Stroke = new SolidColorBrush(Color.FromArgb(0xB8, 0xE6, 0xBC, 0x6A)),
            StrokeThickness = 24,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        EraseMaskCanvas.Children.Add(line);
        _eraseLastPt = p;
    }

    private void EraseMaskCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_erasePainting)
        {
            _erasePainting = false;
            EraseMaskCanvas.ReleaseMouseCapture();
        }
    }

    private void DrawEraseDot(Point p)
    {
        Ellipse dot = new()
        {
            Width = 24,
            Height = 24,
            Fill = new SolidColorBrush(Color.FromArgb(0xB8, 0xE6, 0xBC, 0x6A))
        };
        Canvas.SetLeft(dot, p.X - 12);
        Canvas.SetTop(dot, p.Y - 12);
        EraseMaskCanvas.Children.Add(dot);
    }

    private void PictureCancelErase_Click(object sender, RoutedEventArgs e)
    {
        EraseMaskCanvas.Children.Clear();
        EraseMaskCanvas.Visibility = Visibility.Collapsed;
        EraseToolbar.Visibility = Visibility.Collapsed;
    }

    private async void PictureCopyText_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPicturePath is not { } path || !File.Exists(path))
        {
            ShowToast("Open a picture first.", null);
            return;
        }
        PictureCopyTextBtn.IsEnabled = false;
        try
        {
            ActionStatusText.Text = "Reading text from photo locally…";
            OcrResult res = await OcrService.RecognizeAsync(path);
            if (string.IsNullOrWhiteSpace(res.Text))
            {
                ShowToast("No text found in this picture.", null);
                ActionStatusText.Text = "No text found";
                return;
            }
            Clipboard.SetText(res.Text);
            ShowToast($"Copied {res.Text.Length} chars ({res.Lines.Count} lines) to clipboard.", null);
            ActionStatusText.Text = $"Copied {res.Lines.Count} line(s) via RapidOCR";
        }
        catch (Exception ex)
        {
            ShowToast($"OCR failed: {ex.Message}", null);
        }
        finally
        {
            PictureCopyTextBtn.IsEnabled = true;
        }
    }

    private async void PictureApplyErase_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPicturePath is not { } path || _originalPictureBitmap is null || EraseMaskCanvas.Children.Count == 0)
        {
            ShowToast("Paint over an area on the photo first.", null);
            return;
        }

        string maskTemp = Path.Combine(Path.GetTempPath(), $"lowbeam_mask_{Guid.NewGuid():N}.png");
        try
        {
            int cw = Math.Max(1, (int)Math.Round(EraseMaskCanvas.ActualWidth));
            int ch = Math.Max(1, (int)Math.Round(EraseMaskCanvas.ActualHeight));
            RenderTargetBitmap rtb = new(cw, ch, 96, 96, PixelFormats.Pbgra32);
            EraseMaskCanvas.Background = Brushes.Black;
            EraseMaskCanvas.UpdateLayout();
            rtb.Render(EraseMaskCanvas);
            using (FileStream fs = File.Create(maskTemp))
            {
                PngBitmapEncoder enc = new();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                enc.Save(fs);
            }

            EraseMaskCanvas.Children.Clear();
            EraseMaskCanvas.Visibility = Visibility.Collapsed;
            EraseToolbar.Visibility = Visibility.Collapsed;

            await RunPictureAiPythonToolAsync("erase", path, maskTemp);
        }
        finally
        {
            EraseMaskCanvas.Background = Brushes.Transparent;
            try { if (File.Exists(maskTemp)) File.Delete(maskTemp); } catch (IOException) { }
        }
    }

    private async Task RunPictureAiPythonToolAsync(string tag, string inputPath, string? maskPath)
    {
        string pythonExe = File.Exists(LowbeamPaths.VisionPython)
            ? LowbeamPaths.VisionPython
            : Path.Combine(LowbeamPaths.ToolsRoot, "enhance_venv", "Scripts", "python.exe");
        if (!File.Exists(pythonExe))
        {
            ShowToast("Vision Python environment is not set up on this PC.", null);
            return;
        }

        string pulseDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "PULSE");
        bool hasPulseWeights = File.Exists(Path.Combine(pulseDir, "4xLocalSRPhoto_PULSE-96x12.onnx"))
            || File.Exists(Path.Combine(pulseDir, "4xLocalSRPhoto_PULSE-64x8.onnx"));
        bool useFastPulse = tag == "upscale" &&
            PictureUpscaleFastRadio?.IsChecked == true &&
            File.Exists(LowbeamPaths.PulseUpscaleScript) &&
            hasPulseWeights;
        string? upscaleModel = null;
        if (tag == "upscale" && !useFastPulse)
        {
            string upscaleDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "Upscale");
            if (Directory.Exists(upscaleDir))
            {
                upscaleModel = Directory.EnumerateFiles(upscaleDir, "*.pth")
                    .Concat(Directory.EnumerateFiles(upscaleDir, "*.safetensors"))
                    .FirstOrDefault();
            }
        }

        string realEsrganExe = Path.Combine(LowbeamPaths.ToolsRoot, "realesrgan", "realesrgan-ncnn-vulkan.exe");
        bool useRealEsrganFallback = tag == "upscale" && !useFastPulse && upscaleModel is null && File.Exists(realEsrganExe);

        int kandinskyScale = PictureKandinskyScale4Radio?.IsChecked == true ? 4 : (PictureKandinskyScale1Radio?.IsChecked == true ? 1 : 2);
        int kandinskyCreativity = (int)Math.Round(PictureKandinskyCreativitySlider?.Value ?? 2);
        string kandinskyModelDir = Path.Combine(LowbeamPaths.AppDataRoot, "Components", "Models", "KandinskySR");
        string kandinskyWeights = Path.Combine(kandinskyModelDir, "Kandinsky-ImageSR-2.0-x1-Q8_0.gguf");

        (string label, string suffix, string scriptPath, string[] extraArgs) = tag switch
        {
            "cutout" => ("Remove Background (BiRefNet)", "no background", LowbeamPaths.BiRefNetScript, Array.Empty<string>()),
            "upscale" when useFastPulse => ("Fast 4× Upscale (PULSE)", "upscaled 4x", LowbeamPaths.PulseUpscaleScript, ["--variant", "m"]),
            "upscale" => ("Make Bigger & Sharper", "upscaled", LowbeamPaths.SpandrelUpscaleScript, upscaleModel is not null ? ["--model", upscaleModel] : Array.Empty<string>()),
            "kandinsky" => ($"Kandinsky {kandinskyScale}× Rescue (C{kandinskyCreativity})", $"kandinsky {kandinskyScale}x", LowbeamPaths.KandinskySrScript, ["--scale", kandinskyScale.ToString(System.Globalization.CultureInfo.InvariantCulture), "--creativity", kandinskyCreativity.ToString(System.Globalization.CultureInfo.InvariantCulture), "--model-dir", kandinskyModelDir]),
            "erase" => ("Erase Object (LaMa)", "erased", LowbeamPaths.LamaInpaintScript, ["--mask", maskPath ?? ""]),
            "faces" => ("Fix Blurry Faces", "faces", LowbeamPaths.PmrfFacesScript, Array.Empty<string>()),
            "clean" => ("Clean Grain & Blur (Restormer)", "clean", Path.Combine(LowbeamPaths.ToolsRoot, "enhance_wrappers", "restormer.py"), ["--task", "Real_Denoising"]),
            "deblur" => ("Fix Motion Blur (Restormer)", "deblurred", Path.Combine(LowbeamPaths.ToolsRoot, "enhance_wrappers", "restormer.py"), ["--task", "Motion_Deblurring"]),
            "colour" => ("Colorize Photo (DDColor)", "coloured", Path.Combine(LowbeamPaths.ToolsRoot, "enhance_wrappers", "ddcolor.py"), Array.Empty<string>()),
            _ => throw new ArgumentException($"Unknown tool: {tag}")
        };

        if (!useRealEsrganFallback && !File.Exists(scriptPath))
        {
            ShowToast($"Missing script: {Path.GetFileName(scriptPath)}", null);
            return;
        }
        if (tag == "kandinsky" && !File.Exists(kandinskyWeights))
        {
            ShowToast("Kandinsky ImageSR 2.0 weights are not installed in Components\\Models\\KandinskySR.", null);
            return;
        }
        if (tag == "upscale" && !useFastPulse && upscaleModel is null && !useRealEsrganFallback)
        {
            ShowToast("No upscale model or Real-ESRGAN binary found on this PC.", null);
            return;
        }

        string dir = Path.GetDirectoryName(inputPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(inputPath);
        string outPath = Path.Combine(dir, $"{stem} ({suffix}).png");
        for (int n = 2; File.Exists(outPath); n++)
        {
            outPath = Path.Combine(dir, $"{stem} ({suffix} {n}).png");
        }

        string tempIn = Path.Combine(Path.GetTempPath(), $"lowbeam_pic_in_{Guid.NewGuid():N}.png");
        try
        {
            using (FileStream fs = File.Create(tempIn))
            {
                PngBitmapEncoder enc = new();
                enc.Frames.Add(BitmapFrame.Create(_originalPictureBitmap!));
                enc.Save(fs);
            }

            await GpuJobCoordinator.Shared.EnqueueAsync(
                label,
                Path.GetFileName(inputPath),
                async (ctx, ct) =>
                {
                    ctx.ReportProgress(15, "Running on GPU…");
                    ProcessStartInfo psi = useRealEsrganFallback
                        ? new()
                        {
                            FileName = realEsrganExe,
                            WorkingDirectory = Path.GetDirectoryName(realEsrganExe) ?? LowbeamPaths.RepoRoot,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        }
                        : new()
                        {
                            FileName = pythonExe,
                            WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? LowbeamPaths.RepoRoot,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        };
                    List<string> args = useRealEsrganFallback
                        ? ["-i", tempIn, "-o", outPath, "-n", "realesrgan-x4plus", "-s", "2"]
                        : [scriptPath, "--input", tempIn, "--output", outPath, .. extraArgs];
                    foreach (string a in args)
                    {
                        psi.ArgumentList.Add(a);
                    }

                    using Process p = new() { StartInfo = psi };
                    if (!p.Start())
                    {
                        throw new InvalidOperationException("Failed to start AI worker.");
                    }
                    ctx.TrackProcess(p);
                    Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
                    Task outTask = Task.Run(async () =>
                    {
                        while (await p.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
                        {
                            if (line.StartsWith("PROGRESS=", StringComparison.Ordinal))
                            {
                                string rest = line["PROGRESS=".Length..];
                                int bar = rest.IndexOf('|');
                                string numPart = bar >= 0 ? rest[..bar] : rest;
                                string detail = bar >= 0 ? rest[(bar + 1)..] : "Running on GPU…";
                                if (double.TryParse(numPart, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pct))
                                {
                                    ctx.ReportProgress(pct, detail);
                                }
                            }
                        }
                    }, CancellationToken.None);
                    await p.WaitForExitAsync(ct);
                    await outTask;
                    string err = await errTask;
                    ctx.UntrackProcess(p);
                    if (p.ExitCode != 0 || !File.Exists(outPath))
                    {
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"{label} failed." : err.Trim());
                    }
                    ctx.ReportProgress(100, "Done");
                    return outPath;
                });

            _currentEnhancedPicturePath = outPath;
            _enhancedPictureBitmap = LoadBitmapWithFfmpegFallback(outPath, maxWidth: 0);
            if (_enhancedPictureBitmap is not null && _originalPictureBitmap is not null)
            {
                _pictureHoldingOriginal = false;
                _pictureBlendCache = PictureBlendCache.Create(_originalPictureBitmap, _enhancedPictureBitmap);
                _syncingPictureStrength = true;
                try
                {
                    PictureStrengthSlider.Value = 100;
                    PictureStrengthValueText.Text = "100%";
                }
                finally
                {
                    _syncingPictureStrength = false;
                }
                PictureBeforeAfter.OriginalSource = PictureBlendService.AlignToSize(
                    _originalPictureBitmap, _enhancedPictureBitmap.PixelWidth, _enhancedPictureBitmap.PixelHeight);
                PictureBeforeAfter.EnhancedSource = _enhancedPictureBitmap;
                PictureBeforeAfter.EnhancedLabel = tag == "kandinsky"
                    ? $"Kandinsky {kandinskyScale}× (C{kandinskyCreativity})"
                    : "Restored";
                PictureRestoreBar.Visibility = Visibility.Visible;
                PictureCompareToggleBtn.Visibility = Visibility.Visible;
                _pictureCompareMode = true;
                PictureBeforeAfter.Visibility = Visibility.Visible;
                PictureScrollViewer.Visibility = Visibility.Collapsed;
                PictureCompareToggleBtn.Content = "Single View";
                PictureMainImage.Source = _enhancedPictureBitmap;
            }
            RememberCopy(outPath, label);
            LoadPictureFilmstrip(inputPath);
            ShowToast($"Ready: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException)
        {
            ShowToast($"{label} cancelled.", null);
        }
        catch (Exception ex)
        {
            ShowToast($"{label}: {ex.Message}", null);
        }
        finally
        {
            try { if (File.Exists(tempIn)) File.Delete(tempIn); } catch (IOException) { }
        }
    }

    internal static string FormatKandinskyCreativityLabel(int level) => level switch
    {
        <= 0 => "0 · Strict",
        <= 2 => $"{level} · Safe Faces",
        <= 4 => $"{level} · Balanced",
        <= 6 => $"{level} · Rich",
        _ => $"{level} · Extreme"
    };

    private void PictureKandinskyCreativity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PictureKandinskyCreativityText is not null)
        {
            PictureKandinskyCreativityText.Text = FormatKandinskyCreativityLabel((int)Math.Round(e.NewValue));
        }
    }
}
