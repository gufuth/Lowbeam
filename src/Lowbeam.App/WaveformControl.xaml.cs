using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Lowbeam.App;

public partial class WaveformControl : UserControl
{
    private static Brush FreezeBrush(Color c) { SolidColorBrush b = new(c); b.Freeze(); return b; }
    private static readonly Brush PlayedBrush = FreezeBrush(Color.FromRgb(0xE6, 0xBC, 0x6A));
    private static readonly Brush PlayedSilenceBrush = FreezeBrush(Color.FromRgb(0x66, 0x56, 0x35));
    private static readonly Brush UnplayedSpeechBrush = FreezeBrush(Color.FromRgb(0x5E, 0xA8, 0xDC));
    private static readonly Brush UnplayedMusicBrush = FreezeBrush(Color.FromRgb(0x4C, 0xC9, 0xB0));
    private static readonly Brush UnplayedSilenceBrush = FreezeBrush(Color.FromRgb(0x3A, 0x40, 0x4C));
    private static readonly Brush PlayheadBrush = FreezeBrush(Color.FromRgb(0xE6, 0xBC, 0x6A));
    private static readonly Brush RangeHighlightBrush = FreezeBrush(Color.FromArgb(0x2E, 0x5E, 0xA8, 0xDC));

    private double[] _peaks = [];
    private WaveformSegmentKind[] _kinds = [];
    private double _progress;
    private double? _rangeStart;
    private double? _rangeEnd;
    private bool _dragging;

    public event Action<double>? SeekRequested;
    public event Action<double>? SeekCommitted;
    public bool IsDragging => _dragging;

    public WaveformControl()
    {
        InitializeComponent();
    }

    public void SetPeaks(double[] peaks)
    {
        _peaks = peaks ?? [];
        _kinds = [];
        Render();
    }

    internal void SetWaveformData(WaveformData data)
    {
        _peaks = data.Peaks ?? [];
        _kinds = data.Kinds ?? [];
        Render();
    }

    public void SetProgress(double progress)
    {
        _progress = Math.Clamp(progress, 0.0, 1.0);
        Render();
    }

    public void SetSelectionRange(double? startFraction, double? endFraction)
    {
        _rangeStart = startFraction is double s ? Math.Clamp(s, 0.0, 1.0) : null;
        _rangeEnd = endFraction is double e ? Math.Clamp(e, 0.0, 1.0) : null;
        Render();
    }

    private void WaveGrid_SizeChanged(object sender, SizeChangedEventArgs e) => Render();

    private void WaveGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        WaveGrid.CaptureMouse();
        SeekFromPoint(e.GetPosition(WaveGrid));
    }

    private void WaveGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            SeekFromPoint(e.GetPosition(WaveGrid));
        }
    }

    private void WaveGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            _dragging = false;
            WaveGrid.ReleaseMouseCapture();
            SeekCommitted?.Invoke(_progress);
        }
    }

    private void WaveGrid_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            _dragging = false;
            SeekCommitted?.Invoke(_progress);
        }
    }

    private void SeekFromPoint(Point p)
    {
        double w = Math.Max(1.0, WaveGrid.ActualWidth);
        double frac = Math.Clamp(p.X / w, 0.0, 1.0);
        SetProgress(frac);
        SeekRequested?.Invoke(frac);
    }

    private void Render()
    {
        WaveCanvas.Children.Clear();
        double w = WaveGrid.ActualWidth;
        double h = WaveGrid.ActualHeight;
        if (w < 12 || h < 12)
        {
            return;
        }

        if (_rangeStart is double rs && _rangeEnd is double re && re > rs)
        {
            Rectangle highlight = new()
            {
                Width = Math.Max(2, (re - rs) * w),
                Height = h,
                Fill = RangeHighlightBrush,
                RadiusX = 3,
                RadiusY = 3
            };
            Canvas.SetLeft(highlight, rs * w);
            Canvas.SetTop(highlight, 0);
            WaveCanvas.Children.Add(highlight);
        }

        double[] bars = _peaks.Length > 0 ? _peaks : BuildFlatPlaceholder();
        int count = bars.Length;
        double slot = w / count;
        double barW = Math.Max(1.5, slot * 0.58);
        double midY = h / 2.0;

        for (int i = 0; i < count; i++)
        {
            double frac = (i + 0.5) / count;
            double barH = Math.Max(4.0, bars[i] * (h - 10));
            WaveformSegmentKind kind = i < _kinds.Length ? _kinds[i] : WaveformSegmentKind.Silence;
            Brush fill = frac <= _progress
                ? (kind == WaveformSegmentKind.Silence && _kinds.Length > 0 ? PlayedSilenceBrush : PlayedBrush)
                : kind switch
                {
                    WaveformSegmentKind.Speech => UnplayedSpeechBrush,
                    WaveformSegmentKind.Music => UnplayedMusicBrush,
                    _ => UnplayedSilenceBrush
                };
            Rectangle rect = new()
            {
                Width = barW,
                Height = barH,
                RadiusX = Math.Min(2.0, barW / 2.0),
                RadiusY = Math.Min(2.0, barW / 2.0),
                Fill = fill
            };
            Canvas.SetLeft(rect, i * slot + (slot - barW) / 2.0);
            Canvas.SetTop(rect, midY - barH / 2.0);
            WaveCanvas.Children.Add(rect);
        }

        Rectangle head = new()
        {
            Width = 2,
            Height = h,
            Fill = PlayheadBrush,
            RadiusX = 1,
            RadiusY = 1
        };
        Canvas.SetLeft(head, Math.Clamp(_progress * w - 1, 0, Math.Max(0, w - 2)));
        Canvas.SetTop(head, 0);
        WaveCanvas.Children.Add(head);
    }

    private static double[] BuildFlatPlaceholder()
    {
        double[] flat = new double[120];
        Array.Fill(flat, 0.14);
        return flat;
    }
}
