using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Lowbeam.App;

internal static class ZoomBoxMath
{
    internal const double MinZoom = 1.0;
    internal const double MaxZoom = 6.0;

    internal static (double Zoom, double Cx, double Cy) RegionToZoom(Rect normBox)
    {
        double w = Math.Clamp(normBox.Width, 1.0 / MaxZoom, 1.0);
        double h = Math.Clamp(normBox.Height, 1.0 / MaxZoom, 1.0);
        double frac = Math.Clamp(Math.Max(w, h), 1.0 / MaxZoom, 1.0);
        double zoom = Math.Clamp(1.0 / frac, MinZoom, MaxZoom);
        double half = 0.5 / zoom;
        double cx = Math.Clamp(normBox.X + (normBox.Width / 2.0), half, 1.0 - half);
        double cy = Math.Clamp(normBox.Y + (normBox.Height / 2.0), half, 1.0 - half);
        return (zoom, cx, cy);
    }

    internal static Rect ZoomToRegion(double zoom, double cx, double cy)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        double frac = 1.0 / zoom;
        double half = frac / 2.0;
        double clampedCx = Math.Clamp(cx, half, 1.0 - half);
        double clampedCy = Math.Clamp(cy, half, 1.0 - half);
        return new Rect(clampedCx - half, clampedCy - half, frac, frac);
    }
}

/// <summary>
/// Borderless transparent WPF Popup floating above VideoSurfaceHost (zero HwndHost airspace bugs).
/// Provides a moveable, resizable square zoom region box directly over the live video stage.
/// </summary>
internal sealed class ZoomBoxOverlay
{
    private static readonly Brush GoldBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xBC, 0x6A));
    private static readonly Brush ShadeBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x12, 0x0E, 0x0C));
    private static readonly Brush PillBg = new SolidColorBrush(Color.FromArgb(0xE6, 0x1B, 0x15, 0x12));
    private static readonly Brush BorderBrush = new SolidColorBrush(Color.FromRgb(0x30, 0x25, 0x1F));

    private readonly FrameworkElement _target;
    private readonly Popup _popup;
    private readonly Canvas _canvas;
    private readonly Rectangle _box;
    private readonly Rectangle[] _handles = new Rectangle[4];
    private readonly TextBlock _badgeText;
    private readonly Button _resetButton;
    private Window? _ownerWindow;

    private Rect _normBox = new(0.25, 0.25, 0.5, 0.5);
    private enum DragMode { None, Move, TopLeft, TopRight, BottomLeft, BottomRight }
    private DragMode _dragMode;
    private Point _dragStart;
    private Rect _dragStartNorm;

    internal event Action<double, double, double>? RegionChanged;
    internal event Action? ResetRequested;

    internal ZoomBoxOverlay(FrameworkElement target)
    {
        _target = target;
        _canvas = new Canvas
        {
            Background = Brushes.Transparent,
            ClipToBounds = true
        };

        _box = new Rectangle
        {
            Stroke = GoldBrush,
            StrokeThickness = 2,
            Fill = ShadeBrush,
            Cursor = Cursors.SizeAll
        };
        _box.MouseLeftButtonDown += OnBoxMouseDown;
        _canvas.Children.Add(_box);

        Cursor[] cursors = [Cursors.SizeNWSE, Cursors.SizeNESW, Cursors.SizeNESW, Cursors.SizeNWSE];
        DragMode[] modes = [DragMode.TopLeft, DragMode.TopRight, DragMode.BottomLeft, DragMode.BottomRight];
        for (int i = 0; i < 4; i++)
        {
            DragMode mode = modes[i];
            Rectangle h = new()
            {
                Width = 10,
                Height = 10,
                Fill = GoldBrush,
                Stroke = BorderBrush,
                StrokeThickness = 1,
                RadiusX = 2,
                RadiusY = 2,
                Cursor = cursors[i]
            };
            h.MouseLeftButtonDown += (s, e) => BeginDrag(mode, e);
            _handles[i] = h;
            _canvas.Children.Add(h);
        }

        _badgeText = new TextBlock
        {
            Text = "2.0×",
            Foreground = GoldBrush,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        _resetButton = new Button
        {
            Content = "Reset / Fit",
            Foreground = Brushes.White,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 11,
            Padding = new Thickness(8, 2, 4, 2),
            Cursor = Cursors.Hand
        };
        _resetButton.Click += (_, _) => ResetRequested?.Invoke();

        StackPanel bar = new() { Orientation = Orientation.Horizontal };
        bar.Children.Add(_badgeText);
        bar.Children.Add(_resetButton);

        Border badge = new()
        {
            Background = PillBg,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 6, 3),
            Child = bar
        };
        _canvas.Children.Add(badge);

        _canvas.MouseMove += OnCanvasMouseMove;
        _canvas.MouseLeftButtonUp += OnCanvasMouseUp;

        _popup = new Popup
        {
            PlacementTarget = target,
            Placement = PlacementMode.Relative,
            AllowsTransparency = true,
            StaysOpen = true,
            Child = _canvas
        };

        _target.SizeChanged += (_, _) => SyncPopupBounds();
    }

    internal bool IsOpen => _popup.IsOpen;

    internal void Show(double zoom, double cx, double cy)
    {
        EnsureOwnerLocationHook();
        _normBox = ZoomBoxMath.ZoomToRegion(zoom, cx, cy);
        if (_normBox.Width > 0.99)
        {
            _normBox = new Rect(0.25, 0.25, 0.5, 0.5);
        }
        SyncPopupBounds();
        _popup.IsOpen = true;
        LayoutBox();
    }

    private void EnsureOwnerLocationHook()
    {
        if (_ownerWindow is not null)
        {
            return;
        }
        _ownerWindow = Window.GetWindow(_target);
        if (_ownerWindow is not null)
        {
            _ownerWindow.LocationChanged += OnOwnerLocationChanged;
        }
    }

    private void OnOwnerLocationChanged(object? sender, EventArgs e)
    {
        if (_popup.IsOpen)
        {
            _popup.HorizontalOffset += 0.001;
            _popup.HorizontalOffset -= 0.001;
        }
    }

    internal void Hide()
    {
        _dragMode = DragMode.None;
        _canvas.ReleaseMouseCapture();
        _popup.IsOpen = false;
    }

    internal void UpdateFromZoom(double zoom, double cx, double cy)
    {
        if (_dragMode != DragMode.None || !_popup.IsOpen)
        {
            return;
        }
        _normBox = zoom <= 1.01 ? new Rect(0.25, 0.25, 0.5, 0.5) : ZoomBoxMath.ZoomToRegion(zoom, cx, cy);
        LayoutBox();
    }

    private void SyncPopupBounds()
    {
        double w = Math.Max(1, _target.ActualWidth);
        double h = Math.Max(1, _target.ActualHeight);
        _popup.Width = w;
        _popup.Height = h;
        _canvas.Width = w;
        _canvas.Height = h;
        if (_popup.IsOpen)
        {
            LayoutBox();
        }
    }

    private void LayoutBox()
    {
        double w = Math.Max(1, _canvas.Width);
        double h = Math.Max(1, _canvas.Height);
        double side = Math.Max(24, Math.Min(_normBox.Width * w, _normBox.Height * h));
        double x = Math.Clamp(_normBox.X * w, 0, Math.Max(0, w - side));
        double y = Math.Clamp(_normBox.Y * h, 0, Math.Max(0, h - side));

        Canvas.SetLeft(_box, x);
        Canvas.SetTop(_box, y);
        _box.Width = side;
        _box.Height = side;

        (double hx, double hy)[] corners =
        [
            (x - 5, y - 5),
            (x + side - 5, y - 5),
            (x - 5, y + side - 5),
            (x + side - 5, y + side - 5)
        ];
        for (int i = 0; i < 4; i++)
        {
            Canvas.SetLeft(_handles[i], corners[i].hx);
            Canvas.SetTop(_handles[i], corners[i].hy);
        }

        if (_canvas.Children[^1] is Border badge)
        {
            Canvas.SetLeft(badge, Math.Clamp(x, 8, Math.Max(8, w - 130)));
            Canvas.SetTop(badge, y > 32 ? y - 28 : Math.Min(h - 28, y + side + 6));
        }

        (double zoom, _, _) = ZoomBoxMath.RegionToZoom(_normBox);
        _badgeText.Text = $"{zoom:0.0}×";
    }

    private void OnBoxMouseDown(object sender, MouseButtonEventArgs e) => BeginDrag(DragMode.Move, e);

    private void BeginDrag(DragMode mode, MouseButtonEventArgs e)
    {
        _dragMode = mode;
        _dragStart = e.GetPosition(_canvas);
        _dragStartNorm = _normBox;
        _canvas.CaptureMouse();
        e.Handled = true;
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragMode == DragMode.None)
        {
            return;
        }
        double w = Math.Max(1, _canvas.Width);
        double h = Math.Max(1, _canvas.Height);
        Point pos = e.GetPosition(_canvas);
        double dx = (pos.X - _dragStart.X) / w;
        double dy = (pos.Y - _dragStart.Y) / h;

        double minSize = 1.0 / ZoomBoxMath.MaxZoom;
        Rect next = _dragStartNorm;
        if (_dragMode == DragMode.Move)
        {
            next.X = Math.Clamp(_dragStartNorm.X + dx, 0, 1.0 - _dragStartNorm.Width);
            next.Y = Math.Clamp(_dragStartNorm.Y + dy, 0, 1.0 - _dragStartNorm.Height);
        }
        else
        {
            double delta = Math.Abs(dx) > Math.Abs(dy) ? dx : dy;
            double nw = _dragStartNorm.Width;
            double nx = _dragStartNorm.X;
            double ny = _dragStartNorm.Y;
            switch (_dragMode)
            {
                case DragMode.BottomRight:
                    nw = Math.Clamp(_dragStartNorm.Width + delta, minSize, Math.Min(1.0 - nx, 1.0 - ny));
                    break;
                case DragMode.TopLeft:
                    nw = Math.Clamp(_dragStartNorm.Width - delta, minSize, Math.Min(_dragStartNorm.Right, _dragStartNorm.Bottom));
                    nx = _dragStartNorm.Right - nw;
                    ny = _dragStartNorm.Bottom - nw;
                    break;
                case DragMode.TopRight:
                    nw = Math.Clamp(_dragStartNorm.Width + dx, minSize, Math.Min(1.0 - nx, _dragStartNorm.Bottom));
                    ny = _dragStartNorm.Bottom - nw;
                    break;
                case DragMode.BottomLeft:
                    nw = Math.Clamp(_dragStartNorm.Width - dx, minSize, Math.Min(_dragStartNorm.Right, 1.0 - ny));
                    nx = _dragStartNorm.Right - nw;
                    break;
            }
            next = new Rect(nx, ny, nw, nw);
        }

        _normBox = next;
        LayoutBox();
        (double zoom, double cx, double cy) = ZoomBoxMath.RegionToZoom(_normBox);
        RegionChanged?.Invoke(zoom, cx, cy);
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None)
        {
            return;
        }
        _dragMode = DragMode.None;
        _canvas.ReleaseMouseCapture();
        e.Handled = true;
    }
}
