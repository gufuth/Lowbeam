using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Lowbeam.App;

public partial class VideoMaskWindow : Window
{
    private bool _painting;
    private Point _lastPt;

    internal string? MaskOutputPath { get; private set; }
    internal bool TrackMovingObject => TrackMovingObjectCheck?.IsChecked == true;

    public VideoMaskWindow(
        string frameImagePath,
        bool sam2Available = true,
        string? windowTitle = null,
        string? heading = null,
        string? subheading = null,
        string? applyLabel = null,
        bool showTrackToggle = true)
    {
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(windowTitle)) Title = windowTitle;
        if (!string.IsNullOrWhiteSpace(heading) && HeadingText is not null) HeadingText.Text = heading;
        if (!string.IsNullOrWhiteSpace(subheading) && SubheadingText is not null) SubheadingText.Text = subheading;
        if (!string.IsNullOrWhiteSpace(applyLabel) && ApplyButton is not null) ApplyButton.Content = applyLabel;
        if (TrackMovingObjectCheck is not null)
        {
            TrackMovingObjectCheck.Visibility = showTrackToggle ? Visibility.Visible : Visibility.Collapsed;
            TrackMovingObjectCheck.IsChecked = sam2Available;
            TrackMovingObjectCheck.IsEnabled = sam2Available;
            if (!sam2Available)
            {
                TrackMovingObjectCheck.Content = "Track moving object (SAM 2.1 not installed — static mask only)";
            }
        }
        BitmapImage bi = new();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.UriSource = new Uri(frameImagePath);
        bi.EndInit();
        bi.Freeze();
        FrameImage.Source = bi;
    }

    private void PaintCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _painting = true;
        _lastPt = e.GetPosition(PaintCanvas);
        PaintCanvas.CaptureMouse();
        double size = BrushSlider.Value;
        Ellipse dot = new()
        {
            Width = size,
            Height = size,
            Fill = new SolidColorBrush(Color.FromArgb(0xC0, 0xE6, 0xBC, 0x6A))
        };
        Canvas.SetLeft(dot, _lastPt.X - size / 2);
        Canvas.SetTop(dot, _lastPt.Y - size / 2);
        PaintCanvas.Children.Add(dot);
    }

    private void PaintCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_painting || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }
        Point p = e.GetPosition(PaintCanvas);
        Line line = new()
        {
            X1 = _lastPt.X,
            Y1 = _lastPt.Y,
            X2 = p.X,
            Y2 = p.Y,
            Stroke = new SolidColorBrush(Color.FromArgb(0xC0, 0xE6, 0xBC, 0x6A)),
            StrokeThickness = BrushSlider.Value,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        PaintCanvas.Children.Add(line);
        _lastPt = p;
    }

    private void PaintCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_painting)
        {
            _painting = false;
            PaintCanvas.ReleaseMouseCapture();
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => PaintCanvas.Children.Clear();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (PaintCanvas.Children.Count == 0)
        {
            MessageBox.Show(this, "Paint over an object on the frame first.", "No mask painted", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int w = Math.Max(1, (int)Math.Round(PaintCanvas.ActualWidth));
        int h = Math.Max(1, (int)Math.Round(PaintCanvas.ActualHeight));
        RenderTargetBitmap rtb = new(w, h, 96, 96, PixelFormats.Pbgra32);
        PaintCanvas.Background = Brushes.Black;
        PaintCanvas.UpdateLayout();
        rtb.Render(PaintCanvas);
        PaintCanvas.Background = Brushes.Transparent;

        string maskPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"lowbeam_pp_mask_{Guid.NewGuid():N}.png");
        using (FileStream fs = File.Create(maskPath))
        {
            PngBitmapEncoder enc = new();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            enc.Save(fs);
        }

        MaskOutputPath = maskPath;
        DialogResult = true;
        Close();
    }
}
