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
    private List<(double StartFrac, double EndFrac)> _cutOverlays = [];
    private double _progress;
    private double? _rangeStart;
    private double? _rangeEnd;
    private double _viewStart;
    private double _viewEnd = 1.0;
    private bool _selectRangeMode;
    private enum WaveDragMode { None, Scrub, RangeSelect }
    private WaveDragMode _dragMode = WaveDragMode.None;
    private double _rangeAnchorFrac;

    public event Action<double>? SeekRequested;
    public event Action<double>? SeekCommitted;
    public event Action<double, double>? RangeSelected;
    public event Action<Point>? WaveformRightClicked;
    public bool IsDragging => _dragMode != WaveDragMode.None;
    public bool IsRangeDragging => _dragMode == WaveDragMode.RangeSelect;

    public bool SelectRangeMode
    {
        get => _selectRangeMode;
        set
        {
            _selectRangeMode = value;
            WaveGrid.Cursor = value ? Cursors.IBeam : Cursors.Hand;
        }
    }

    public double ZoomFactor => 1.0 / Math.Max(0.05, _viewEnd - _viewStart);

    public WaveformControl()
    {
        InitializeComponent();
        WaveGrid.MouseWheel += WaveGrid_MouseWheel;
        WaveGrid.MouseRightButtonUp += WaveGrid_MouseRightButtonUp;
    }

    public void ResetZoom()
    {
        _viewStart = 0.0;
        _viewEnd = 1.0;
        Render();
    }

    public void SetCutOverlays(IReadOnlyList<(double StartFrac, double EndFrac)>? overlays)
    {
        _cutOverlays = overlays is { Count: > 0 } ? [.. overlays] : [];
        Render();
    }

    public void SetPeaks(double[] peaks)
    {
        _peaks = peaks ?? [];
        _kinds = [];
        _cutOverlays.Clear();
        _viewStart = 0.0;
        _viewEnd = 1.0;
        Render();
    }

    internal void SetWaveformData(WaveformData data)
    {
        _peaks = data.Peaks ?? [];
        _kinds = data.Kinds ?? [];
        _cutOverlays.Clear();
        _viewStart = 0.0;
        _viewEnd = 1.0;
        Render();
    }

    public void SetProgress(double progress)
    {
        _progress = Math.Clamp(progress, 0.0, 1.0);
        Render();
    }

    public void SetSelectionRange(double? startFraction, double? endFraction)
    {
        // Suppress 50ms timer overwrite while user is actively dragging a range selection.
        if (_dragMode == WaveDragMode.RangeSelect)
        {
            return;
        }
        _rangeStart = startFraction is double s ? Math.Clamp(s, 0.0, 1.0) : null;
        _rangeEnd = endFraction is double e ? Math.Clamp(e, 0.0, 1.0) : null;
        Render();
    }

    private double ScreenXToFraction(double x)
    {
        double w = Math.Max(1.0, WaveGrid.ActualWidth);
        double local = Math.Clamp(x / w, 0.0, 1.0);
        return Math.Clamp(_viewStart + (local * (_viewEnd - _viewStart)), 0.0, 1.0);
    }

    private double FractionToScreenX(double frac, double width)
    {
        double span = Math.Max(1e-6, _viewEnd - _viewStart);
        return ((frac - _viewStart) / span) * width;
    }

    private void WaveGrid_SizeChanged(object sender, SizeChangedEventArgs e) => Render();

    private void WaveGrid_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        double w = Math.Max(1.0, WaveGrid.ActualWidth);
        double anchorLocal = Math.Clamp(e.GetPosition(WaveGrid).X / w, 0.0, 1.0);
        double anchorFrac = _viewStart + (anchorLocal * (_viewEnd - _viewStart));
        double curSpan = Math.Max(0.0625, _viewEnd - _viewStart);
        double factor = e.Delta > 0 ? 0.72 : 1.38;
        double nextSpan = Math.Clamp(curSpan * factor, 0.0625, 1.0);
        if (nextSpan >= 0.995)
        {
            _viewStart = 0.0;
            _viewEnd = 1.0;
        }
        else
        {
            double nextStart = Math.Clamp(anchorFrac - (anchorLocal * nextSpan), 0.0, 1.0 - nextSpan);
            _viewStart = nextStart;
            _viewEnd = nextStart + nextSpan;
        }
        e.Handled = true;
        Render();
    }

    private void WaveGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        WaveformRightClicked?.Invoke(e.GetPosition(WaveGrid));
    }

    private void WaveGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && ZoomFactor > 1.05)
        {
            ResetZoom();
            e.Handled = true;
            return;
        }

        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        _dragMode = (_selectRangeMode || shift) ? WaveDragMode.RangeSelect : WaveDragMode.Scrub;
        WaveGrid.CaptureMouse();
        double frac = ScreenXToFraction(e.GetPosition(WaveGrid).X);
        if (_dragMode == WaveDragMode.RangeSelect)
        {
            _rangeAnchorFrac = frac;
            _rangeStart = frac;
            _rangeEnd = frac;
            Render();
        }
        else
        {
            SetProgress(frac);
            SeekRequested?.Invoke(frac);
        }
    }

    private void WaveGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragMode == WaveDragMode.None) return;
        double frac = ScreenXToFraction(e.GetPosition(WaveGrid).X);
        if (_dragMode == WaveDragMode.RangeSelect)
        {
            _rangeStart = Math.Min(_rangeAnchorFrac, frac);
            _rangeEnd = Math.Max(_rangeAnchorFrac, frac);
            Render();
        }
        else
        {
            SetProgress(frac);
            SeekRequested?.Invoke(frac);
        }
    }

    private void WaveGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == WaveDragMode.None) return;
        WaveDragMode finished = _dragMode;
        _dragMode = WaveDragMode.None;
        WaveGrid.ReleaseMouseCapture();
        if (finished == WaveDragMode.RangeSelect)
        {
            if (_rangeStart is double rs && _rangeEnd is double re && re - rs >= 0.002)
            {
                RangeSelected?.Invoke(rs, re);
            }
        }
        else
        {
            SeekCommitted?.Invoke(_progress);
        }
    }

    private void WaveGrid_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragMode == WaveDragMode.None) return;
        WaveDragMode finished = _dragMode;
        _dragMode = WaveDragMode.None;
        if (finished == WaveDragMode.RangeSelect)
        {
            if (_rangeStart is double rs && _rangeEnd is double re && re - rs >= 0.002)
            {
                RangeSelected?.Invoke(rs, re);
            }
        }
        else
        {
            SeekCommitted?.Invoke(_progress);
        }
    }

    private static readonly Brush CutOverlayBrush = FreezeBrush(Color.FromArgb(0x40, 0xE0, 0x5A, 0x5A));

    private void Render()
    {
        WaveCanvas.Children.Clear();
        double w = WaveGrid.ActualWidth;
        double h = WaveGrid.ActualHeight;
        if (w < 12 || h < 12)
        {
            return;
        }

        // Render live silence / cut-segment preview bands
        foreach ((double cs, double ce) in _cutOverlays)
        {
            if (ce <= _viewStart || cs >= _viewEnd || ce <= cs) continue;
            double x0 = Math.Clamp(FractionToScreenX(cs, w), 0, w);
            double x1 = Math.Clamp(FractionToScreenX(ce, w), 0, w);
            if (x1 - x0 < 1.5) continue;
            Rectangle cutRect = new()
            {
                Width = x1 - x0,
                Height = h,
                Fill = CutOverlayBrush,
                RadiusX = 2,
                RadiusY = 2
            };
            Canvas.SetLeft(cutRect, x0);
            Canvas.SetTop(cutRect, 0);
            WaveCanvas.Children.Add(cutRect);
        }

        if (_rangeStart is double rs && _rangeEnd is double re && re > rs && re > _viewStart && rs < _viewEnd)
        {
            double x0 = Math.Clamp(FractionToScreenX(rs, w), 0, w);
            double x1 = Math.Clamp(FractionToScreenX(re, w), 0, w);
            Rectangle highlight = new()
            {
                Width = Math.Max(2, x1 - x0),
                Height = h,
                Fill = RangeHighlightBrush,
                RadiusX = 3,
                RadiusY = 3
            };
            Canvas.SetLeft(highlight, x0);
            Canvas.SetTop(highlight, 0);
            WaveCanvas.Children.Add(highlight);
        }

        double[] bars = _peaks.Length > 0 ? _peaks : BuildFlatPlaceholder();
        int count = bars.Length;
        int startIdx = Math.Clamp((int)Math.Floor(_viewStart * count), 0, Math.Max(0, count - 1));
        int endIdx = Math.Clamp((int)Math.Ceiling(_viewEnd * count), startIdx + 1, count);
        int visibleCount = Math.Max(1, endIdx - startIdx);
        double slot = w / visibleCount;
        double barW = Math.Max(1.5, Math.Min(10.0, slot * 0.58));
        double midY = h / 2.0;

        for (int i = startIdx; i < endIdx; i++)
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
            double vx = (i - startIdx) * slot + (slot - barW) / 2.0;
            Canvas.SetLeft(rect, vx);
            Canvas.SetTop(rect, midY - barH / 2.0);
            WaveCanvas.Children.Add(rect);
        }

        if (_progress >= _viewStart && _progress <= _viewEnd)
        {
            double px = FractionToScreenX(_progress, w);
            Rectangle head = new()
            {
                Width = 2,
                Height = h,
                Fill = PlayheadBrush,
                RadiusX = 1,
                RadiusY = 1
            };
            Canvas.SetLeft(head, Math.Clamp(px - 1, 0, Math.Max(0, w - 2)));
            Canvas.SetTop(head, 0);
            WaveCanvas.Children.Add(head);
        }
    }

    private static double[] BuildFlatPlaceholder()
    {
        double[] flat = new double[120];
        Array.Fill(flat, 0.14);
        return flat;
    }
}
