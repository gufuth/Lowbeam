using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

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

    private bool _dragging;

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

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSplit();

    private void RootGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        RootGrid.CaptureMouse();
        UpdateFromPointer(e.GetPosition(RootGrid));
    }

    private void RootGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            UpdateFromPointer(e.GetPosition(RootGrid));
        }
    }

    private void RootGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            _dragging = false;
            RootGrid.ReleaseMouseCapture();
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
