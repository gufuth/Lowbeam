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
    private bool _focusMode;
    private bool _miniPlayer;
    private Rect _restoreBounds;
    private WindowState _restoreState;
    private bool _miniRestoreDrawerOpen;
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

    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_miniPlayer) SetMiniPlayer(false);
        SetFullscreen(!_fullscreen);
    }

    private void FocusModeButton_Click(object sender, RoutedEventArgs e) => ToggleFocusMode();

    private void MiniPlayerButton_Click(object sender, RoutedEventArgs e) => SetMiniPlayer(!_miniPlayer);

    private void SetMiniPlayer(bool on)
    {
        if (on == _miniPlayer)
        {
            return;
        }
        if (on && _fullscreen)
        {
            SetFullscreen(false);
        }

        nint handle = new WindowInteropHelper(this).Handle;
        if (on)
        {
            _restoreState = WindowState;
            _restoreBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            _miniRestoreDrawerOpen = SideDrawer?.Visibility == Visibility.Visible;

            MonitorInfo info = MonitorInfo.Create();
            bool hasMonitor = GetMonitorInfo(MonitorFromWindow(handle, 2), ref info);
            Matrix toDips = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;

            _miniPlayer = true;
            WindowState = WindowState.Normal;
            // Keep a slim 28px draggable top strip so the user can move the Mini-Player anywhere on screen.
            TitleBar.Visibility = Visibility.Visible;
            TitleRow.Height = new GridLength(28);
            if (GlobalSearchPillButton is not null) GlobalSearchPillButton.Visibility = Visibility.Collapsed;
            if (ToggleInspectorButton is not null) ToggleInspectorButton.Visibility = Visibility.Collapsed;
            RailBar.Visibility = Visibility.Collapsed;
            RailColumn.Width = new GridLength(0);
            SetDrawerOpen(false);
            if (ClipPanel is not null) ClipPanel.Visibility = Visibility.Collapsed;
            SetMiniPlayerTransportCompact(true);
            CloseScenes();

            MinWidth = 380;
            MinHeight = 240;
            double targetW = 540;
            double targetH = 340;
            if (hasMonitor)
            {
                Point workTopLeft = toDips.Transform(new Point(info.WorkArea.Left, info.WorkArea.Top));
                Point workBottomRight = toDips.Transform(new Point(info.WorkArea.Right, info.WorkArea.Bottom));
                Left = Math.Max(workTopLeft.X, workBottomRight.X - targetW - 20);
                Top = Math.Max(workTopLeft.Y, workBottomRight.Y - targetH - 20);
            }
            Width = targetW;
            Height = targetH;
            Topmost = true;
            if (MiniPlayerButton is not null) MiniPlayerButton.Foreground = (Brush)FindResource("PrimaryBrush");
            ActionStatusText.Text = "Mini-Player ON (Esc to restore)";
        }
        else
        {
            _miniPlayer = false;
            Topmost = false;
            TitleBar.Visibility = Visibility.Visible;
            if (GlobalSearchPillButton is not null) GlobalSearchPillButton.Visibility = Visibility.Visible;
            if (ToggleInspectorButton is not null) ToggleInspectorButton.Visibility = Visibility.Visible;
            RailBar.Visibility = Visibility.Visible;
            TitleRow.Height = new GridLength(48);
            RailColumn.Width = new GridLength(72);
            SetMiniPlayerTransportCompact(false);
            TransportRow.Height = _activeMode == AppMode.Pictures ? new GridLength(0) : new GridLength(TransportRowHeight);
            MinWidth = 900;
            MinHeight = 620;
            Left = _restoreBounds.Left;
            Top = _restoreBounds.Top;
            Width = _restoreBounds.Width;
            Height = _restoreBounds.Height;
            WindowState = _restoreState;
            if (_miniRestoreDrawerOpen) SetDrawerOpen(true);
            if (MiniPlayerButton is not null) MiniPlayerButton.Foreground = new SolidColorBrush(Color.FromRgb(0xB0, 0x9A, 0x82));
            ActionStatusText.Text = "Mini-Player OFF";
        }

        EnsureFullscreenTimer();
    }

    private void SetMiniPlayerTransportCompact(bool compact)
    {
        Visibility secondary = compact ? Visibility.Collapsed : Visibility.Visible;
        if (ActionStatusText is not null) ActionStatusText.Visibility = secondary;
        if (ClipButton is not null) ClipButton.Visibility = secondary;
        if (RepeatButton is not null) RepeatButton.Visibility = secondary;
        if (SpeedButton is not null) SpeedButton.Visibility = secondary;
        if (ZoomButton is not null) ZoomButton.Visibility = secondary;
        if (VolumeSlider is not null) VolumeSlider.Visibility = secondary;
        if (FocusModeButton is not null) FocusModeButton.Visibility = secondary;
    }

    private void ToggleFocusMode()
    {
        _focusMode = !_focusMode;
        _lastMove = DateTime.UtcNow;
        FocusModeButton.Foreground = _focusMode
            ? (Brush)FindResource("PrimaryBrush")
            : (Brush)FindResource("MutedTextBrush");
        ActionStatusText.Text = _focusMode ? "Focus mode on (controls auto-hide)" : "Focus mode off (calm docked controls)";
    }

    private void SetFullscreen(bool on)
    {
        if (on == _fullscreen)
        {
            return;
        }
        if (on && _miniPlayer)
        {
            SetMiniPlayer(false);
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

            _fullscreen = true;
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
            _lastMove = DateTime.UtcNow;
            GetCursorPos(out _lastCursor);
        }
        else
        {
            _fullscreen = false;
            Topmost = false;
            TitleBar.Visibility = Visibility.Visible;
            RailBar.Visibility = Visibility.Visible;
            TitleRow.Height = new GridLength(48);
            RailColumn.Width = new GridLength(72);
            TransportRow.Height = _activeMode == AppMode.Pictures ? new GridLength(0) : new GridLength(TransportRowHeight);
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
        if (_fullscreen && !_miniPlayer)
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
            if (_miniPlayer) SetMiniPlayer(false);
            SetFullscreen(!_fullscreen);
        }
        else if (esc && !_escDown && (_fullscreen || _miniPlayer) && !AnyScreenOpen)
        {
            if (_miniPlayer) SetMiniPlayer(false);
            else SetFullscreen(false);
        }

        _f11Down = f11;
        _escDown = esc;

        GetCursorPos(out NativePoint now);
        if (now.X != _lastCursor.X || now.Y != _lastCursor.Y)
        {
            _lastCursor = now;
            _lastMove = DateTime.UtcNow;
        }

        if (_miniPlayer)
        {
            bool miniIdle = (DateTime.UtcNow - _lastMove).TotalSeconds > ControlsHideAfterSeconds
                && System.Windows.Input.Mouse.Captured is null;
            bool miniPlaying = _lastReport?.Status == ProbeStatus.Ready && _videoPlaying && !AnyScreenOpen && _engine?.Read()?.IsPlaying == true;
            TransportRow.Height = new GridLength(miniIdle && miniPlaying ? 0 : 88);
            return;
        }

        // Calm Docked Controls: always visible in windowed mode; auto-hide ONLY in Fullscreen (F11) or Focus Mode (Tab).
        if (!_fullscreen && !_focusMode)
        {
            TransportRow.Height = _activeMode == AppMode.Pictures ? new GridLength(0) : new GridLength(TransportRowHeight);
            RailColumn.Width = new GridLength(72);
            RailBar.Visibility = Visibility.Visible;
            return;
        }

        double hideAfter = ControlsHideAfterSeconds;
        bool idle = (DateTime.UtcNow - _lastMove).TotalSeconds > hideAfter
            && System.Windows.Input.Mouse.Captured is null;
        bool playing = _lastReport?.Status == ProbeStatus.Ready && _videoPlaying && !AnyScreenOpen && _engine?.Read()?.IsPlaying == true;
        bool hide = idle && playing;
        TransportRow.Height = new GridLength(hide || _activeMode == AppMode.Pictures ? 0 : 108);
        if (!_fullscreen)
        {
            RailColumn.Width = new GridLength(hide ? 0 : 72);
            RailBar.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
