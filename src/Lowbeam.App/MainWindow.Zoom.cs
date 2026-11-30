using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle = System.Windows.Shapes.Rectangle;
using Path = System.IO.Path;
using System.Windows.Threading;

namespace Lowbeam.App;

/// <summary>
/// Precise zoom and pan. One panel in the side drawer (the video window is a native surface, so
/// nothing can be drawn over it): presets, a smooth slider, and a still of the current frame where
/// you drag the area you want. On the picture itself: Ctrl+wheel zooms toward the pointer, drag moves
/// the picture, double-click puts it back. The view is remembered per video.
/// </summary>
public partial class MainWindow
{
    private const double MaxZoom = 8.0;
    private const double ZoomStillWidth = 296;

    // The view: zoom factor and the centre of the shown area, as fractions of the whole picture.
    private double _zTargetZoom = 1, _zTargetCx = 0.5, _zTargetCy = 0.5;
    private double _zCurZoom = 1, _zCurCx = 0.5, _zCurCy = 0.5;
    private double _zLastZoom = 2.0;
    private bool _zUiLoading;
    private DispatcherTimer? _zoomGlideTimer;
    private string? _zoomMemoryPath;
    private Dictionary<string, double[]>? _zoomMemory;
    private bool _zoomDragging;
    private bool _zoomDragMoved;
    private bool _zoomPrevDown;
    private POINT _zoomDragLast;
    private Rectangle? _zBox;
    private Rectangle? _zHandle;
    private enum ZoomDragKind { None, Move, Resize, Draw }
    private ZoomDragKind _zDragKind;
    private Point _zDragAnchor;
    private string? _zStillForPath;
    private DispatcherTimer? _zoomPointerTimer;
    private static IntPtr _zoomHook;
    private static ZoomNative.HookProc? _zoomHookProc;

    private bool ZoomOpen => ZoomCard.Visibility == Visibility.Visible;

    // ---------- opening and closing ----------

    private void ShowZoomCard(bool show)
    {
        ZoomCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PictureCard.Visibility = Visibility.Collapsed;
        HideSplitCards();
        QueueCard.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        ZoomButton.Foreground = show || _zCurZoom > 1.001
            ? new SolidColorBrush(Color.FromRgb(0xED, 0xBF, 0x58))
            : new SolidColorBrush(Color.FromRgb(0xA0, 0x9E, 0x9A));
    }

    private void ToggleZoomPanel()
    {
        if (SideDrawer.Visibility == Visibility.Visible && ZoomOpen)
        {
            CloseZoomPanel();
            return;
        }

        CloseLibrary();
        CloseHistory();
        CloseScenes();
        CloseTranscript();
        CloseSettings();
        PictureRailButton.Tag = null;
        ShowZoomCard(true);
        SetDrawerOpen(true);
        EnsureZoomBox();
        _ = RefreshZoomStillAsync();
        SyncZoomUi();
        ActionStatusText.Text = "Precise zoom and pan";
    }

    private void CloseZoomPanel()
    {
        ShowZoomCard(false);
        SetDrawerOpen(false);
    }

    private void CloseZoom_Click(object sender, RoutedEventArgs e) => CloseZoomPanel();

    // ---------- the view maths ----------

    private static double ClampCenter(double c, double zoom)
    {
        double half = 0.5 / Math.Max(1.0, zoom);
        return Math.Clamp(c, half, 1 - half);
    }

    private void ZoomTo(double zoom, double cx, double cy, bool glide = true)
    {
        zoom = Math.Clamp(zoom, 1.0, MaxZoom);
        _zTargetZoom = zoom;
        _zTargetCx = ClampCenter(zoom <= 1.0005 ? 0.5 : cx, zoom);
        _zTargetCy = ClampCenter(zoom <= 1.0005 ? 0.5 : cy, zoom);
        if (zoom > 1.001)
        {
            _zLastZoom = zoom;
        }

        if (!glide)
        {
            _zCurZoom = _zTargetZoom;
            _zCurCx = _zTargetCx;
            _zCurCy = _zTargetCy;
            PushZoomToEngine();
            return;
        }

        _zoomGlideTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _zoomGlideTimer.Tick -= ZoomGlideTick;
        _zoomGlideTimer.Tick += ZoomGlideTick;
        _zoomGlideTimer.Start();
    }

    private void ZoomGlideTick(object? sender, EventArgs e)
    {
        const double k = 0.28;
        double lz = Math.Log(_zCurZoom) + (Math.Log(_zTargetZoom) - Math.Log(_zCurZoom)) * k;
        _zCurZoom = Math.Exp(lz);
        _zCurCx += (_zTargetCx - _zCurCx) * k;
        _zCurCy += (_zTargetCy - _zCurCy) * k;
        bool done = Math.Abs(_zCurZoom - _zTargetZoom) < 0.004 && Math.Abs(_zCurCx - _zTargetCx) < 0.0004 && Math.Abs(_zCurCy - _zTargetCy) < 0.0004;
        if (done)
        {
            _zCurZoom = _zTargetZoom;
            _zCurCx = _zTargetCx;
            _zCurCy = _zTargetCy;
            _zoomGlideTimer?.Stop();
            SaveZoomMemory();
        }

        PushZoomToEngine();
    }

    private void PushZoomToEngine()
    {
        _zoom = _zCurZoom;
        double f = 1.0 / _zCurZoom;
        double edge = 0.5 * (1 - f);
        _panX = edge < 1e-6 ? 0 : Math.Clamp((_zCurCx - 0.5) / edge, -1, 1);
        _panY = edge < 1e-6 ? 0 : Math.Clamp((_zCurCy - 0.5) / edge, -1, 1);
        ApplyZoom();
        SyncZoomUi();
    }

    // ---------- what ApplyZoom shows ----------

    // Turn and flip: the picture is mirrored left-right first (if _orientFlip), then turned by _orientRot.
    private int _orientRot;
    private bool _orientFlip;

    /// <summary>Picture size as the viewer sees it: width and height swap when turned a quarter.</summary>
    private (int W, int H) ShownSize(EngineSnapshot snap) =>
        _orientRot is 90 or 270 ? (snap.VideoHeight, snap.VideoWidth) : (snap.VideoWidth, snap.VideoHeight);

    private void Orient_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        switch (tag)
        {
            case "right": _orientRot = (_orientRot + 90) % 360; break;
            case "left": _orientRot = (_orientRot + 270) % 360; break;
            case "half": _orientRot = (_orientRot + 180) % 360; break;
            case "mirror": _orientFlip = !_orientFlip; _orientRot = (360 - _orientRot) % 360; break;
            case "upside": _orientFlip = !_orientFlip; _orientRot = (360 - ((_orientRot + 180) % 360)) % 360; break;
            case "transpose": _orientFlip = !_orientFlip; _orientRot = ((270 - _orientRot) % 360 + 360) % 360; break;
            default: _orientRot = 0; _orientFlip = false; break;
        }

        ApplyOrientation();
    }


    private string? _orientSavedPath;
    private bool _orientSaving;

    private async void OrientSave_Click(object sender, RoutedEventArgs e)
    {
        if (_orientSavedPath is { } ready && File.Exists(ready))
        {
            string path = ready;
            _orientSavedPath = null;
            OrientSaveBtn.Content = "Save & Apply";
            await LaunchMediaAsync(path, null, null);
            return;
        }

        if (_orientSaving)
        {
            return;
        }

        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            OrientSaveStatus.Text = "Play a video first.";
            return;
        }

        if (_orientRot == 0 && !_orientFlip)
        {
            OrientSaveStatus.Text = "Turn or flip the picture first, then save.";
            return;
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            OrientSaveStatus.Text = "Saving needs ffmpeg, which is not ready.";
            return;
        }

        string dir = Path.GetDirectoryName(media)!;
        string stem = Path.GetFileNameWithoutExtension(media) + " (turned)";
        string target = Path.Combine(dir, stem + ".mp4");
        for (int n = 2; File.Exists(target); n++)
        {
            target = Path.Combine(dir, $"{stem} {n}.mp4");
        }

        string temp = Path.Combine(dir, "." + Path.GetFileNameWithoutExtension(target) + ".part.mp4");
        string vf = StillFilter().Replace(",scale=592:-2", string.Empty).Replace("scale=592:-2", string.Empty).TrimEnd(',');
        _orientSaving = true;
        OrientSaveBtn.IsEnabled = false;
        OrientSaveStatus.Text = "Saving a copy. This can take a few minutes; the video keeps playing.";
        try
        {
            ProcessStartInfo info = new()
            {
                FileName = ffmpeg.FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-n", "-i", media, "-map", "0:v:0", "-map", "0:a?", "-vf", vf, "-c:v", "libx264", "-crf", "17", "-preset", "medium", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", temp })
            {
                info.ArgumentList.Add(a);
            }

            using Process process = new() { StartInfo = info };
            process.Start();
            Task<string> err = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            string errors = await err;
            if (process.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length < 1024)
            {
                OrientSaveStatus.Text = "Could not save the copy. Your original is untouched.";
                if (File.Exists(temp)) { File.Delete(temp); }
                _ = errors;
                return;
            }

            File.Move(temp, target, overwrite: false);
            _orientSavedPath = target;
            OrientSaveBtn.Content = "Watch the new copy";
            OrientSaveStatus.Text = "Saved next to the original: " + Path.GetFileName(target);
        }
        catch (Exception ex)
        {
            OrientSaveStatus.Text = "Could not save the copy: " + ex.Message;
            try { if (File.Exists(temp)) { File.Delete(temp); } } catch (IOException) { }
        }
        finally
        {
            _orientSaving = false;
            OrientSaveBtn.IsEnabled = true;
        }
    }

    private void ApplyOrientation()
    {
        _engine?.SetOrientation(_orientRot, _orientFlip, false);
        OrientText.Text = (_orientRot, _orientFlip) switch
        {
            (0, false) => "Original framing",
            _ => $"Turned {_orientRot}°" + (_orientFlip ? " and mirrored" : string.Empty)
        };
        ZoomTo(1, 0.5, 0.5, glide: false);
        if (ZoomOpen)
        {
            _ = RefreshZoomStillAsync();
        }
    }

    private string ZoomInfoLine()
    {
        EngineSnapshot? snap = _engine?.Read();
        if (_zCurZoom <= 1.001)
        {
            return "Whole picture";
        }

        string text = $"{_zCurZoom:0.0}× zoom";
        if (snap is { VideoWidth: > 0, VideoHeight: > 0 })
        {
            (int sw, int sh) = ShownSize(snap);
            int w = (int)Math.Round(sw / _zCurZoom);
            int h = (int)Math.Round(sh / _zCurZoom);
            text += $" · {w}×{h} source pixels shown";
        }

        return text;
    }

    // ---------- the panel ----------

    private void EnsureZoomBox()
    {
        if (_zBox is not null)
        {
            return;
        }

        _zBox = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0xED, 0xBF, 0x58)),
            StrokeThickness = 2,
            Fill = new SolidColorBrush(Color.FromArgb(0x30, 0xED, 0xBF, 0x58)),
            IsHitTestVisible = false
        };
        _zHandle = new Rectangle
        {
            Width = 14,
            Height = 14,
            Fill = new SolidColorBrush(Color.FromRgb(0xED, 0xBF, 0x58)),
            IsHitTestVisible = false
        };
        ZoomCanvas.Children.Add(_zBox);
        ZoomCanvas.Children.Add(_zHandle);
    }

    private void SyncZoomUi()
    {
        if (!ZoomOpen || _zBox is null)
        {
            ZoomButton.Tag = _zCurZoom <= 1.001 ? "Fit" : $"{_zCurZoom:0.#}×";
            return;
        }

        _zUiLoading = true;
        try
        {
            double w = ZoomCanvas.Width;
            double h = ZoomCanvas.Height;
            double f = 1.0 / _zCurZoom;
            double left = (_zCurCx - f / 2) * w;
            double top = (_zCurCy - f / 2) * h;
            Canvas.SetLeft(_zBox, left);
            Canvas.SetTop(_zBox, top);
            _zBox.Width = Math.Max(4, f * w);
            _zBox.Height = Math.Max(4, f * h);
            _zBox.Visibility = _zCurZoom <= 1.001 ? Visibility.Collapsed : Visibility.Visible;
            if (_zHandle is not null)
            {
                _zHandle.Visibility = _zBox.Visibility;
                Canvas.SetLeft(_zHandle, left + _zBox.Width - 14);
                Canvas.SetTop(_zHandle, top + _zBox.Height - 14);
            }

            ZoomSlider.Value = Math.Log2(_zCurZoom);
            if (!ZoomXBox.IsKeyboardFocused) { ZoomXBox.Text = Math.Round((_zCurCx - f / 2) * 100).ToString(CultureInfo.InvariantCulture); }
            if (!ZoomYBox.IsKeyboardFocused) { ZoomYBox.Text = Math.Round((_zCurCy - f / 2) * 100).ToString(CultureInfo.InvariantCulture); }
            if (!ZoomSizeBox.IsKeyboardFocused) { ZoomSizeBox.Text = Math.Round(f * 100).ToString(CultureInfo.InvariantCulture); }
            ZoomInfoText.Text = ZoomInfoLine();
            ZoomSoftNote.Visibility = _zCurZoom > 3.0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _zUiLoading = false;
        }
    }

    /// <summary>The ffmpeg filter that makes the still match the turned and mirrored picture.</summary>
    private string StillFilter()
    {
        string turn = _orientRot switch
        {
            90 => "transpose=1,",
            180 => "hflip,vflip,",
            270 => "transpose=2,",
            _ => string.Empty
        };
        return (_orientFlip ? "hflip," : string.Empty) + turn + "scale=592:-2";
    }

    private async Task RefreshZoomStillAsync()
    {
        string? media = _ownedMediaPath;
        EngineSnapshot? snap = _engine?.Read();
        if (media is null || snap is not { VideoWidth: > 0, VideoHeight: > 0 } || !File.Exists(media))
        {
            ZoomStillNote.Text = "Play a video first, then pick an area on its still.";
            return;
        }

        ZoomCanvas.Width = ZoomStillWidth;
        (int shownW, int shownH) = ShownSize(snap);
        ZoomCanvas.Height = Math.Round(ZoomStillWidth * shownH / shownW);
        ZoomStillBorder.Width = ZoomCanvas.Width;
        ZoomStillBorder.Height = ZoomCanvas.Height;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready)
            {
                ZoomStillNote.Text = "The still needs ffmpeg, which is not ready. The slider and presets still work.";
                return;
            }

            string temp = Path.Combine(Path.GetTempPath(), "lowbeam_zoomstill_" + Guid.NewGuid().ToString("N") + ".jpg");
            string seconds = (snap.PositionMilliseconds / 1000d).ToString("0.###", CultureInfo.InvariantCulture);
            ProcessStartInfo info = new()
            {
                FileName = ffmpeg.FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-ss", seconds, "-i", media, "-frames:v", "1", "-vf", StillFilter(), "-q:v", "3", temp })
            {
                info.ArgumentList.Add(a);
            }

            using Process process = new() { StartInfo = info };
            process.Start();
            Task<string> err = process.StandardError.ReadToEndAsync();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            await process.WaitForExitAsync(timeout.Token);
            await err;
            if (File.Exists(temp))
            {
                BitmapImage image = new();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(temp);
                image.EndInit();
                image.Freeze();
                ZoomStillImage.Source = image;
                try { File.Delete(temp); } catch (IOException) { }
                _zStillForPath = media;
                ZoomStillNote.Text = "Drag on the picture to choose the area. Drag the box to move it, the corner to resize it.";
            }
            else
            {
                ZoomStillNote.Text = "Could not grab a still. The slider and presets still work.";
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            ZoomStillNote.Text = "Could not grab a still: " + exception.Message;
        }

        SyncZoomUi();
    }

    private void ZoomStill_Click(object sender, RoutedEventArgs e) => _ = RefreshZoomStillAsync();

    private void ZoomPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        EngineSnapshot? snap = _engine?.Read();
        switch (tag)
        {
            case "fit":
                ZoomTo(1, 0.5, 0.5);
                break;
            case "fill":
                {
                    if (snap is not { VideoWidth: > 0, VideoHeight: > 0 } || !TryHostPixels(out double hw, out double hh)) { break; }
                    (int fw, int fh) = ShownSize(snap);
                    double hostA = hw / hh, vidA = (double)fw / fh;
                    double fill = Math.Max(hostA / vidA, vidA / hostA);
                    ZoomTo(fill < 1.02 ? 1.0 : fill, _zTargetCx, _zTargetCy);
                    break;
                }
            case "100":
                {
                    if (snap is not { VideoWidth: > 0, VideoHeight: > 0 } || !TryHostPixels(out double hw, out double hh)) { break; }
                    (int pw, int ph) = ShownSize(snap);
                    double fitW = Math.Min(hw, hh * pw / ph);
                    ZoomTo(Math.Max(1.0, pw / fitW), _zTargetCx, _zTargetCy);
                    break;
                }
            default:
                if (double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
                {
                    ZoomTo(z, _zTargetCx, _zTargetCy);
                }

                break;
        }
    }

    private void ZoomSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_zUiLoading || !IsLoaded)
        {
            return;
        }

        ZoomTo(Math.Pow(2, ZoomSlider.Value), _zTargetCx, _zTargetCy, glide: false);
    }

    private void ZoomFields_Commit(object sender, RoutedEventArgs e)
    {
        if (_zUiLoading)
        {
            return;
        }

        if (!double.TryParse(ZoomSizeBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sizePct) ||
            !double.TryParse(ZoomXBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double xPct) ||
            !double.TryParse(ZoomYBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double yPct))
        {
            SyncZoomUi();
            return;
        }

        double f = Math.Clamp(sizePct / 100.0, 1.0 / MaxZoom, 1.0);
        // Typed values apply at once (no glide) so the other fields never show half-way numbers.
        ZoomTo(1.0 / f, xPct / 100.0 + f / 2, yPct / 100.0 + f / 2, glide: false);
    }

    private DispatcherTimer? _zFieldDebounce;

    /// <summary>Typing or a screen reader setting a value applies after a short pause, no Enter needed.</summary>
    private void ZoomFields_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_zUiLoading || !IsLoaded)
        {
            return;
        }

        _zFieldDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _zFieldDebounce.Stop();
        _zFieldDebounce.Tick -= ZoomFieldsDebounceTick;
        _zFieldDebounce.Tick += ZoomFieldsDebounceTick;
        _zFieldDebounce.Start();
    }

    private void ZoomFieldsDebounceTick(object? sender, EventArgs e)
    {
        _zFieldDebounce?.Stop();
        ZoomFields_Commit(this, new RoutedEventArgs());
    }

    private void ZoomFields_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ZoomFields_Commit(sender, e);
            e.Handled = true;
        }
    }

    // ---------- picking an area on the still ----------

    private void ZoomCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_zBox is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        ZoomCanvas.Focus();
        Point p = e.GetPosition(ZoomCanvas);
        double bl = Canvas.GetLeft(_zBox), bt = Canvas.GetTop(_zBox);
        bool visible = _zBox.Visibility == Visibility.Visible;
        if (visible && p.X >= bl + _zBox.Width - 22 && p.X <= bl + _zBox.Width + 6 && p.Y >= bt + _zBox.Height - 22 && p.Y <= bt + _zBox.Height + 6)
        {
            _zDragKind = ZoomDragKind.Resize;
        }
        else if (visible && p.X >= bl && p.X <= bl + _zBox.Width && p.Y >= bt && p.Y <= bt + _zBox.Height)
        {
            _zDragKind = ZoomDragKind.Move;
            _zDragAnchor = new Point(p.X - (bl + _zBox.Width / 2), p.Y - (bt + _zBox.Height / 2));
        }
        else
        {
            _zDragKind = ZoomDragKind.Draw;
            _zDragAnchor = p;
        }

        ZoomCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void ZoomCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_zDragKind == ZoomDragKind.None || _zBox is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        Point p = e.GetPosition(ZoomCanvas);
        double w = ZoomCanvas.Width, h = ZoomCanvas.Height;
        switch (_zDragKind)
        {
            case ZoomDragKind.Move:
                ZoomTo(_zTargetZoom, (p.X - _zDragAnchor.X) / w, (p.Y - _zDragAnchor.Y) / h, glide: false);
                break;
            case ZoomDragKind.Resize:
                {
                    double left = Canvas.GetLeft(_zBox), top = Canvas.GetTop(_zBox);
                    double f = Math.Clamp(Math.Max((p.X - left) / w, (p.Y - top) / h), 1.0 / MaxZoom, 1.0);
                    ZoomTo(1.0 / f, left / w + f / 2, top / h + f / 2, glide: false);
                    break;
                }
            case ZoomDragKind.Draw:
                {
                    double f = Math.Clamp(Math.Max(Math.Abs(p.X - _zDragAnchor.X) / w, Math.Abs(p.Y - _zDragAnchor.Y) / h), 1.0 / MaxZoom, 1.0);
                    double left = (p.X >= _zDragAnchor.X ? _zDragAnchor.X / w : _zDragAnchor.X / w - f);
                    double top = (p.Y >= _zDragAnchor.Y ? _zDragAnchor.Y / h : _zDragAnchor.Y / h - f);
                    ZoomTo(1.0 / f, left + f / 2, top + f / 2, glide: false);
                    break;
                }
        }
    }

    private void ZoomCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_zDragKind != ZoomDragKind.None)
        {
            // A plain click on empty still (no drag) centres the current zoom there.
            if (_zDragKind == ZoomDragKind.Draw && _zTargetZoom <= 1.001)
            {
                Point p = e.GetPosition(ZoomCanvas);
                if (Math.Abs(p.X - _zDragAnchor.X) < 3 && Math.Abs(p.Y - _zDragAnchor.Y) < 3)
                {
                    ZoomTo(2.0, p.X / ZoomCanvas.Width, p.Y / ZoomCanvas.Height);
                }
            }

            _zDragKind = ZoomDragKind.None;
            ZoomCanvas.ReleaseMouseCapture();
            SaveZoomMemory();
        }
    }

    private void ZoomCanvas_KeyDown(object sender, KeyEventArgs e)
    {
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        double step = 0.02;
        double dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
        double dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
        if (dx == 0 && dy == 0)
        {
            return;
        }

        if (shift)
        {
            double f = Math.Clamp(1.0 / _zTargetZoom + (dx + dy) * 1.5, 1.0 / MaxZoom, 1.0);
            ZoomTo(1.0 / f, _zTargetCx, _zTargetCy);
        }
        else
        {
            ZoomTo(_zTargetZoom, _zTargetCx + dx, _zTargetCy + dy);
        }

        e.Handled = true;
    }

    // ---------- on the picture itself ----------

    private bool TryHostPixels(out double width, out double height)
    {
        width = height = 0;
        if (_videoHost is null || _videoHost.ChildHandle == nint.Zero || !ZoomNative.GetWindowRect(_videoHost.ChildHandle, out RECT r))
        {
            return false;
        }

        width = r.Right - r.Left;
        height = r.Bottom - r.Top;
        return width > 10 && height > 10;
    }

    private bool CursorOverVideo(out double u, out double v, out RECT rect)
    {
        u = v = 0.5;
        rect = default;
        if (_videoHost is null || _videoHost.ChildHandle == nint.Zero || !ZoomNative.GetWindowRect(_videoHost.ChildHandle, out rect) ||
            !ZoomNative.GetCursorPos(out POINT pt))
        {
            return false;
        }

        if (pt.X < rect.Left || pt.X >= rect.Right || pt.Y < rect.Top || pt.Y >= rect.Bottom)
        {
            return false;
        }

        u = (pt.X - rect.Left) / (double)(rect.Right - rect.Left);
        v = (pt.Y - rect.Top) / (double)(rect.Bottom - rect.Top);
        return true;
    }

    /// <summary>Ctrl+wheel: zoom toward the pointer, keeping the spot under it still.</summary>
    private void WheelZoomAtCursor(int delta)
    {
        if (!_embedded || AnyScreenOpen && !ZoomOpen && PictureOpen)
        {
            return;
        }

        if (!CursorOverVideo(out double u, out double v, out _))
        {
            return;
        }

        double oldF = 1.0 / _zTargetZoom;
        double px = _zTargetCx - oldF / 2 + u * oldF;
        double py = _zTargetCy - oldF / 2 + v * oldF;
        double factor = Math.Pow(1.18, delta / 120.0);
        double newZoom = Math.Clamp(_zTargetZoom * factor, 1.0, MaxZoom);
        double newF = 1.0 / newZoom;
        ZoomTo(newZoom, px - u * newF + newF / 2, py - v * newF + newF / 2);
    }

    private double _wheelVolume = -1;
    private DateTime _wheelVolumeAt = DateTime.MinValue;

    /// <summary>Wheel over the picture: scroll up raises the volume, scroll down lowers it (5 per notch).</summary>
    private async void WheelVolume(int delta)
    {
        if (_lastReport?.Status != ProbeStatus.Ready || !VolumeSlider.IsEnabled)
        {
            return;
        }

        // Keep counting from our own number while the wheel is spinning; re-read the slider after a pause.
        if (_wheelVolume < 0 || (DateTime.UtcNow - _wheelVolumeAt).TotalMilliseconds > 1500)
        {
            _wheelVolume = VolumeSlider.Value;
        }

        _wheelVolumeAt = DateTime.UtcNow;
        _wheelVolume = Math.Clamp(_wheelVolume + delta / 120.0 * 5, 0, 100);
        int volume = (int)Math.Round(_wheelVolume);
        _engine?.SetVolume(volume);
        ActionStatusText.Text = $"Volume {volume}%";
        _syncingControls = true;
        try { VolumeSlider.Value = volume; } finally { _syncingControls = false; }
        await ExecuteControlAsync(new ControlRequest(ControlKind.Volume, volume));
    }

    private void EnsureZoomPointer()
    {
        if (_zoomPointerTimer is not null)
        {
            return;
        }

        _zoomPointerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _zoomPointerTimer.Tick += (_, _) => ZoomPointerTick();
        _zoomPointerTimer.Start();

        // Low-level hook: sees the wheel even though the picture is a native window.
        if (_zoomHook == IntPtr.Zero)
        {
            _zoomHookProc = (code, wParam, lParam) =>
            {
                // Plain wheel over the picture: volume up/down.
                if (code >= 0 && wParam == (IntPtr)0x020A &&
                    (ZoomNative.GetAsyncKeyState(VkControl) & 0x8000) == 0 && _embedded && !AnyScreenOpen &&
                    ZoomNative.GetForegroundWindow() == new WindowInteropHelper(this).Handle)
                {
                    int volumeData = Marshal.ReadInt32(lParam, 8);
                    int volumeDelta = (short)((volumeData >> 16) & 0xFFFF);
                    if (CursorOverVideo(out _, out _, out _))
                    {
                        Dispatcher.BeginInvoke(() => WheelVolume(volumeDelta));
                        return (IntPtr)1;
                    }
                }

                if (code >= 0 && wParam == (IntPtr)0x020A &&
                    (ZoomNative.GetAsyncKeyState(VkControl) & 0x8000) != 0 && _embedded &&
                    ZoomNative.GetForegroundWindow() == new WindowInteropHelper(this).Handle)
                {
                    int data = Marshal.ReadInt32(lParam, 8);
                    int delta = (short)((data >> 16) & 0xFFFF);
                    if (CursorOverVideo(out _, out _, out _))
                    {
                        Dispatcher.BeginInvoke(() => WheelZoomAtCursor(delta));
                        return (IntPtr)1;
                    }
                }

                return ZoomNative.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
            };
            _zoomHook = ZoomNative.SetWindowsHookEx(14, _zoomHookProc, ZoomNative.GetModuleHandle(null), 0);
        }
    }

    private void ZoomPointerTick()
    {
        // Restore or clear the remembered view when a different video starts.
        // Only ask the player for its state when the file actually changed; reading it 60 times a
        // second made seeks and loads hitch.
        EngineSnapshot? snap = _embedded && _ownedMediaPath is { } pending &&
            !string.Equals(pending, _zoomMemoryPath, StringComparison.OrdinalIgnoreCase)
            ? _engine?.Read()
            : null;
        if (_embedded && snap is { VideoWidth: > 0 } && _ownedMediaPath is { } media && !string.Equals(media, _zoomMemoryPath, StringComparison.OrdinalIgnoreCase))
        {
            _zoomMemoryPath = media;
            if (_orientRot != 0 || _orientFlip)
            {
                _orientRot = 0;
                _orientFlip = false;
                _engine?.SetOrientation(0, false, false);
                OrientText.Text = "Original framing";
            }

            LoadZoomMemory();
            string key = ZoomKey(media);
            if (_zoomMemory!.TryGetValue(key, out double[]? saved) && saved.Length == 3 && saved[0] > 1.001)
            {
                ZoomTo(saved[0], saved[1], saved[2], glide: false);
            }
            else if (_zCurZoom > 1.001)
            {
                ZoomTo(1, 0.5, 0.5, glide: false);
            }

            if (ZoomOpen)
            {
                _ = RefreshZoomStillAsync();
            }
        }

        bool down = (ZoomNative.GetAsyncKeyState(0x01) & 0x8000) != 0;
        if (down && !_zoomPrevDown)
        {
            _zoomDragMoved = false;
        }

        _zoomPrevDown = down;
        if (!down)
        {
            _zoomDragging = false;
            return;
        }

        if (_zCurZoom <= 1.001 || !_embedded || ZoomNative.GetForegroundWindow() != new WindowInteropHelper(this).Handle ||
            !CursorOverVideo(out _, out _, out RECT rect) || !ZoomNative.GetCursorPos(out POINT now))
        {
            return;
        }

        if (!_zoomDragging)
        {
            _zoomDragging = true;
            _zoomDragMoved = false;
            _zoomDragLast = now;
            return;
        }

        int dx = now.X - _zoomDragLast.X, dy = now.Y - _zoomDragLast.Y;
        if (dx == 0 && dy == 0)
        {
            return;
        }

        if (Math.Abs(dx) + Math.Abs(dy) > 2)
        {
            _zoomDragMoved = true;
        }

        _zoomDragLast = now;
        double f = 1.0 / _zCurZoom;
        double w = Math.Max(1, rect.Right - rect.Left), h = Math.Max(1, rect.Bottom - rect.Top);
        ZoomTo(_zTargetZoom, _zTargetCx - dx / w * f, _zTargetCy - dy / h * f, glide: false);
    }

    // ---------- keys ----------

    private void ZoomKey(int key)
    {
        switch (key)
        {
            case 0xBB: case 0x6B: // + (also = ), numpad +
                ZoomTo(Math.Min(MaxZoom, _zTargetZoom * 1.25), _zTargetCx, _zTargetCy);
                break;
            case 0xBD: case 0x6D: // -
                ZoomTo(Math.Max(1.0, _zTargetZoom / 1.25), _zTargetCx, _zTargetCy);
                break;
            case 0x30: case 0x60: // 0
                ZoomTo(1, 0.5, 0.5);
                break;
            case 0x5A: // Z: toggle between the whole picture and your last zoom
                if (_zTargetZoom > 1.001) { ZoomTo(1, 0.5, 0.5); } else { ZoomTo(_zLastZoom, _zTargetCx, _zTargetCy); }
                break;
        }
    }

    // ---------- memory per video ----------

    private static string ZoomMemoryFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lowbeam", "zoom_memory.json");

    private static string ZoomKey(string path)
    {
        long size = 0;
        try { size = new FileInfo(path).Length; } catch (IOException) { }
        return path.ToLowerInvariant() + "|" + size.ToString(CultureInfo.InvariantCulture);
    }

    private void LoadZoomMemory()
    {
        if (_zoomMemory is not null)
        {
            return;
        }

        _zoomMemory = new Dictionary<string, double[]>();
        try
        {
            if (File.Exists(ZoomMemoryFile))
            {
                _zoomMemory = JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(ZoomMemoryFile)) ?? new();
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _zoomMemory = new Dictionary<string, double[]>();
        }
    }

    private void SaveZoomMemory()
    {
        if (_zoomMemoryPath is null || _zoomMemory is null)
        {
            return;
        }

        string key = ZoomKey(_zoomMemoryPath);
        if (_zTargetZoom > 1.001)
        {
            _zoomMemory[key] = [_zTargetZoom, _zTargetCx, _zTargetCy];
        }
        else
        {
            _zoomMemory.Remove(key);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ZoomMemoryFile)!);
            string temp = ZoomMemoryFile + ".tmp";
            DurableFile.WriteAllText(temp, JsonSerializer.Serialize(_zoomMemory));
            File.Move(temp, ZoomMemoryFile, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not being able to remember a zoom is harmless.
        }
    }
}

internal struct POINT { public int X; public int Y; }
internal struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

internal static class ZoomNative
{
    internal delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")] internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetModuleHandle(string? name);
}
