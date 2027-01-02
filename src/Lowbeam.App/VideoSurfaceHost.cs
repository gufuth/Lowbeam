using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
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

    /// <summary>Raised when the user right-clicks over the video surface (screen coordinates).</summary>
    internal event Action<int, int>? VideoRightClicked;

    /// <summary>Raised when the mouse wheel scrolls over the video surface.</summary>
    internal event Action<int>? VideoWheel;

    /// <summary>Raised when files or folders are dropped onto the native video surface.</summary>
    internal event Action<string[]>? FilesDropped;

    private const int WmCreate = 0x0001;
    private const int WmCopyGlobalData = 0x0049;
    private const int WmContextMenu = 0x007B;
    private const int WmParentNotify = 0x0210;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int WmMouseWheel = 0x020A;
    private const int WmDropFiles = 0x0233;
    private const int VkRButton = 0x02;
    private const uint MsgFltAllow = 1u;
    private const short CfHdrop = 15;
    private const uint DropEffectNone = 0u;
    private const uint DropEffectCopy = 1u;
    private DateTime _lastDown = DateTime.MinValue;
    private VideoSurfaceDropTarget? _oleDropTarget;

    internal IOleDropTarget? OleDropTarget => _oleDropTarget;

    private void RaiseFilesDropped(string[] paths) => FilesDropped?.Invoke(paths);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Win32Point
    {
        public int X;
        public int Y;
    }

    [ComImport]
    [Guid("00000122-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IOleDropTarget
    {
        [PreserveSig]
        int DragEnter(IDataObject pDataObj, uint grfKeyState, Win32Point pt, ref uint pdwEffect);

        [PreserveSig]
        int DragOver(uint grfKeyState, Win32Point pt, ref uint pdwEffect);

        [PreserveSig]
        int DragLeave();

        [PreserveSig]
        int Drop(IDataObject pDataObj, uint grfKeyState, Win32Point pt, ref uint pdwEffect);
    }

    private sealed class VideoSurfaceDropTarget(VideoSurfaceHost owner) : IOleDropTarget
    {
        private bool _lastDragSupported;

        private static string[] ExtractPaths(IDataObject? dataObject)
        {
            if (dataObject is null)
            {
                return [];
            }

            FORMATETC format = new()
            {
                cfFormat = CfHdrop,
                ptd = nint.Zero,
                dwAspect = DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL
            };

            if (dataObject.QueryGetData(ref format) != 0)
            {
                return [];
            }

            STGMEDIUM medium = default;
            try
            {
                dataObject.GetData(ref format, out medium);
                return medium.unionmember == nint.Zero ? [] : ReadDropHandle(medium.unionmember);
            }
            catch (COMException)
            {
                return [];
            }
            finally
            {
                if (medium.unionmember != nint.Zero || medium.pUnkForRelease is not null)
                {
                    ReleaseStgMedium(ref medium);
                }
            }
        }

        public int DragEnter(IDataObject pDataObj, uint grfKeyState, Win32Point pt, ref uint pdwEffect)
        {
            string[] paths = ExtractPaths(pDataObj);
            // Non-blocking fast check on DragEnter so hovering a huge folder over Explorer never freezes UI.
            _lastDragSupported = paths.Length > 0 && MediaRegistry.HasAnyFastDropCandidate(paths);
            pdwEffect = _lastDragSupported && (pdwEffect & DropEffectCopy) != 0 ? DropEffectCopy : DropEffectNone;
            return 0;
        }

        public int DragOver(uint grfKeyState, Win32Point pt, ref uint pdwEffect)
        {
            pdwEffect = _lastDragSupported && (pdwEffect & DropEffectCopy) != 0 ? DropEffectCopy : DropEffectNone;
            return 0;
        }

        public int DragLeave()
        {
            _lastDragSupported = false;
            return 0;
        }

        public int Drop(IDataObject pDataObj, uint grfKeyState, Win32Point pt, ref uint pdwEffect)
        {
            string[] paths = ExtractPaths(pDataObj);
            bool supported = paths.Length > 0 && MediaRegistry.HasAnySupportedDrop(paths);
            _lastDragSupported = false;
            if (supported)
            {
                pdwEffect = DropEffectCopy;
                owner.RaiseFilesDropped(paths);
            }
            else
            {
                pdwEffect = DropEffectNone;
            }
            return 0;
        }
    }

    private static string[] ReadDropHandle(nint hDrop)
    {
        if (hDrop == nint.Zero)
        {
            return [];
        }

        uint count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
        if (count == 0)
        {
            return [];
        }

        List<string> dropped = new((int)Math.Min(count, 256));
        for (uint i = 0; i < count; i++)
        {
            uint len = DragQueryFileW(hDrop, i, null, 0);
            if (len == 0)
            {
                continue;
            }
            StringBuilder buffer = new((int)len + 2);
            if (DragQueryFileW(hDrop, i, buffer, (uint)buffer.Capacity) > 0)
            {
                dropped.Add(buffer.ToString());
            }
        }
        return [.. dropped];
    }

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

    private void RaiseRightClickAfterRelease()
    {
        // libmpv owns its render child HWND on a separate vo_w32 thread so WM_PARENTNOTIFY delivers
        // WM_RBUTTONDOWN cleanly; wait briefly for button release before firing so WM_RBUTTONUP never dismisses ContextMenu.
        GetCursorPos(out Win32Point downPt);
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 20; i++)
            {
                if ((GetAsyncKeyState(VkRButton) & 0x8000) == 0)
                {
                    break;
                }
                await Task.Delay(15).ConfigureAwait(false);
            }
            GetCursorPos(out Win32Point upPt);
            int x = upPt.X != 0 || upPt.Y != 0 ? upPt.X : downPt.X;
            int y = upPt.X != 0 || upPt.Y != 0 ? upPt.Y : downPt.Y;
            _ = Dispatcher.BeginInvoke(() => VideoRightClicked?.Invoke(x, y));
        });
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmParentNotify)
        {
            int childEvent = (int)(wParam.ToInt64() & 0xFFFF);
            if (childEvent == WmLButtonDown)
            {
                DateTime now = DateTime.UtcNow;
                bool doubled = (now - _lastDown).TotalMilliseconds < 320;
                _lastDown = doubled ? DateTime.MinValue : now;
                VideoClicked?.Invoke(doubled);
            }
            else if (childEvent == WmRButtonDown)
            {
                RaiseRightClickAfterRelease();
            }
            else if (childEvent == WmCreate && lParam != nint.Zero)
            {
                DragAcceptFiles(lParam, false);
                _ = RevokeDragDrop(lParam);
            }
        }
        else if (msg == WmRButtonUp || msg == WmContextMenu)
        {
            GetCursorPos(out Win32Point pt);
            VideoRightClicked?.Invoke(pt.X, pt.Y);
            handled = true;
            return nint.Zero;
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
            string[] dropped;
            try
            {
                dropped = ReadDropHandle(wParam);
            }
            finally
            {
                DragFinish(wParam);
            }

            handled = true;
            if (dropped.Length > 0)
            {
                RaiseFilesDropped(dropped);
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
            _oleDropTarget = new VideoSurfaceDropTarget(this);
            _ = RegisterDragDrop(ChildHandle, _oleDropTarget);
        }
        return new HandleRef(this, ChildHandle);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        _ = RevokeDragDrop(hwnd.Handle);
        DragAcceptFiles(hwnd.Handle, false);
        _oleDropTarget = null;
        DestroyWindow(hwnd.Handle);
    }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Win32Point lpPoint);

    [DllImport("user32")]
    private static extern short GetAsyncKeyState(int vKey);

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
    private static extern int RegisterDragDrop(nint hwnd, IOleDropTarget pDropTarget);

    [DllImport("ole32")]
    private static extern int RevokeDragDrop(nint hwnd);

    [DllImport("ole32")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);
}
