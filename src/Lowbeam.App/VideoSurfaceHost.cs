using System.Runtime.InteropServices;
using System.Text;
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
    private const int WsExAcceptFiles = 0x00000010;

    internal nint ChildHandle { get; private set; }

    /// <summary>Raised when the picture is clicked (single) or double-clicked.</summary>
    internal event Action<bool>? VideoClicked;

    /// <summary>Raised when the mouse wheel scrolls over the video surface.</summary>
    internal event Action<int>? VideoWheel;

    /// <summary>Raised when files or folders are dropped onto the native video surface.</summary>
    internal event Action<string[]>? FilesDropped;

    private const int WmCreate = 0x0001;
    private const int WmCopyGlobalData = 0x0049;
    private const int WmParentNotify = 0x0210;
    private const int WmLButtonDown = 0x0201;
    private const int WmMouseWheel = 0x020A;
    private const int WmDropFiles = 0x0233;
    private const uint MsgFltAllow = 1u;
    private DateTime _lastDown = DateTime.MinValue;

    internal void EnsureDropPassthrough()
    {
        if (ChildHandle == nint.Zero)
        {
            return;
        }

        EnumChildWindows(ChildHandle, (child, _) =>
        {
            DragAcceptFiles(child, false);
            _ = RevokeDragDrop(child);
            return true;
        }, nint.Zero);
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmParentNotify)
        {
            int childEvent = (int)(wParam.ToInt64() & 0xFFFF);
            if (childEvent == WmLButtonDown)
            {
                DateTime now = DateTime.UtcNow;
                bool doubled = (now - _lastDown).TotalMilliseconds < 350;
                _lastDown = doubled ? DateTime.MinValue : now;
                VideoClicked?.Invoke(doubled);
            }
            else if (childEvent == WmCreate && lParam != nint.Zero)
            {
                DragAcceptFiles(lParam, false);
                _ = RevokeDragDrop(lParam);
            }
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
        else if (msg == WmDropFiles)
        {
            List<string> dropped = [];
            try
            {
                uint count = DragQueryFileW(wParam, 0xFFFFFFFF, null, 0);
                for (uint i = 0; i < count; i++)
                {
                    uint len = DragQueryFileW(wParam, i, null, 0);
                    if (len == 0)
                    {
                        continue;
                    }
                    StringBuilder buffer = new((int)len + 2);
                    if (DragQueryFileW(wParam, i, buffer, (uint)buffer.Capacity) > 0)
                    {
                        dropped.Add(buffer.ToString());
                    }
                }
            }
            finally
            {
                DragFinish(wParam);
            }

            handled = true;
            if (dropped.Count > 0)
            {
                FilesDropped?.Invoke(dropped.ToArray());
            }
            return nint.Zero;
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        ChildHandle = CreateWindowEx(
            WsExAcceptFiles, "static", string.Empty, WsChild | WsVisible | WsClipChildren,
            0, 0, 100, 100, hwndParent.Handle, nint.Zero, nint.Zero, nint.Zero);
        if (ChildHandle != nint.Zero)
        {
            DragAcceptFiles(ChildHandle, true);
            _ = ChangeWindowMessageFilterEx(ChildHandle, WmDropFiles, MsgFltAllow, nint.Zero);
            _ = ChangeWindowMessageFilterEx(ChildHandle, WmCopyGlobalData, MsgFltAllow, nint.Zero);
        }
        return new HandleRef(this, ChildHandle);
    }

    protected override void DestroyWindowCore(HandleRef hwnd) => DestroyWindow(hwnd.Handle);

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int extendedStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32")]
    private static extern bool DestroyWindow(nint handle);

    [DllImport("user32")]
    private static extern bool EnumChildWindows(nint hWndParent, EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32")]
    private static extern bool ChangeWindowMessageFilterEx(nint hWnd, uint msg, uint action, nint changeInfo);

    [DllImport("shell32")]
    private static extern void DragAcceptFiles(nint hWnd, [MarshalAs(UnmanagedType.Bool)] bool fAccept);

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(nint hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("shell32")]
    private static extern void DragFinish(nint hDrop);

    [DllImport("ole32")]
    private static extern int RevokeDragDrop(nint hwnd);
}
