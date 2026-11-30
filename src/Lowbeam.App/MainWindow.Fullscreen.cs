using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Lowbeam.App;

/// <summary>
/// Full screen: the window covers the whole monitor, the title bar and side rail go away, and the
/// bottom controls hide after a moment of no mouse movement. The controls sit below the video
/// rather than over it, because the video surface is a native window that WPF cannot draw over.
/// </summary>
public partial class MainWindow
{
    private const int VkF11 = 0x7A;
    private const int VkEscape = 0x1B;
    private const double ControlsHideAfterSeconds = 2.5;

    private bool _fullscreen;
    private Rect _restoreBounds;
    private WindowState _restoreState;
    private DispatcherTimer? _fullscreenTimer;
    private NativePoint _lastCursor;
    private DateTime _lastMove = DateTime.UtcNow;
    private bool _f11Down;
    private bool _escDown;

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => SetFullscreen(!_fullscreen);

    private void SetFullscreen(bool on)
    {
        if (on == _fullscreen)
        {
            return;
        }

        nint handle = new WindowInteropHelper(this).Handle;
        if (on)
        {
            _restoreState = WindowState;
            _restoreBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            MonitorInfo info = MonitorInfo.Create();
            if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref info))
            {
                return;
            }

            WindowState = WindowState.Normal;
            Matrix toDips = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            Point topLeft = toDips.Transform(new Point(info.MonitorArea.Left, info.MonitorArea.Top));
            Point bottomRight = toDips.Transform(new Point(info.MonitorArea.Right, info.MonitorArea.Bottom));
            MinWidth = 0;
            MinHeight = 0;
            Left = topLeft.X;
            Top = topLeft.Y;
            Width = bottomRight.X - topLeft.X;
            Height = bottomRight.Y - topLeft.Y;
            Topmost = true;
            TitleBar.Visibility = Visibility.Collapsed;
            RailBar.Visibility = Visibility.Collapsed;
            TitleRow.Height = new GridLength(0);
            RailColumn.Width = new GridLength(0);
            SetDrawerOpen(false);
            CloseScenes();
            _fullscreen = true;
            _lastMove = DateTime.UtcNow;
            GetCursorPos(out _lastCursor);
        }
        else
        {
            _fullscreen = false;
            Topmost = false;
            TitleBar.Visibility = Visibility.Visible;
            RailBar.Visibility = Visibility.Visible;
            TitleRow.Height = new GridLength(52);
            RailColumn.Width = new GridLength(78);
            TransportRow.Height = new GridLength(124);
            MinWidth = 900;
            MinHeight = 620;
            Left = _restoreBounds.Left;
            Top = _restoreBounds.Top;
            Width = _restoreBounds.Width;
            Height = _restoreBounds.Height;
            WindowState = _restoreState;
        }

        EnsureFullscreenTimer();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_fullscreen)
        {
            Topmost = true;
        }
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (_fullscreen)
        {
            Topmost = false;
        }
    }

    private void EnsureFullscreenTimer()
    {
        EnsurePlaybackKeyTimer();
        EnsureZoomPointer();
        if (_fullscreenTimer is not null)
        {
            return;
        }

        _fullscreenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _fullscreenTimer.Tick += (_, _) => OnFullscreenTick();
        _fullscreenTimer.Start();
    }

    private void OnFullscreenTick()
    {
        // Keys pressed while the native video surface has focus never reach WPF, so poll them.
        bool ours = GetForegroundWindow() == new WindowInteropHelper(this).Handle;
        bool f11 = ours && (GetAsyncKeyState(VkF11) & 0x8000) != 0;
        bool esc = ours && (GetAsyncKeyState(VkEscape) & 0x8000) != 0;
        if (f11 && !_f11Down)
        {
            SetFullscreen(!_fullscreen);
        }
        else if (esc && !_escDown && _fullscreen && !AnyScreenOpen)
        {
            SetFullscreen(false);
        }

        _f11Down = f11;
        _escDown = esc;

        GetCursorPos(out NativePoint now);
        if (now.X != _lastCursor.X || now.Y != _lastCursor.Y)
        {
            _lastCursor = now;
            _lastMove = DateTime.UtcNow;
        }

        // While a video plays and the mouse is still, the side rail and bottom controls step
        // away so the picture gets the whole window. Any mouse movement brings them back.
        double hideAfter = _fullscreen ? ControlsHideAfterSeconds : 4;
        bool idle = (DateTime.UtcNow - _lastMove).TotalSeconds > hideAfter
            && System.Windows.Input.Mouse.Captured is null;
        bool playing = _lastReport?.Status == ProbeStatus.Ready && _videoPlaying && !AnyScreenOpen && _engine?.Read()?.IsPlaying == true;
        bool hide = idle && playing;
        TransportRow.Height = new GridLength(hide ? 0 : 124);
        if (!_fullscreen)
        {
            RailColumn.Width = new GridLength(hide ? 0 : 78);
            RailBar.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
