using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Lowbeam.App;

internal sealed record RuntimeValidation(
    string Root,
    bool Ready,
    string ModeLabel,
    string Summary);

internal sealed record EngineSnapshot(
    long PositionMilliseconds,
    long LengthMilliseconds,
    int StateCode,
    int VolumePercent,
    bool Muted,
    double Rate,
    int VideoWidth,
    int VideoHeight,
    double FramesPerSecond)
{
    internal const int StatePlaying = 3;
    internal const int StatePaused = 4;
    internal const int StateEnded = 6;

    public bool IsPlaying => StateCode == StatePlaying;
}

internal sealed record TrackInfo(int Id, string Name);

/// <summary>Child window that hands its handle to the libmpv video engine.</summary>
internal sealed class VideoSurfaceHost : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;

    internal nint ChildHandle { get; private set; }

    /// <summary>Raised when the picture is clicked (single) or double-clicked.</summary>
    internal event Action<bool>? VideoClicked;

    /// <summary>Raised when the mouse wheel scrolls over the video surface.</summary>
    internal event Action<int>? VideoWheel;

    private const int WmParentNotify = 0x0210;
    private const int WmLButtonDown = 0x0201;
    private const int WmMouseWheel = 0x020A;
    private DateTime _lastDown = DateTime.MinValue;

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmParentNotify && (wParam.ToInt64() & 0xFFFF) == WmLButtonDown)
        {
            DateTime now = DateTime.UtcNow;
            bool doubled = (now - _lastDown).TotalMilliseconds < 350;
            _lastDown = doubled ? DateTime.MinValue : now;
            VideoClicked?.Invoke(doubled);
        }
        else if (msg == WmMouseWheel)
        {
            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (delta != 0)
            {
                VideoWheel?.Invoke(delta);
                handled = true;
                return nint.Zero;
            }
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        ChildHandle = CreateWindowEx(
            0, "static", string.Empty, WsChild | WsVisible | WsClipChildren,
            0, 0, 100, 100, hwndParent.Handle, nint.Zero, nint.Zero, nint.Zero);
        return new HandleRef(this, ChildHandle);
    }

    protected override void DestroyWindowCore(HandleRef hwnd) => DestroyWindow(hwnd.Handle);

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int extendedStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32")]
    private static extern bool DestroyWindow(nint handle);
}
