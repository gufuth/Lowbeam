using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Lowbeam.App;

/// <summary>
/// Everyday keys: Space, arrows, M, F, [ and ]. The video surface is a native window that swallows
/// key presses, so these are polled the same way F11 is.
/// </summary>
public partial class MainWindow
{
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkAlt = 0x12;
    private static readonly int[] PlaybackVirtualKeys =
        [0x09, 0x20, 0x25, 0x26, 0x27, 0x28, 0x4D, 0x46, 0x52, 0x4A, 0x4B, 0x4C, 0xDB, 0xDD, 0xBC, 0xBE, 0x08, 0x5A, 0xBB, 0xBD, 0x6B, 0x6D, 0x30, 0x60, 0x53, 0x49, 0x4F];

    private static bool IsTypingControlFocused =>
        Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox;

    private bool EdgeKey(int id, bool down)
    {
        if (!down)
        {
            _keyHeldTicks.Remove(id);
            return false;
        }
        _keyHeldTicks.TryGetValue(id, out int held);
        _keyHeldTicks[id] = held + 1;
        return held == 0;
    }

    private readonly Dictionary<int, int> _keyHeldTicks = [];
    private double _playbackRate = 1.0;
    private DispatcherTimer? _playbackKeyTimer;
    private bool _keyBusy;

    private void EnsurePlaybackKeyTimer()
    {
        if (_playbackKeyTimer is not null)
        {
            return;
        }

        // About 60 checks a second while Lowbeam is active; skips polling completely when minimized or in background.
        _playbackKeyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _playbackKeyTimer.Tick += (_, _) =>
        {
            if (!IsActive || WindowState == WindowState.Minimized) return;
            PollPlaybackKeys(GetForegroundWindow() == new WindowInteropHelper(this).Handle);
        };
        _playbackKeyTimer.Start();
    }

    private void PollPlaybackKeys(bool ours)
    {
        bool ctrl = (GetAsyncKeyState(VkControl) & 0x8000) != 0;
        bool shift = (GetAsyncKeyState(VkShift) & 0x8000) != 0;
        bool alt = (GetAsyncKeyState(VkAlt) & 0x8000) != 0;
        bool typing = IsTypingControlFocused;

        if (ours && ctrl && !alt && !typing)
        {
            if (EdgeKey(2049, (GetAsyncKeyState(0x4B) & 0x8000) != 0))
            {
                OpenCommandPalette();
                return;
            }
            if (EdgeKey(2050, (GetAsyncKeyState(0x49) & 0x8000) != 0)) // Ctrl+I — Media Info HUD
            {
                ToggleMediaInfoHud();
                return;
            }
            if (EdgeKey(2051, (GetAsyncKeyState(0x43) & 0x8000) != 0) && !AnyScreenOpen) // Ctrl+C — Copy Frame / Photo
            {
                CopyCurrentFrameOrPhotoToClipboard();
                return;
            }
            if (EdgeKey(2052, (GetAsyncKeyState(0x21) & 0x8000) != 0) && !AnyScreenOpen) // Ctrl+PageUp — Prev Chapter
            {
                _ = JumpChapterAsync(-1);
                return;
            }
            if (EdgeKey(2053, (GetAsyncKeyState(0x22) & 0x8000) != 0) && !AnyScreenOpen) // Ctrl+PageDown — Next Chapter
            {
                _ = JumpChapterAsync(1);
                return;
            }
        }
        else
        {
            _keyHeldTicks.Remove(2049);
            _keyHeldTicks.Remove(2050);
            _keyHeldTicks.Remove(2051);
            _keyHeldTicks.Remove(2052);
            _keyHeldTicks.Remove(2053);
        }

        // Shift+I — Media Info HUD (guarded away from bare I = ClipMarkIn)
        if (EdgeKey(2054, ours && shift && !ctrl && !alt && !typing && (GetAsyncKeyState(0x49) & 0x8000) != 0))
        {
            ToggleMediaInfoHud();
            return;
        }

        // ? (Shift + /) — Shortcut Cheat Sheet
        if (EdgeKey(2055, ours && shift && !ctrl && !alt && !typing && (GetAsyncKeyState(0xBF) & 0x8000) != 0))
        {
            ToggleShortcutSheet();
            return;
        }

        if (ours && _embedded && !AnyScreenOpen && _engine?.HasCompareTrack == true && !typing)
        {
            bool holdOrig = (GetAsyncKeyState(0xDC) & 0x8000) != 0; // Backslash (\)
            _engine.SetCompareHoldOriginal(holdOrig);
        }
        else if (_engine?.HasCompareTrack == true)
        {
            _engine.SetCompareHoldOriginal(false);
        }

        if (ours && _embedded && !AnyScreenOpen && _zoom > 1.001 && ctrl && !typing)
        {
            foreach (int pk in new[] { 0x25, 0x26, 0x27, 0x28 })
            {
                bool pd = (GetAsyncKeyState(pk) & 0x8000) != 0;
                int id = 1000 + pk;
                if (!pd) { _keyHeldTicks.Remove(id); continue; }
                _keyHeldTicks.TryGetValue(id, out int ph);
                _keyHeldTicks[id] = ph + 1;
                if (ph == 0 || (ph > 12 && ph % 3 == 0))
                {
                    PanZoom(pk == 0x25 ? -0.15 : pk == 0x27 ? 0.15 : 0, pk == 0x26 ? -0.15 : pk == 0x28 ? 0.15 : 0);
                }
            }
        }

        bool blocked = !ours || !_embedded || _lastReport?.Status != ProbeStatus.Ready || AnyScreenOpen ||
            ctrl || alt || typing ||
            Keyboard.FocusedElement is Slider or ListBox or ListBoxItem or ComboBox;
        foreach (int key in PlaybackVirtualKeys)
        {
            // Space on a focused button or open menu belongs to that control, not to playback.
            bool ownedByControl = key == 0x20 && (Keyboard.FocusedElement is System.Windows.Controls.Primitives.ButtonBase or MenuItem ||
                ContextMenuService.GetContextMenu(this) is { IsOpen: true });
            // Guard bare I (0x49) and O (0x4F) against Shift so Shift+I opens Media Info HUD instead of ClipMarkIn.
            bool shiftBlocked = shift && key is 0x49 or 0x4F;
            bool down = !blocked && !ownedByControl && !shiftBlocked && (GetAsyncKeyState(key) & 0x8000) != 0;
            if (!down)
            {
                _keyHeldTicks.Remove(key);
                continue;
            }

            _keyHeldTicks.TryGetValue(key, out int held);
            _keyHeldTicks[key] = held + 1;
            bool repeatable = key is 0x25 or 0x26 or 0x27 or 0x28 or 0xBC or 0xBE or 0x4A;
            // First press fires once; arrows, J rewind, and frame-step keep firing smoothly after a short hold.
            int repeatInterval = key is 0xBC or 0xBE ? 4 : 6;
            if (held == 0 || (repeatable && held > 16 && held % repeatInterval == 0))
            {
                _ = RunPlaybackKeyAsync(key);
            }
        }
    }

    private async Task RunPlaybackKeyAsync(int key)
    {
        // One key action at a time: a second tap while the first is still being checked is dropped, not stacked.
        if (_keyBusy)
        {
            return;
        }

        _keyBusy = true;
        try
        {
            await RunPlaybackKeyCoreAsync(key);
        }
        finally
        {
            _keyBusy = false;
        }
    }

    private async Task RunPlaybackKeyCoreAsync(int key)
    {
        bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
        switch (key)
        {
            case 0x09:
                ToggleFocusMode();
                break;
            case 0x20:
                PlayPauseButton_Click(PlayPauseButton, new RoutedEventArgs());
                break;
            case 0x25:
            case 0x27:
                {
                    long step = (shift ? 30_000 : 5_000) * (key == 0x25 ? -1 : 1);
                    long target = Math.Clamp((long)TimelineSlider.Value + step, 0, (long)Math.Max(0, TimelineSlider.Maximum - 500));
                    await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, target));
                    ActionStatusText.Text = $"{(step < 0 ? "Back" : "Forward")} {Math.Abs(step) / 1000} seconds";
                    break;
                }
            case 0x26:
            case 0x28:
                {
                    long volume = Math.Clamp((long)Math.Round(VolumeSlider.Value) + (key == 0x26 ? 5 : -5), 0, 100);
                    await ExecuteControlAsync(new ControlRequest(ControlKind.Volume, volume));
                    ActionStatusText.Text = $"Volume {volume}%";
                    break;
                }
            case 0x4D:
                MuteButton_Click(MuteButton, new RoutedEventArgs());
                break;
            case 0x52:
                RepeatButton_Click(RepeatButton, new RoutedEventArgs());
                break;
            case 0x46:
                if (_miniPlayer) SetMiniPlayer(false);
                SetFullscreen(!_fullscreen);
                break;
            case 0xDB:
            case 0xDD:
                await SetSpeedAsync(Math.Clamp(_playbackRate + (key == 0xDD ? 0.25 : -0.25), 0.25, 4.0));
                break;
            case 0x5A:
            case 0xBB:
            case 0xBD:
            case 0x6B:
            case 0x6D:
            case 0x30:
            case 0x60:
                ZoomKey(key);
                break;
            case 0x53:
                TakeScreenshot();
                break;
            case 0x49:
                ClipMarkIn();
                break;
            case 0x4F:
                ClipMarkOut();
                break;
            case 0x4A: // J — Pro editor shuttle rewind (step back 2s smoothly)
                await SeekByAsync(-2_000);
                ActionStatusText.Text = "Shuttle back (J)";
                break;
            case 0x4B: // K — Pro editor shuttle pause & reset speed to 1x
                await SetSpeedAsync(1.0);
                await ExecuteControlAsync(new ControlRequest(ControlKind.Pause, 1));
                ActionStatusText.Text = "Shuttle pause (K)";
                break;
            case 0x4C: // L — Pro editor shuttle forward (1x -> 1.5x -> 2x -> 4x)
                {
                    EngineSnapshot? snapL = _engine?.Read();
                    bool wasPaused = snapL?.StateCode == EngineSnapshot.StatePaused;
                    double nextRate = wasPaused ? 1.0 : _playbackRate switch
                    {
                        < 1.4 => 1.5,
                        < 1.9 => 2.0,
                        < 3.5 => 4.0,
                        _ => 1.0
                    };
                    await SetSpeedAsync(nextRate);
                    if (wasPaused)
                    {
                        await ExecuteControlAsync(new ControlRequest(ControlKind.Play, 2));
                    }
                    ActionStatusText.Text = $"Shuttle forward {nextRate:0.##}× (L)";
                    break;
                }
            case 0xBC:
            case 0xBE:
                await StepFrameSmoothAsync(forward: key == 0xBE);
                break;
            case 0x08:
                await SetSpeedAsync(1.0);
                ActionStatusText.Text = "Normal speed";
                break;
        }
    }
}
