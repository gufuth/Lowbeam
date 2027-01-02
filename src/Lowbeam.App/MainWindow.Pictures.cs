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
    private List<string> _pictureSequence = [];
    private string? _currentPicturePath;
    private string? _currentEnhancedPicturePath;
    private BitmapSource? _originalPictureBitmap;
    private BitmapSource? _enhancedPictureBitmap;
    private PictureBlendCache? _pictureBlendCache;
    private string _activeEnhancedLabel = "Restored";
    private bool _pictureHoldingOriginal;
    private bool _syncingPictureStrength;
    private int _pictureRotationDeg;
    private double _pictureZoomFactor; // 0 = Fit to window, >0 = explicit scale factor
    private bool _pictureCompareMode;
    private bool _picturePanning;
    private Point _picturePanStartPt;
    private double _picturePanStartH;
    private double _picturePanStartV;
    private bool _erasePainting;
    private double _eraseBrushSize = 24;
    private readonly Stack<List<UIElement>> _eraseStrokeHistory = new();
    private List<UIElement>? _activeEraseStroke;
    private Point _eraseLastPt;
    private DispatcherTimer? _pictureAdjustTimer;
    private CancellationTokenSource? _pictureRenderCts;
    private int _pictureRenderGen;
    private bool _pictureFilmstripSyncing;
    private string? _pictureFilmstripDir;
    private bool _pictureFilmstripIsExplicit;
    private CancellationTokenSource? _pictureFilmstripCts;

    private void OpenPictureInPicturesMode(string imagePath, IReadOnlyList<string>? explicitSelection = null, bool preserveCurrentSequence = false)
    {
        if (!File.Exists(imagePath))
        {
            return;
        }

        _pictureAiCts?.Cancel();
        _engine?.Pause();
        _currentPicturePath = Path.GetFullPath(imagePath);
        _currentEnhancedPicturePath = null;
        _enhancedPictureBitmap = null;
        _pictureBlendCache = null;
        _activeEnhancedLabel = "Restored";
        _pictureHoldingOriginal = false;
        _pictureRotationDeg = 0;
        _pictureZoomFactor = 0;
        _pictureCompareMode = false;
        PictureBeforeAfter.SetRotation(0);
        PictureBeforeAfter.ResetZoom();
        ApplyPictureTransform();
        PictureRestoreBar.Visibility = Visibility.Collapsed;
        PictureCompareToggleBtn.Visibility = Visibility.Collapsed;
        PictureBeforeAfter.Visibility = Visibility.Collapsed;
        PictureScrollViewer.Visibility = Visibility.Visible;
        _eraseStrokeHistory.Clear();
        EraseMaskCanvas.Children.Clear();
        EraseMaskCanvas.Visibility = Visibility.Collapsed;
        EraseToolbar.Visibility = Visibility.Collapsed;

        SwitchMode(AppMode.Pictures);

        _originalPictureBitmap = LoadBitmapWithFfmpegFallback(_currentPicturePath, maxWidth: 0);
        if (_originalPictureBitmap is null)
        {
            PictureEmptyState.Visibility = Visibility.Visible;
            PictureCheckerBackdrop.Visibility = Visibility.Collapsed;
            PicturesMetaText.Text = "Could not decode image";
            ShowToast("Could not open that image format.", null);
            return;
        }

        PictureEmptyState.Visibility = Visibility.Collapsed;
        PictureCheckerBackdrop.Visibility = Visibility.Visible;
        PictureMainImage.Source = _originalPictureBitmap;
        PictureShadowsSlider.Value = 0;
        PictureWarmthSlider.Value = 0;
        if (PictureTintSlider is not null) PictureTintSlider.Value = 0;
        PictureSharpnessSlider.Value = 0;

        LoadPictureFilmstrip(_currentPicturePath, explicitSelection, forceReload: false, preserveCurrentSequence: preserveCurrentSequence);
        UpdatePictureMeta();
        RefreshPictureNavButtons();
    }

    internal static string FormatPictureMeta(
        int indexZeroBased,
        int totalCount,
        int origW,
        int origH,
        int? enhW,
        int? enhH,
        string ext,
        long fileBytes)
    {
        string pos = indexZeroBased >= 0 && totalCount > 0 ? $"Photo {indexZeroBased + 1} of {totalCount} · " : string.Empty;
        string dims = enhW is > 0 && enhH is > 0 && (enhW.Value != origW || enhH.Value != origH)
            ? $"{origW}×{origH} → {enhW.Value}×{enhH.Value}"
            : $"{origW}×{origH}";
        string extPart = string.IsNullOrWhiteSpace(ext) ? string.Empty : $" · {ext.TrimStart('.').ToUpperInvariant()}";
        string sizePart = fileBytes >= 1_048_576
            ? $" · {fileBytes / 1_048_576.0:0.0} MB"
            : fileBytes > 0 ? $" · {Math.Max(1, fileBytes / 1024)} KB" : string.Empty;
        return $"{pos}{dims}{extPart}{sizePart}";
    }

    private void UpdatePictureMeta()
    {
        if (_originalPictureBitmap is null || _currentPicturePath is null)
        {
            PicturesMetaText.Text = "No photo open";
            return;
        }
        int idx = -1;
        for (int i = 0; i < _pictureSequence.Count; i++)
        {
            if (string.Equals(_pictureSequence[i], _currentPicturePath, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        long len = 0;
        try { len = new FileInfo(_currentPicturePath).Length; } catch (IOException) { }
        PicturesMetaText.Text = FormatPictureMeta(
            idx,
            _pictureSequence.Count,
            _originalPictureBitmap.PixelWidth,
            _originalPictureBitmap.PixelHeight,
            _enhancedPictureBitmap?.PixelWidth,
            _enhancedPictureBitmap?.PixelHeight,
            Path.GetExtension(_currentPicturePath),
            len);
        TopBarFilenameText.Text = Path.GetFileName(_currentPicturePath);
    }

    private void RefreshPictureNavButtons()
    {
        bool show = _originalPictureBitmap is not null && _pictureSequence.Count > 1;
        if (PicturePrevBtn is not null) PicturePrevBtn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (PictureNextBtn is not null) PictureNextBtn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadPictureFilmstrip(
        string currentPath,
        IReadOnlyList<string>? explicitSelection = null,
        bool forceReload = false,
        bool preserveCurrentSequence = false)
    {
        string normalizedCurrent = Path.GetFullPath(currentPath);
        string? dir = Path.GetDirectoryName(normalizedCurrent);
        bool hasExplicit = explicitSelection is { Count: > 0 };

        if (!forceReload && preserveCurrentSequence && _pictureSequence.Count > 0 &&
            _pictureSequence.Contains(normalizedCurrent, StringComparer.OrdinalIgnoreCase))
        {
            for (int i = 0; i < _pictureFilmstrip.Count; i++)
            {
                if (string.Equals(_pictureFilmstrip[i].FilePath, normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                {
                    _pictureFilmstripSyncing = true;
                    try
                    {
                        PicturesFilmstrip.SelectedIndex = i;
                        PicturesFilmstrip.ScrollIntoView(_pictureFilmstrip[i]);
                    }
                    finally
                    {
                        _pictureFilmstripSyncing = false;
                    }
                    return;
                }
            }
        }
        else if (!forceReload && !hasExplicit && !_pictureFilmstripIsExplicit &&
                 !string.IsNullOrWhiteSpace(dir) &&
                 string.Equals(_pictureFilmstripDir, dir, StringComparison.OrdinalIgnoreCase) &&
                 _pictureSequence.Contains(normalizedCurrent, StringComparer.OrdinalIgnoreCase))
        {
            for (int i = 0; i < _pictureFilmstrip.Count; i++)
            {
                if (string.Equals(_pictureFilmstrip[i].FilePath, normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                {
                    _pictureFilmstripSyncing = true;
                    try
                    {
                        PicturesFilmstrip.SelectedIndex = i;
                        PicturesFilmstrip.ScrollIntoView(_pictureFilmstrip[i]);
                    }
                    finally
                    {
                        _pictureFilmstripSyncing = false;
                    }
                    return;
                }
            }
        }
        else if (forceReload && preserveCurrentSequence && _pictureSequence.Count > 0)
        {
            // Keep the active explicit or folder sequence intact and rebuild the thumbnail window.
        }
        else if (hasExplicit)
        {
            _pictureSequence = explicitSelection!
                .Where(f => File.Exists(f) && MediaRegistry.IsImage(f))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            _pictureFilmstripIsExplicit = true;
            _pictureFilmstripDir = dir;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                return;
            }
            _pictureSequence = MediaFolderNavigator.GetSiblingFiles(normalizedCurrent, MediaRegistry.IsImage).ToList();
            _pictureFilmstripIsExplicit = false;
            _pictureFilmstripDir = dir;
        }

        if (_pictureSequence.Count == 0)
        {
            return;
        }

        const int maxThumbnails = 500;
        string[] files;
        if (_pictureSequence.Count <= maxThumbnails)
        {
            files = [.. _pictureSequence];
        }
        else
        {
            int curIdx = _pictureSequence.FindIndex(p => string.Equals(p, normalizedCurrent, StringComparison.OrdinalIgnoreCase));
            int start = curIdx < 0 ? 0 : Math.Clamp(curIdx - (maxThumbnails / 2), 0, _pictureSequence.Count - maxThumbnails);
            files = _pictureSequence.Skip(start).Take(maxThumbnails).ToArray();
        }
        _pictureFilmstripCts?.Cancel();
        CancellationTokenSource cts = new();
        _pictureFilmstripCts = cts;
        CancellationToken ct = cts.Token;

        _pictureFilmstripSyncing = true;
        try
        {
            _pictureFilmstrip.Clear();
            PicturesFilmstrip.ItemsSource = _pictureFilmstrip;
        }
        finally
        {
            _pictureFilmstripSyncing = false;
        }

        _ = Task.Run(async () =>
        {
            const int batchSize = 8;
            List<PictureFilmstripEntry> batch = new(batchSize);
            foreach (string f in files)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }
                BitmapSource? thumb = LoadBitmapWithFfmpegFallback(f, maxWidth: 160);
                if (thumb is not null)
                {
                    batch.Add(new PictureFilmstripEntry(f, thumb));
                }
                if (batch.Count >= batchSize)
                {
                    List<PictureFilmstripEntry> flush = [.. batch];
                    batch.Clear();
                    await Dispatcher.BeginInvoke(() => AppendFilmstripBatch(flush, currentPath, ct));
                }
            }
            if (batch.Count > 0 && !ct.IsCancellationRequested)
            {
                await Dispatcher.BeginInvoke(() => AppendFilmstripBatch(batch, currentPath, ct));
            }
        }, ct);
    }

    private void AppendFilmstripBatch(List<PictureFilmstripEntry> batch, string currentPath, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return;
        }
        _pictureFilmstripSyncing = true;
        try
        {
            foreach (PictureFilmstripEntry entry in batch)
            {
                _pictureFilmstrip.Add(entry);
                if (string.Equals(entry.FilePath, currentPath, StringComparison.OrdinalIgnoreCase))
                {
                    PicturesFilmstrip.SelectedItem = entry;
                    PicturesFilmstrip.ScrollIntoView(entry);
                }
            }
        }
        finally
        {
            _pictureFilmstripSyncing = false;
        }
        UpdatePictureMeta();
        RefreshPictureNavButtons();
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
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".dng" or ".cr2" or ".cr3" or ".nef" or ".arw" or ".raf" or ".orf" or ".rw2"
                    && File.Exists(LowbeamPaths.VisionPython) && File.Exists(LowbeamPaths.RawDecodeScript))
                {
                    ProcessStartInfo rawPsi = new()
                    {
                        FileName = LowbeamPaths.VisionPython,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true
                    };
                    rawPsi.ArgumentList.Add(LowbeamPaths.RawDecodeScript);
                    rawPsi.ArgumentList.Add("--input");
                    rawPsi.ArgumentList.Add(path);
                    rawPsi.ArgumentList.Add("--output");
                    rawPsi.ArgumentList.Add(tmp);
                    if (maxWidth > 0)
                    {
                        rawPsi.ArgumentList.Add("--max-width");
                        rawPsi.ArgumentList.Add(maxWidth.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    using Process? rawProc = Process.Start(rawPsi);
                    rawProc?.WaitForExit(20_000);
                }

                if (!File.Exists(tmp))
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
                }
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
            OpenPictureInPicturesMode(entry.FilePath, preserveCurrentSequence: true);
        }
    }

    private void ApplyPictureTransform()
    {
        if (PictureMainImage is null)
        {
            return;
        }
        if (_pictureZoomFactor <= 0.001)
        {
            PictureScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            PictureScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            PictureMainImage.Stretch = Stretch.Uniform;
            PictureMainImage.LayoutTransform = _pictureRotationDeg == 0
                ? Transform.Identity
                : new RotateTransform(_pictureRotationDeg);
            if (PictureZoomToggleBtn is not null)
            {
                PictureZoomToggleBtn.Content = "Zoom 100%";
            }
            PictureScrollViewer.Cursor = Cursors.Arrow;
            return;
        }

        PictureScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        PictureScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        PictureMainImage.Stretch = Stretch.None;
        TransformGroup group = new();
        if (_pictureRotationDeg != 0)
        {
            group.Children.Add(new RotateTransform(_pictureRotationDeg));
        }
        group.Children.Add(new ScaleTransform(_pictureZoomFactor, _pictureZoomFactor));
        PictureMainImage.LayoutTransform = group;
        if (PictureZoomToggleBtn is not null)
        {
            PictureZoomToggleBtn.Content = $"{Math.Round(_pictureZoomFactor * 100)}% (Fit)";
        }
        PictureScrollViewer.Cursor = EraseMaskCanvas.Visibility == Visibility.Visible ? Cursors.Cross : Cursors.Hand;
    }

    private void PictureRotate_Click(object sender, RoutedEventArgs e)
    {
        if (_originalPictureBitmap is null)
        {
            return;
        }
        _pictureRotationDeg = (_pictureRotationDeg + 90) % 360;
        PictureBeforeAfter.SetRotation(_pictureRotationDeg);
        ApplyPictureTransform();
    }

    private void PictureZoomToggle_Click(object sender, RoutedEventArgs e)
    {
        _pictureZoomFactor = _pictureZoomFactor > 0.001 ? 0 : 1.0;
        ApplyPictureTransform();
    }

    private void PictureScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_originalPictureBitmap is null || _pictureCompareMode)
        {
            return;
        }
        double current = _pictureZoomFactor > 0.001
            ? _pictureZoomFactor
            : Math.Min(
                Math.Max(1.0, PictureScrollViewer.ViewportWidth) / Math.Max(1.0, _originalPictureBitmap.PixelWidth),
                Math.Max(1.0, PictureScrollViewer.ViewportHeight) / Math.Max(1.0, _originalPictureBitmap.PixelHeight));
        double factor = e.Delta > 0 ? 1.15 : (1.0 / 1.15);
        _pictureZoomFactor = Math.Clamp(current * factor, 0.25, 8.0);
        ApplyPictureTransform();
        e.Handled = true;
    }

    private void PictureScrollViewer_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_pictureZoomFactor <= 0.001 || EraseMaskCanvas.Visibility == Visibility.Visible || _pictureCompareMode)
        {
            return;
        }
        _picturePanning = true;
        _picturePanStartPt = e.GetPosition(PictureScrollViewer);
        _picturePanStartH = PictureScrollViewer.HorizontalOffset;
        _picturePanStartV = PictureScrollViewer.VerticalOffset;
        PictureScrollViewer.CaptureMouse();
    }

    private void PictureScrollViewer_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_picturePanning || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }
        Point cur = e.GetPosition(PictureScrollViewer);
        PictureScrollViewer.ScrollToHorizontalOffset(_picturePanStartH - (cur.X - _picturePanStartPt.X));
        PictureScrollViewer.ScrollToVerticalOffset(_picturePanStartV - (cur.Y - _picturePanStartPt.Y));
    }

    private void PictureScrollViewer_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_picturePanning)
        {
            _picturePanning = false;
            if (PictureScrollViewer.IsMouseCaptured)
            {
                PictureScrollViewer.ReleaseMouseCapture();
            }
        }
    }

    private void StepPicture(int delta)
    {
        if (_pictureSequence.Count <= 1)
        {
            return;
        }
        int cur = _currentPicturePath is null
            ? -1
            : _pictureSequence.FindIndex(p => string.Equals(p, _currentPicturePath, StringComparison.OrdinalIgnoreCase));
        if (cur < 0) cur = 0;
        int next = ((cur + delta) % _pictureSequence.Count + _pictureSequence.Count) % _pictureSequence.Count;
        OpenPictureInPicturesMode(_pictureSequence[next], preserveCurrentSequence: true);
    }

    private void PicturePrev_Click(object sender, RoutedEventArgs e) => StepPicture(-1);

    private void PictureNext_Click(object sender, RoutedEventArgs e) => StepPicture(+1);

    private void PictureInspectorTab_Changed(object sender, RoutedEventArgs e)
    {
        if (PictureRestoreTabContent is null || PictureEditTabContent is null)
        {
            return;
        }
        bool restore = PictureTabRestore.IsChecked == true;
        PictureRestoreTabContent.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
        PictureEditTabContent.Visibility = restore ? Visibility.Collapsed : Visibility.Visible;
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

    private void RenderActivePictureVisual()
    {
        BitmapSource? baseSrc = GetActivePictureBaseBitmap();
        if (baseSrc is null)
        {
            return;
        }

        double shadows = PictureShadowsSlider.Value;
        double warmth = PictureWarmthSlider.Value;
        double tint = PictureTintSlider?.Value ?? 0;
        double sharp = PictureSharpnessSlider.Value;
        bool needsPixelPass = Math.Abs(shadows) >= 0.5 || Math.Abs(warmth) >= 0.5 || Math.Abs(tint) >= 0.5 || Math.Abs(sharp) >= 0.5;
        if (!needsPixelPass)
        {
            _pictureRenderCts?.Cancel();
            ApplyRenderedPictureToUi(baseSrc);
            return;
        }

        int gen = Interlocked.Increment(ref _pictureRenderGen);
        _pictureRenderCts?.Cancel();
        _pictureRenderCts?.Dispose();
        CancellationTokenSource cts = new();
        _pictureRenderCts = cts;
        BitmapSource frozenBase = baseSrc;
        if (!frozenBase.IsFrozen && frozenBase.CanFreeze) frozenBase.Freeze();

        _ = Task.Run(() => ApplyQuickLightAndColor(frozenBase, shadows, warmth, sharp, previewMaxDim: 1200, tint: tint), cts.Token)
            .ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && !cts.IsCancellationRequested && gen == _pictureRenderGen)
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (gen == _pictureRenderGen)
                        {
                            ApplyRenderedPictureToUi(t.Result);
                        }
                    });
                }
            }, TaskScheduler.Default);
    }

    private void ApplyRenderedPictureToUi(BitmapSource rendered)
    {
        PictureMainImage.Source = rendered;
        if (_enhancedPictureBitmap is not null)
        {
            int pct = (int)Math.Round(PictureStrengthSlider.Value);
            PictureStrengthValueText.Text = $"{pct}%";
            PictureBeforeAfter.EnhancedLabel = _pictureHoldingOriginal
                ? "Original (peek)"
                : pct >= 100 ? _activeEnhancedLabel : $"{_activeEnhancedLabel} · {pct}%";
            PictureBeforeAfter.EnhancedSource = rendered;
        }
    }

    private void RefreshPictureStrengthDisplay()
    {
        if (_enhancedPictureBitmap is null || _originalPictureBitmap is null)
        {
            return;
        }
        RenderActivePictureVisual();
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

    private void PictureCommitRestore_Click(object sender, RoutedEventArgs e)
    {
        BitmapSource? current = BuildFinalPictureBitmap();
        if (current is null)
        {
            return;
        }
        _originalPictureBitmap = current;
        _currentEnhancedPicturePath = null;
        _enhancedPictureBitmap = null;
        _pictureBlendCache = null;
        _activeEnhancedLabel = "Restored";
        _pictureHoldingOriginal = false;
        _pictureCompareMode = false;
        _pictureRotationDeg = 0;
        ApplyPictureTransform();
        PictureRestoreBar.Visibility = Visibility.Collapsed;
        PictureCompareToggleBtn.Visibility = Visibility.Collapsed;
        PictureBeforeAfter.Visibility = Visibility.Collapsed;
        PictureScrollViewer.Visibility = Visibility.Visible;
        PictureShadowsSlider.Value = 0;
        PictureWarmthSlider.Value = 0;
        if (PictureTintSlider is not null) PictureTintSlider.Value = 0;
        PictureSharpnessSlider.Value = 0;
        PictureMainImage.Source = current;
        UpdatePictureMeta();
        ShowToast("Applied as new working base — chain another tool or Save Copy anytime.", null);
    }

    private void PictureResetRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_originalPictureBitmap is null)
        {
            return;
        }
        _currentEnhancedPicturePath = null;
        _enhancedPictureBitmap = null;
        _pictureBlendCache = null;
        _activeEnhancedLabel = "Restored";
        _pictureHoldingOriginal = false;
        _pictureCompareMode = false;
        PictureRestoreBar.Visibility = Visibility.Collapsed;
        PictureCompareToggleBtn.Visibility = Visibility.Collapsed;
        PictureBeforeAfter.Visibility = Visibility.Collapsed;
        PictureScrollViewer.Visibility = Visibility.Visible;
        RenderActivePictureVisual();
        UpdatePictureMeta();
        ActionStatusText.Text = "Reverted to original photo";
    }

    private void PictureAdjustReset_Click(object sender, RoutedEventArgs e)
    {
        PictureShadowsSlider.Value = 0;
        PictureWarmthSlider.Value = 0;
        if (PictureTintSlider is not null) PictureTintSlider.Value = 0;
        PictureSharpnessSlider.Value = 0;
        if (PictureShadowsValueText is not null) PictureShadowsValueText.Text = "0";
        if (PictureWarmthValueText is not null) PictureWarmthValueText.Text = "0";
        if (PictureTintValueText is not null) PictureTintValueText.Text = "0";
        if (PictureSharpnessValueText is not null) PictureSharpnessValueText.Text = "0";
        RenderActivePictureVisual();
    }

    private void PictureAdjustSlider_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider)
        {
            slider.Value = 0;
        }
    }

    private void PictureAdjustSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PictureShadowsValueText is not null) PictureShadowsValueText.Text = $"{Math.Round(PictureShadowsSlider.Value):0}";
        if (PictureWarmthValueText is not null) PictureWarmthValueText.Text = $"{Math.Round(PictureWarmthSlider.Value):+0;-0;0}";
        if (PictureTintValueText is not null && PictureTintSlider is not null) PictureTintValueText.Text = $"{Math.Round(PictureTintSlider.Value):+0;-0;0}";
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
        RenderActivePictureVisual();
    }

    private static BitmapSource ApplyQuickLightAndColor(BitmapSource source, double shadows, double warmth, double sharpness, int previewMaxDim, double tint = 0)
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
        double gTint = 1.0 - (tint / 100.0 * 0.28);
        double rbTint = 1.0 + (tint / 100.0 * 0.14);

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

            r = Math.Clamp(r * rWarm * rbTint, 0.0, 1.0);
            g = Math.Clamp(g * gTint, 0.0, 1.0);
            b = Math.Clamp(b * bWarm * rbTint, 0.0, 1.0);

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

    private BitmapSource? BuildFinalPictureBitmap()
    {
        if (_originalPictureBitmap is null)
        {
            return null;
        }
        BitmapSource baseSrc = _enhancedPictureBitmap is not null
            ? PictureBlendService.Blend(_originalPictureBitmap, _enhancedPictureBitmap, PictureStrengthSlider.Value / 100.0)
            : _originalPictureBitmap;
        double pTint = PictureTintSlider?.Value ?? 0;
        BitmapSource finalImg = Math.Abs(PictureShadowsSlider.Value) > 0.5 ||
                                Math.Abs(PictureWarmthSlider.Value) > 0.5 ||
                                Math.Abs(pTint) > 0.5 ||
                                Math.Abs(PictureSharpnessSlider.Value) > 0.5
            ? ApplyQuickLightAndColor(baseSrc, PictureShadowsSlider.Value, PictureWarmthSlider.Value, PictureSharpnessSlider.Value, previewMaxDim: 0, tint: pTint)
            : baseSrc;

        if (_pictureRotationDeg != 0)
        {
            finalImg = new TransformedBitmap(finalImg, new RotateTransform(_pictureRotationDeg));
        }
        if (finalImg.CanFreeze && !finalImg.IsFrozen)
        {
            finalImg.Freeze();
        }
        return finalImg;
    }

    private void PictureAutoColorFix_Click(object sender, RoutedEventArgs e)
    {
        BitmapSource? baseSrc = GetActivePictureBaseBitmap();
        if (baseSrc is null)
        {
            ShowToast("Open a photo first.", null);
            return;
        }
        ColorCastResult res = ColorCastAnalyzer.AnalyzeBitmap(baseSrc);
        PictureWarmthSlider.Value = Math.Clamp(res.SuggestedTemp, -100, 100);
        if (PictureTintSlider is not null)
        {
            PictureTintSlider.Value = Math.Clamp(res.SuggestedTint, -100, 100);
        }
        ShowToast(res.Summary, null);
    }

    private void PictureCopyImage_Click(object sender, RoutedEventArgs e)
    {
        BitmapSource? finalImg = BuildFinalPictureBitmap();
        if (finalImg is null)
        {
            ShowToast("Open a photo first.", null);
            return;
        }
        Clipboard.SetImage(finalImg);
        ShowToast("Copied photo to clipboard.", null);
    }

    private async void PictureSaveCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPicturePath is not { } path || _originalPictureBitmap is null)
        {
            ShowToast("Open a photo first.", null);
            return;
        }
        if (PictureSaveCopyBtn is not null) PictureSaveCopyBtn.IsEnabled = false;
        try
        {
            BitmapSource origSnap = _originalPictureBitmap;
            if (origSnap.CanFreeze && !origSnap.IsFrozen) origSnap.Freeze();
            BitmapSource? enhSnap = _enhancedPictureBitmap;
            if (enhSnap is not null && enhSnap.CanFreeze && !enhSnap.IsFrozen) enhSnap.Freeze();
            double strength = (PictureStrengthSlider?.Value ?? 100.0) / 100.0;
            double shadows = PictureShadowsSlider.Value;
            double warmth = PictureWarmthSlider.Value;
            double tint = PictureTintSlider?.Value ?? 0;
            double sharp = PictureSharpnessSlider.Value;
            int rotDeg = _pictureRotationDeg;
            bool hasAlphaCutout = string.Equals(_activeEnhancedLabel, "Cutout", StringComparison.OrdinalIgnoreCase);

            string srcExt = Path.GetExtension(path).ToLowerInvariant();
            string saveExt = hasAlphaCutout ? ".png" : srcExt switch
            {
                ".jpg" or ".jpeg" => ".jpg",
                ".webp" => ".webp",
                _ => ".png"
            };

            string dir = Path.GetDirectoryName(path) ?? string.Empty;
            string stem = Path.GetFileNameWithoutExtension(path);
            string target = Path.Combine(dir, $"{stem} (edited){saveExt}");
            for (int n = 2; File.Exists(target); n++)
            {
                target = Path.Combine(dir, $"{stem} (edited {n}){saveExt}");
            }

            ActionStatusText.Text = $"Saving {Path.GetFileName(target)} (preserving format & EXIF)…";
            await Task.Run(() =>
            {
                BitmapSource baseSrc = enhSnap is not null
                    ? PictureBlendService.Blend(origSnap, enhSnap, strength)
                    : origSnap;
                BitmapSource finalImg = Math.Abs(shadows) > 0.5 || Math.Abs(warmth) > 0.5 || Math.Abs(tint) > 0.5 || Math.Abs(sharp) > 0.5
                    ? ApplyQuickLightAndColor(baseSrc, shadows, warmth, sharp, previewMaxDim: 0, tint: tint)
                    : baseSrc;
                if (rotDeg != 0)
                {
                    TransformedBitmap tb = new(finalImg, new RotateTransform(rotDeg));
                    tb.Freeze();
                    finalImg = tb;
                }
                SavePictureAtomicPreserveFormatAndExif(finalImg, path, target, saveExt);
            });

            RememberCopy(target, "Edited photo");
            RefreshPictureFilmstripAfterOutput(path, target);
            ActionStatusText.Text = $"Saved copy: {Path.GetFileName(target)}";
            ShowToast($"Saved copy (format & EXIF preserved): {Path.GetFileName(target)}", target);
        }
        catch (Exception ex)
        {
            ShowToast($"Could not save photo copy: {ex.Message}", null);
        }
        finally
        {
            if (PictureSaveCopyBtn is not null) PictureSaveCopyBtn.IsEnabled = true;
        }
    }

    internal static void SavePictureAtomicPreserveFormatAndExif(
        BitmapSource finalImg, string sourcePath, string targetPath, string saveExt)
    {
        string dir = Path.GetDirectoryName(targetPath) ?? string.Empty;
        string partTarget = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(targetPath) + ".part" + saveExt);
        string tempPng = Path.Combine(Path.GetTempPath(), $"lowbeam_save_{Guid.NewGuid():N}.png");
        try
        {
            if (File.Exists(partTarget)) File.Delete(partTarget);

            // Preserve EXIF + ICC via Pillow when saving JPEG/WebP/PNG and vision python is available
            if (saveExt is ".jpg" or ".jpeg" or ".webp" && File.Exists(LowbeamPaths.VisionPython))
            {
                using (FileStream fs = File.Create(tempPng))
                {
                    PngBitmapEncoder png = new();
                    png.Frames.Add(BitmapFrame.Create(finalImg));
                    png.Save(fs);
                }
                string pyCode = "import sys, os; from PIL import Image; " +
                    "src, tmp_in, out_p = sys.argv[1], sys.argv[2], sys.argv[3]; " +
                    "im = Image.open(tmp_in); kw = {}; " +
                    "ext = os.path.splitext(out_p)[1].lower(); " +
                    "im = im.convert('RGB') if ext in ('.jpg', '.jpeg') else im; " +
                    "kw.update({'quality': 95, 'subsampling': 0} if ext in ('.jpg', '.jpeg') else ({'quality': 94} if ext == '.webp' else {})); " +
                    "orig = Image.open(src) if os.path.isfile(src) else None; " +
                    "(kw.__setitem__('exif', orig.info['exif']) if orig and 'exif' in orig.info else None); " +
                    "(kw.__setitem__('icc_profile', orig.info['icc_profile']) if orig and 'icc_profile' in orig.info else None); " +
                    "(orig.close() if orig else None); im.save(out_p, **kw)";
                ProcessStartInfo psi = new()
                {
                    FileName = LowbeamPaths.VisionPython,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                foreach (string a in new[] { "-I", "-c", pyCode, sourcePath, tempPng, partTarget }) psi.ArgumentList.Add(a);
                using Process? p = Process.Start(psi);
                if (p is not null)
                {
                    _ = p.StandardError.ReadToEnd();
                    p.WaitForExit(15_000);
                }
                if (File.Exists(partTarget) && new FileInfo(partTarget).Length > 128)
                {
                    File.Move(partTarget, targetPath, overwrite: false);
                    return;
                }
            }

            // Native WPF fallback (JPEG Q95 with cloned BitmapMetadata or PNG)
            using (FileStream fs = File.Create(partTarget))
            {
                BitmapMetadata? meta = null;
                if (saveExt is ".jpg" or ".jpeg" && File.Exists(sourcePath))
                {
                    try
                    {
                        using FileStream origFs = File.OpenRead(sourcePath);
                        BitmapDecoder dec = BitmapDecoder.Create(origFs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                        if (dec.Frames.Count > 0 && dec.Frames[0].Metadata is BitmapMetadata m)
                        {
                            meta = m.Clone() as BitmapMetadata;
                        }
                    }
                    catch { }
                }

                BitmapEncoder enc = saveExt is ".jpg" or ".jpeg"
                    ? new JpegBitmapEncoder { QualityLevel = 95 }
                    : new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(finalImg, null, meta, null));
                enc.Save(fs);
            }
            File.Move(partTarget, targetPath, overwrite: false);
        }
        finally
        {
            try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }
            try { if (File.Exists(partTarget)) File.Delete(partTarget); } catch { }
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
            _eraseStrokeHistory.Clear();
            EraseMaskCanvas.Children.Clear();
            // Reset zoom/rotation preview alignment so brush strokes map pixel-accurately to source image dimensions
            double w = PictureMainImage.ActualWidth > 10 ? PictureMainImage.ActualWidth : _originalPictureBitmap.PixelWidth;
            double h = PictureMainImage.ActualHeight > 10 ? PictureMainImage.ActualHeight : _originalPictureBitmap.PixelHeight;
            EraseMaskCanvas.Width = w;
            EraseMaskCanvas.Height = h;
            EraseMaskCanvas.LayoutTransform = PictureMainImage.LayoutTransform;
            EraseMaskCanvas.Visibility = Visibility.Visible;
            EraseToolbar.Visibility = Visibility.Visible;
            PictureCompareToggleBtn.Visibility = Visibility.Collapsed;
            PictureBeforeAfter.Visibility = Visibility.Collapsed;
            PictureScrollViewer.Visibility = Visibility.Visible;
            return;
        }

        await RunPictureAiPythonToolAsync(tag, path, maskPath: null);
    }

    private void EraseBrushSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _eraseBrushSize = Math.Clamp(Math.Round(e.NewValue), 8, 96);
        if (EraseBrushSizeText is not null)
        {
            EraseBrushSizeText.Text = $"{(int)_eraseBrushSize}px";
        }
    }

    private void PictureUndoErase_Click(object sender, RoutedEventArgs e)
    {
        if (_eraseStrokeHistory.Count == 0)
        {
            return;
        }
        List<UIElement> last = _eraseStrokeHistory.Pop();
        foreach (UIElement el in last)
        {
            EraseMaskCanvas.Children.Remove(el);
        }
    }

    private void PictureClearErase_Click(object sender, RoutedEventArgs e)
    {
        _eraseStrokeHistory.Clear();
        EraseMaskCanvas.Children.Clear();
    }

    private void EraseMaskCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _erasePainting = true;
        _eraseLastPt = e.GetPosition(EraseMaskCanvas);
        _activeEraseStroke = [];
        _eraseStrokeHistory.Push(_activeEraseStroke);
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
            StrokeThickness = _eraseBrushSize,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        EraseMaskCanvas.Children.Add(line);
        _activeEraseStroke?.Add(line);
        _eraseLastPt = p;
    }

    private void EraseMaskCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_erasePainting)
        {
            _erasePainting = false;
            _activeEraseStroke = null;
            EraseMaskCanvas.ReleaseMouseCapture();
        }
    }

    private void DrawEraseDot(Point p)
    {
        double sz = _eraseBrushSize;
        Ellipse dot = new()
        {
            Width = sz,
            Height = sz,
            Fill = new SolidColorBrush(Color.FromArgb(0xB8, 0xE6, 0xBC, 0x6A))
        };
        Canvas.SetLeft(dot, p.X - (sz / 2.0));
        Canvas.SetTop(dot, p.Y - (sz / 2.0));
        EraseMaskCanvas.Children.Add(dot);
        _activeEraseStroke?.Add(dot);
    }

    private void PictureCancelErase_Click(object sender, RoutedEventArgs e)
    {
        _eraseStrokeHistory.Clear();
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

    private async Task RunPictureAiPythonToolAsync(string tag, string inputPath, string? maskPath, CancellationToken? externalCancellation = null, bool rethrowOnFailure = false)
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
        string promptEditText = (PicturePromptEditBox?.Text ?? string.Empty).Trim();
        double promptGuidance = Math.Round(PicturePromptFidelitySlider?.Value ?? 1.6, 1);

        (string label, string suffix, string scriptPath, string[] extraArgs) = tag switch
        {
            "cutout" => ("Remove Background (BiRefNet)", "no background", LowbeamPaths.BiRefNetScript, Array.Empty<string>()),
            "upscale" when useFastPulse => ("Fast 4× Upscale (PULSE)", "upscaled 4x", LowbeamPaths.PulseUpscaleScript, ["--variant", "m"]),
            "upscale" => ("Make Bigger & Sharper", "upscaled", LowbeamPaths.SpandrelUpscaleScript, upscaleModel is not null ? ["--model", upscaleModel] : Array.Empty<string>()),
            "kandinsky" => ($"Kandinsky {kandinskyScale}× Rescue (C{kandinskyCreativity})", $"kandinsky {kandinskyScale}x", LowbeamPaths.KandinskySrScript, ["--scale", kandinskyScale.ToString(System.Globalization.CultureInfo.InvariantCulture), "--creativity", kandinskyCreativity.ToString(System.Globalization.CultureInfo.InvariantCulture), "--model-dir", kandinskyModelDir]),
            "prompt_edit" => ("Edit Photo by Prompt (OmniGen)", "ai edit", LowbeamPaths.PhotoPromptEditScript, ["--prompt", promptEditText, "--img-guidance", promptGuidance.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), "--steps", "20"]),
            "erase" => ("Erase Object (LaMa)", "erased", LowbeamPaths.LamaInpaintScript, ["--mask", maskPath ?? ""]),
            "faces" => ("Fix Blurry Faces", "faces", LowbeamPaths.PmrfFacesScript, Array.Empty<string>()),
            "clean" => ("Clean Grain & Blur (Restormer)", "clean", LowbeamPaths.RestormerScript, ["--task", "Real_Denoising"]),
            "deblur" => ("Fix Motion Blur (Restormer)", "deblurred", LowbeamPaths.RestormerScript, ["--task", "Motion_Deblurring"]),
            "colour" => ("Colorize Photo (DDColor)", "coloured", LowbeamPaths.DdColorScript, Array.Empty<string>()),
            _ => throw new ArgumentException($"Unknown tool: {tag}")
        };

        if (!useRealEsrganFallback && !File.Exists(scriptPath))
        {
            ShowToast($"Missing script: {Path.GetFileName(scriptPath)}", null);
            return;
        }
        if (tag == "prompt_edit" && EnhanceCopyService.FindOmniGenModelDir() is null)
        {
            ShowToast("OmniGen local photo editor weights are not installed in Components\\Models\\OmniGen.", null);
            return;
        }
        if (tag == "kandinsky" && CloudGpuService.IsCloudEnabledAndReady())
        {
            await RunPictureCloudOffloadAsync(
                "kandinsky",
                $"Kandinsky {kandinskyScale}× Rescue (Cloud Colab)",
                inputPath,
                new Dictionary<string, object> { ["scale"] = kandinskyScale, ["creativity"] = kandinskyCreativity });
            return;
        }
        if (tag == "kandinsky" && !File.Exists(kandinskyWeights))
        {
            ShowToast("Kandinsky ImageSR 2.0 weights are not installed locally — enable Cloud GPU (Colab) or install weights.", null);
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
        string? busyReason = null;
        if (_pictureAiCts is not null || !TryBeginGpuWorkflow(label, out busyReason))
        {
            ShowToast(busyReason ?? "Another GPU job is already running. One graphics-card job at a time.", null);
            return;
        }
        // Close Erase brush canvas cleanly if user launches another AI tool (like OmniGen Prompt Edit).
        if (tag != "erase")
        {
            _eraseStrokeHistory.Clear();
            if (EraseMaskCanvas is not null)
            {
                EraseMaskCanvas.Children.Clear();
                EraseMaskCanvas.Visibility = Visibility.Collapsed;
            }
            if (EraseToolbar is not null) EraseToolbar.Visibility = Visibility.Collapsed;
        }
        using CancellationTokenSource picCts = externalCancellation is CancellationToken extCt
            ? CancellationTokenSource.CreateLinkedTokenSource(extCt)
            : new();
        _pictureAiCts = picCts;
        SetPictureAiButtonsEnabled(false);
        if (PictureAiProgressPanel is not null) PictureAiProgressPanel.Visibility = Visibility.Visible;
        if (!rethrowOnFailure && PictureAiProgressBar is not null)
        {
            PictureAiProgressBar.IsIndeterminate = true;
            PictureAiProgressBar.Value = 0;
        }
        if (!rethrowOnFailure && PictureAiProgressText is not null) PictureAiProgressText.Text = $"{label}…";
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
                            string? rest = null;
                            if (line.StartsWith("PROGRESS=", StringComparison.Ordinal)) rest = line["PROGRESS=".Length..];
                            else if (line.StartsWith("PROGRESS ", StringComparison.Ordinal)) rest = line["PROGRESS ".Length..];
                            if (rest is not null)
                            {
                                int bar = rest.IndexOf('|');
                                string numPart = (bar >= 0 ? rest[..bar] : rest).Trim();
                                string detail = bar >= 0 ? rest[(bar + 1)..].Trim() : "Running on GPU…";
                                if (double.TryParse(numPart, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pct))
                                {
                                    ctx.ReportProgress(pct, detail);
                                    _ = Dispatcher.BeginInvoke(() =>
                                    {
                                        if (PictureAiProgressBar is not null)
                                        {
                                            PictureAiProgressBar.IsIndeterminate = false;
                                            PictureAiProgressBar.Value = Math.Clamp(pct, 0, 100);
                                        }
                                        if (PictureAiProgressText is not null)
                                        {
                                            PictureAiProgressText.Text = $"{Math.Round(pct):0}% · {detail}";
                                        }
                                    });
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
                },
                picCts.Token,
                p => p);

            bool stillSamePhoto = string.Equals(_currentPicturePath, Path.GetFullPath(inputPath), StringComparison.OrdinalIgnoreCase);
            if (stillSamePhoto)
            {
                _currentEnhancedPicturePath = outPath;
                _enhancedPictureBitmap = LoadBitmapWithFfmpegFallback(outPath, maxWidth: 0);
            }
            if (stillSamePhoto && _enhancedPictureBitmap is not null && _originalPictureBitmap is not null)
            {
                _activeEnhancedLabel = tag switch
                {
                    "kandinsky" => $"Kandinsky {kandinskyScale}× (C{kandinskyCreativity})",
                    "prompt_edit" => "OmniGen Prompt Edit",
                    "faces" => "PMRF Faces",
                    "upscale" when useFastPulse => "PULSE 4×",
                    "upscale" => "NomosUni 2×",
                    "cutout" => "Cutout",
                    "erase" => "Erased",
                    "clean" => "Denoised",
                    "deblur" => "Deblurred",
                    "colour" => "Colorized",
                    _ => "Restored"
                };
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
                PictureBeforeAfter.EnhancedLabel = _activeEnhancedLabel;
                PictureRestoreBar.Visibility = Visibility.Visible;
                PictureCompareToggleBtn.Visibility = Visibility.Visible;
                _pictureCompareMode = true;
                PictureBeforeAfter.Visibility = Visibility.Visible;
                PictureScrollViewer.Visibility = Visibility.Collapsed;
                PictureCompareToggleBtn.Content = "Single View";
                RenderActivePictureVisual();
                UpdatePictureMeta();
            }
            RememberCopy(outPath, label);
            RefreshPictureFilmstripAfterOutput(inputPath, outPath);
            ShowToast($"Ready: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException)
        {
            if (rethrowOnFailure) throw;
            ShowToast($"{label} cancelled.", null);
        }
        catch (Exception ex)
        {
            if (rethrowOnFailure) throw;
            ShowToast($"{label}: {ex.Message}", null);
        }
        finally
        {
            _pictureAiCts = null;
            EndGpuWorkflow(label);
            SetPictureAiButtonsEnabled(true);
            if (!rethrowOnFailure && PictureAiProgressPanel is not null) PictureAiProgressPanel.Visibility = Visibility.Collapsed;
            try { if (File.Exists(tempIn)) File.Delete(tempIn); } catch (IOException) { }
            try { if (File.Exists(outPath + ".part.png")) File.Delete(outPath + ".part.png"); } catch (IOException) { }
        }
    }

    private CancellationTokenSource? _pictureAiCts;

    private void PictureAiCancel_Click(object sender, RoutedEventArgs e)
    {
        _pictureAiCts?.Cancel();
        if (PictureAiProgressText is not null) PictureAiProgressText.Text = "Cancelling…";
    }

    private void SetPictureAiButtonsEnabled(bool enabled)
    {
        void ToggleTree(DependencyObject? root)
        {
            if (root is null) return;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is Button btn && btn != PictureAiCancelBtn && (btn.Tag is string || btn == PictureCopyTextBtn || btn == PicturePromptEditRunBtn))
                {
                    btn.IsEnabled = enabled;
                }
                else
                {
                    ToggleTree(child);
                }
            }
        }
        ToggleTree(PictureRestoreTabContent);
        ToggleTree(PictureEditTabContent);
        if (PicturePrevBtn is not null) PicturePrevBtn.IsEnabled = enabled && _pictureSequence.Count > 1;
        if (PictureNextBtn is not null) PictureNextBtn.IsEnabled = enabled && _pictureSequence.Count > 1;
        if (PicturesFilmstrip is not null) PicturesFilmstrip.IsEnabled = enabled;
        if (PictureCommitRestoreBtn is not null) PictureCommitRestoreBtn.IsEnabled = enabled;
        if (enabled) RefreshPictureNavButtons();
    }

    private void RefreshPictureFilmstripAfterOutput(string currentPath, string createdPath)
    {
        if (_pictureFilmstripIsExplicit && _pictureSequence.Count > 0)
        {
            string createdFull = Path.GetFullPath(createdPath);
            string curFull = Path.GetFullPath(currentPath);
            if (File.Exists(createdFull) && !_pictureSequence.Contains(createdFull, StringComparer.OrdinalIgnoreCase))
            {
                int curIdx = _pictureSequence.FindIndex(p => string.Equals(p, curFull, StringComparison.OrdinalIgnoreCase));
                _pictureSequence.Insert(curIdx >= 0 ? curIdx + 1 : _pictureSequence.Count, createdFull);
            }
            LoadPictureFilmstrip(curFull, forceReload: true, preserveCurrentSequence: true);
            UpdatePictureMeta();
            RefreshPictureNavButtons();
        }
        else
        {
            LoadPictureFilmstrip(currentPath, forceReload: true, preserveCurrentSequence: false);
        }
    }

    internal static string FormatKandinskyCreativityLabel(int level) => level switch
    {
        <= 0 => "0 · Strict",
        <= 2 => $"{level} · Safe Faces",
        <= 5 => $"{level} · Balanced",
        _ => $"{level} · Extreme"
    };

    internal static string FormatKandinskyCreativityHint(int level) => level switch
    {
        <= 2 => "0–2 Strict / Safe Faces: Most accurate to the real person. Hugs the original pixels tightly and avoids inventing new facial features (default: 2).",
        <= 5 => "3–5 Balanced: Crisper pores, hair, and eyes, with mild liberties if the original face is very blurry.",
        _ => "6–8 Extreme: Great for clothing, foliage, or architecture, but bad for real faces — it can invent a sharper, different-looking face."
    };

    private void PictureKandinskyCreativity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int level = (int)Math.Round(e.NewValue);
        if (PictureKandinskyCreativityText is not null)
        {
            PictureKandinskyCreativityText.Text = FormatKandinskyCreativityLabel(level);
            PictureKandinskyCreativityText.Foreground = level >= 6
                ? new SolidColorBrush(Color.FromRgb(0xF2, 0x9C, 0x6B))
                : (Brush)FindResource("PrimaryBrush");
        }
        if (PictureKandinskyCreativityHintText is not null)
        {
            PictureKandinskyCreativityHintText.Text = FormatKandinskyCreativityHint(level);
            PictureKandinskyCreativityHintText.Foreground = level >= 6
                ? new SolidColorBrush(Color.FromRgb(0xF2, 0xB8, 0x9B))
                : (Brush)FindResource("MutedTextBrush");
        }
    }

    private void PicturePromptChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string chip } && PicturePromptEditBox is not null)
        {
            PicturePromptEditBox.Text = chip;
            PicturePromptEditBox.Focus();
            PicturePromptEditBox.CaretIndex = chip.Length;
        }
    }

    private void PicturePromptFidelity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double val = Math.Round(e.NewValue, 1);
        if (PicturePromptFidelityText is not null)
        {
            string tag = val >= 2.0 ? "Strict" : (val >= 1.5 ? "Balanced" : "Creative");
            PicturePromptFidelityText.Text = $"{val:0.0} · {tag}";
        }
    }

    private async void PicturePromptEditRun_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPicturePath is not { } path || _originalPictureBitmap is null)
        {
            ShowToast("Open a picture first.", null);
            return;
        }
        string prompt = (PicturePromptEditBox?.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            ShowToast("Type what you want to change in the photo first.", null);
            return;
        }
        await RunPictureAiPythonToolAsync("prompt_edit", path, null);
    }
}
