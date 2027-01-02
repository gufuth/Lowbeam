using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lowbeam.App;

public partial class BeforeAfterSlider : UserControl
{
    public static readonly DependencyProperty OriginalSourceProperty = DependencyProperty.Register(
        nameof(OriginalSource), typeof(ImageSource), typeof(BeforeAfterSlider),
        new PropertyMetadata(null, (d, e) => ((BeforeAfterSlider)d).OriginalImage.Source = (ImageSource?)e.NewValue));

    public static readonly DependencyProperty EnhancedSourceProperty = DependencyProperty.Register(
        nameof(EnhancedSource), typeof(ImageSource), typeof(BeforeAfterSlider),
        new PropertyMetadata(null, (d, e) => ((BeforeAfterSlider)d).EnhancedImage.Source = (ImageSource?)e.NewValue));

    public static readonly DependencyProperty SplitPositionProperty = DependencyProperty.Register(
        nameof(SplitPosition), typeof(double), typeof(BeforeAfterSlider),
        new PropertyMetadata(0.5, (d, _) => ((BeforeAfterSlider)d).UpdateSplit()));

    public static readonly DependencyProperty EnhancedLabelProperty = DependencyProperty.Register(
        nameof(EnhancedLabel), typeof(string), typeof(BeforeAfterSlider),
        new PropertyMetadata("Restored", (d, e) => ((BeforeAfterSlider)d).EnhancedLabelText.Text = (string?)e.NewValue ?? "Restored"));

    private bool _draggingSplit;
    private bool _panning;
    private Point _panStartPt;
    private double _panStartX;
    private double _panStartY;
    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private double _rotationDeg;

    public BeforeAfterSlider()
    {
        InitializeComponent();
    }

    public ImageSource? OriginalSource
    {
        get => (ImageSource?)GetValue(OriginalSourceProperty);
        set => SetValue(OriginalSourceProperty, value);
    }

    public ImageSource? EnhancedSource
    {
        get => (ImageSource?)GetValue(EnhancedSourceProperty);
        set => SetValue(EnhancedSourceProperty, value);
    }

    public double SplitPosition
    {
        get => (double)GetValue(SplitPositionProperty);
        set => SetValue(SplitPositionProperty, Math.Clamp(value, 0.0, 1.0));
    }

    public string EnhancedLabel
    {
        get => (string)GetValue(EnhancedLabelProperty);
        set => SetValue(EnhancedLabelProperty, value);
    }

    public double ZoomFactor => _zoom;

    public void SetRotation(double degrees)
    {
        _rotationDeg = degrees;
        ApplyTransforms();
    }

    public void ResetZoom()
    {
        _zoom = 1.0;
        _panX = 0.0;
        _panY = 0.0;
        ApplyTransforms();
    }

    public void SetNativePixelZoom()
    {
        double w = Math.Max(1.0, RootGrid.ActualWidth);
        double h = Math.Max(1.0, RootGrid.ActualHeight);
        if (EnhancedSource is BitmapSource bs && bs.PixelWidth > 0 && bs.PixelHeight > 0)
        {
            double fitScale = Math.Min(w / bs.PixelWidth, h / bs.PixelHeight);
            _zoom = fitScale > 0.01 ? Math.Clamp(1.0 / fitScale, 1.0, 8.0) : 2.0;
        }
        else
        {
            _zoom = 2.0;
        }
        _panX = 0.0;
        _panY = 0.0;
        ApplyTransforms();
    }

    private void Zoom100Btn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SetNativePixelZoom();
    }

    private void ZoomFitBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ResetZoom();
    }

    private void ApplyTransforms()
    {
        double maxPanX = Math.Max(0, (RootGrid.ActualWidth * (_zoom - 1.0)) * 0.55);
        double maxPanY = Math.Max(0, (RootGrid.ActualHeight * (_zoom - 1.0)) * 0.55);
        _panX = _zoom <= 1.001 ? 0 : Math.Clamp(_panX, -maxPanX, maxPanX);
        _panY = _zoom <= 1.001 ? 0 : Math.Clamp(_panY, -maxPanY, maxPanY);

        EnhancedRotate.Angle = _rotationDeg;
        OriginalRotate.Angle = _rotationDeg;
        EnhancedScale.ScaleX = _zoom;
        EnhancedScale.ScaleY = _zoom;
        OriginalScale.ScaleX = _zoom;
        OriginalScale.ScaleY = _zoom;
        EnhancedTranslate.X = _panX;
        EnhancedTranslate.Y = _panY;
        OriginalTranslate.X = _panX;
        OriginalTranslate.Y = _panY;

        if (ZoomReadoutText is not null)
        {
            ZoomReadoutText.Text = _zoom <= 1.02
                ? "Fit · Wheel zooms · Drag divider"
                : $"{_zoom:0.0}× · Drag image to pan · Drag divider";
        }
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSplit();
        ApplyTransforms();
    }

    private void RootGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double factor = e.Delta > 0 ? 1.18 : (1.0 / 1.18);
        double next = Math.Clamp(_zoom * factor, 1.0, 8.0);
        if (Math.Abs(next - _zoom) > 0.001)
        {
            _zoom = next;
            ApplyTransforms();
        }
        e.Handled = true;
    }

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Button) return;
        Point p = e.GetPosition(RootGrid);
        double dividerX = RootGrid.ActualWidth * Math.Clamp(SplitPosition, 0.0, 1.0);
        bool nearDivider = Math.Abs(p.X - dividerX) <= 22.0;

        if (_zoom > 1.02 && !nearDivider)
        {
            _panning = true;
            _panStartPt = p;
            _panStartX = _panX;
            _panStartY = _panY;
            RootGrid.Cursor = Cursors.SizeAll;
            RootGrid.CaptureMouse();
            return;
        }

        _draggingSplit = true;
        RootGrid.Cursor = Cursors.SizeWE;
        RootGrid.CaptureMouse();
        UpdateFromPointer(p);
    }

    private void RootGrid_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_zoom <= 1.02) return;
        _panning = true;
        _panStartPt = e.GetPosition(RootGrid);
        _panStartX = _panX;
        _panStartY = _panY;
        RootGrid.Cursor = Cursors.SizeAll;
        RootGrid.CaptureMouse();
        e.Handled = true;
    }

    private void RootGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_panning)
        {
            _panning = false;
            RootGrid.Cursor = Cursors.Arrow;
            if (RootGrid.IsMouseCaptured) RootGrid.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void RootGrid_MouseMove(object sender, MouseEventArgs e)
    {
        Point p = e.GetPosition(RootGrid);
        if (_panning)
        {
            _panX = _panStartX + (p.X - _panStartPt.X);
            _panY = _panStartY + (p.Y - _panStartPt.Y);
            ApplyTransforms();
            return;
        }
        if (_draggingSplit)
        {
            UpdateFromPointer(p);
            return;
        }
        double dividerX = RootGrid.ActualWidth * Math.Clamp(SplitPosition, 0.0, 1.0);
        RootGrid.Cursor = Math.Abs(p.X - dividerX) <= 22.0
            ? Cursors.SizeWE
            : (_zoom > 1.02 ? Cursors.SizeAll : Cursors.SizeWE);
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingSplit || _panning)
        {
            _draggingSplit = false;
            _panning = false;
            RootGrid.Cursor = Cursors.Arrow;
            if (RootGrid.IsMouseCaptured) RootGrid.ReleaseMouseCapture();
        }
    }

    private void UpdateFromPointer(Point p)
    {
        double w = Math.Max(1, RootGrid.ActualWidth);
        SplitPosition = Math.Clamp(p.X / w, 0.0, 1.0);
    }

    private void UpdateSplit()
    {
        double w = Math.Max(0, RootGrid.ActualWidth);
        double h = Math.Max(0, RootGrid.ActualHeight);
        double x = w * Math.Clamp(SplitPosition, 0.0, 1.0);
        OriginalClip.Rect = new Rect(0, 0, x, h);
        DividerLine.X1 = x;
        DividerLine.X2 = x;
        DividerLine.Y1 = 0;
        DividerLine.Y2 = h;
        Canvas.SetLeft(HandlePill, x - (HandlePill.Width / 2));
        Canvas.SetTop(HandlePill, (h - HandlePill.Height) / 2);
    }
}
