using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Lowbeam.App;

/// <summary>
/// Phases 2–4 Everyday QoL, Engine Frontier (.cube LUT, Cinema Live, Deinterlace, RTX HDR, VMAF Shrink),
/// and Harmonic Audio/Subs Frontier (Presets, Per-File Resume, Media Info HUD, Shortcut Sheet, Context Menus,
/// Meta Stem-Fission De-Reverb, alass Auto-Sync, Dual Subs, Timing/Style controls, Silence Slider, TransNetV2 Chapters).
/// </summary>
public partial class MainWindow
{
    private readonly PerFileStateStore _perFileStateStore = new();
    private readonly PresetStore _presetStore = new();
    private MediaInfoHudOverlay? _mediaInfoHud;
    private DispatcherTimer? _mediaInfoTimer;

    private string? _activeLutPath;
    private double _activeLutStrength = 100.0;
    private bool _syncingPresetUi;
    private bool _syncingCacheUi;
    private bool _syncingDualSubUi;

    private bool _deClipEnabled;
    private bool _metaDeReverbLiveActive;
    private string? _metaDeReverbLiveWavPath;
    private string? _lastSamAudioPrompt;
    private CancellationTokenSource? _metaDeReverbCts;
    private CancellationTokenSource? _alassSyncCts;
    private CancellationTokenSource? _vmafShrinkCts;
    private CancellationTokenSource? _transNetCts;
    private CancellationTokenSource? _silencePreviewCts;
    private double _silenceThresholdDb = -35.0;
    private double _silenceMinSec = 0.6;
    private List<(string Title, long TimeMs)> _videoChapters = [];

    // =========================================================================
    // 1. Per-File State Memory (Auto-Resume + Look / LUT / Speed / Delays)
    // =========================================================================

    private void SaveCurrentPerFileState()
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media) || MediaRegistry.IsImage(media))
        {
            return;
        }
        try
        {
            EngineSnapshot? snap = _engine?.Read();
            long posMs = snap?.PositionMilliseconds ?? (long)Math.Max(0, TimelineSlider?.Value ?? 0);
            long durMs = snap?.LengthMilliseconds ?? (long)Math.Max(0, TimelineSlider?.Maximum ?? 0);
            double rate = snap?.Rate > 0 ? snap.Rate : _playbackRate;
            double audioDelay = _engine?.GetDelaySeconds(audio: true) ?? 0.0;
            double subDelay = _engine?.GetDelaySeconds(audio: false) ?? 0.0;
            _perFileStateStore.Upsert(new PerFileMediaState(
                media,
                posMs,
                durMs,
                rate,
                CurrentLook.IsNeutral ? null : CurrentLook,
                audioDelay,
                subDelay,
                1.0,
                _activeLutPath,
                _activeLutStrength,
                DateTimeOffset.UtcNow));
        }
        catch
        {
        }
    }

    private void ApplySavedPerFileState(string mediaPath)
    {
        // Always clear prior video's LUT cleanly on open
        ClearActiveLutInternal(updateEngine: false);
        _metaDeReverbLiveActive = false;
        _metaDeReverbLiveWavPath = null;

        if (!_perFileStateStore.AutoResumeEnabled) return;
        PerFileMediaState? state = _perFileStateStore.TryGet(mediaPath);
        if (state is null) return;

        if (state.PlaybackRate is >= 0.25 and <= 4.0 && Math.Abs(state.PlaybackRate - 1.0) > 0.01)
        {
            _playbackRate = state.PlaybackRate;
            _engine?.SetRate(state.PlaybackRate);
            if (SpeedButton is not null) SpeedButton.Tag = $"{state.PlaybackRate:0.##}×";
        }
        if (state.Look is { } savedLook && !savedLook.IsNeutral)
        {
            ApplyLookToSliders(savedLook);
        }
        if (!string.IsNullOrWhiteSpace(state.LutPath) && File.Exists(state.LutPath))
        {
            ApplyCubeLut(state.LutPath, state.LutStrength);
        }
        if (Math.Abs(state.AudioDelaySeconds) > 0.01)
        {
            _engine?.NudgeDelay(audio: true, state.AudioDelaySeconds);
        }
        if (Math.Abs(state.SubtitleDelaySeconds) > 0.01)
        {
            _engine?.NudgeDelay(audio: false, state.SubtitleDelaySeconds);
        }
    }

    private void ApplyLookToSliders(PictureLook look)
    {
        _picLoading = true;
        try
        {
            PicShadows.Value = look.Shadows;
            PicBrightness.Value = look.Brightness;
            PicContrast.Value = look.Contrast;
            PicColour.Value = look.Colour;
            PicTemp.Value = look.Temp;
            PicTint.Value = look.Tint;
            PicHue.Value = look.Hue;
            PicGrain.Value = look.Grain;
            PicSharp.Value = look.Sharp;
            PicBanding.Value = look.Banding;
            PicClarity.Value = look.Clarity;
        }
        finally
        {
            _picLoading = false;
        }
        UpdatePictureLabels();
        _engine?.SetPicture(look);
        RefreshBrighterLamp();
    }

    // =========================================================================
    // 2. Settings 3-Tab Switcher, Auto-Resume & Global LRU Cache Controls
    // =========================================================================

    private void SettingsSubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (SettingsTabGeneralPanel is null || SettingsTabEnginesPanel is null || SettingsTabCloudPanel is null)
        {
            return;
        }
        SettingsTabGeneralPanel.Visibility = SettingsTabGeneral?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsTabEnginesPanel.Visibility = SettingsTabEngines?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsTabCloudPanel.Visibility = SettingsTabCloud?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SettingsAutoResumeToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = SettingsAutoResumeToggle?.IsChecked == true;
        _perFileStateStore.AutoResumeEnabled = on;
        SettingsStatusText.Text = on
            ? "Auto-resume enabled — Lowbeam remembers your spot, speed, and Look per file."
            : "Auto-resume off — files open from 0:00 unless you click Resume.";
    }

    private void RefreshCacheSettingsUi()
    {
        _syncingCacheUi = true;
        try
        {
            if (SettingsAutoResumeToggle is not null)
            {
                SettingsAutoResumeToggle.IsChecked = _perFileStateStore.AutoResumeEnabled;
            }
            long capGb = Math.Max(1, LowbeamCacheManager.GetMaxCacheBytes() / (1024L * 1024 * 1024));
            if (SettingsCacheCapCombo is not null)
            {
                foreach (ComboBoxItem item in SettingsCacheCapCombo.Items.OfType<ComboBoxItem>())
                {
                    if (item.Tag is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long gb) && gb == capGb)
                    {
                        SettingsCacheCapCombo.SelectedItem = item;
                        break;
                    }
                }
            }
        }
        finally
        {
            _syncingCacheUi = false;
        }

        _ = Task.Run(() => LowbeamCacheManager.ComputeTotalCacheBytes()).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
            {
                long used = t.Result;
                long cap = LowbeamCacheManager.GetMaxCacheBytes();
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (SettingsCacheUsageText is not null)
                    {
                        SettingsCacheUsageText.Text = $"Using {LowbeamCacheManager.FormatBytes(used)} of {LowbeamCacheManager.FormatBytes(cap)} cap (saved subtitles are never deleted)";
                    }
                });
            }
        });
    }

    private void SettingsCacheCapCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCacheUi || !IsLoaded || SettingsCacheCapCombo?.SelectedItem is not ComboBoxItem { Tag: string s } ||
            !long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long gb))
        {
            return;
        }
        LowbeamCacheManager.SetMaxCacheBytes(gb * 1024L * 1024 * 1024);
        _ = Task.Run(() => LowbeamCacheManager.PruneToBudget()).ContinueWith(_ => Dispatcher.BeginInvoke(RefreshCacheSettingsUi));
        if (SettingsStatusText is not null)
        {
            SettingsStatusText.Text = $"Cache cap set to {gb} GB (oldest temp stems/scenes auto-cleaned).";
        }
    }

    private async void SettingsClearCacheBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsClearCacheBtn is not null) SettingsClearCacheBtn.IsEnabled = false;
        try
        {
            CachePruneReport report = await Task.Run(() => LowbeamCacheManager.ClearAllCaches());
            RefreshCacheSettingsUi();
            string msg = report.EntriesRemoved > 0
                ? $"Cleared {LowbeamCacheManager.FormatBytes(report.BytesFreed)} ({report.EntriesRemoved} cached items). Saved subtitles untouched."
                : "Cache is already clean.";
            if (SettingsStatusText is not null) SettingsStatusText.Text = msg;
            ActionStatusText.Text = msg;
            ShowToast(msg, null);
        }
        finally
        {
            if (SettingsClearCacheBtn is not null) SettingsClearCacheBtn.IsEnabled = true;
        }
    }

    // =========================================================================
    // 3. Floating Media Info HUD (Ctrl+I / Shift+I) & Shortcut Sheet (?)
    // =========================================================================

    private void TopBarInfoBtn_Click(object sender, RoutedEventArgs e) => ToggleMediaInfoHud();

    private void ToggleMediaInfoHud()
    {
        _mediaInfoHud ??= new MediaInfoHudOverlay(SessionSurface);
        if (_mediaInfoHud.IsOpen)
        {
            _mediaInfoHud.Hide();
            _mediaInfoTimer?.Stop();
            return;
        }

        UpdateMediaInfoHudContent();
        _mediaInfoTimer ??= CreateMediaInfoTimer();
        _mediaInfoTimer.Start();
    }

    private DispatcherTimer CreateMediaInfoTimer()
    {
        DispatcherTimer t = new() { Interval = TimeSpan.FromMilliseconds(500) };
        t.Tick += (_, _) =>
        {
            if (_mediaInfoHud?.IsOpen == true) UpdateMediaInfoHudContent();
            else t.Stop();
        };
        return t;
    }

    private void UpdateMediaInfoHudContent()
    {
        if (_mediaInfoHud is null) return;
        List<(string Label, string Value)> rows = [];
        string title = "MEDIA INFO (Ctrl+I)";

        if (_activeMode == AppMode.Pictures && _currentPicturePath is { } pic && File.Exists(pic))
        {
            FileInfo fi = new(pic);
            title = Path.GetFileName(pic);
            rows.Add(("Mode", "Pictures Mode"));
            rows.Add(("Size", LowbeamCacheManager.FormatBytes(fi.Length)));
            rows.Add(("Format", Path.GetExtension(pic).TrimStart('.').ToUpperInvariant()));
            if (!string.IsNullOrWhiteSpace(PicturesMetaText?.Text)) rows.Add(("Details", PicturesMetaText.Text));
        }
        else if (_engine is { HasMedia: true })
        {
            title = _ownedMediaPath is not null ? Path.GetFileName(_ownedMediaPath) : "Playing";
            rows.AddRange(_engine.ReadMediaInfoRows(GetActiveAudioChainSummary()));
            if (!string.IsNullOrWhiteSpace(_activeLutPath))
            {
                rows.Add(("3D LUT", $"{Path.GetFileName(_activeLutPath)} ({Math.Round(_activeLutStrength):0}%)"));
            }
            if (_videoChapters.Count > 0)
            {
                rows.Add(("Chapters", $"{_videoChapters.Count} loaded (Ctrl+PgUp/PgDn)"));
            }
        }
        else
        {
            rows.Add(("Status", "No media loaded"));
        }

        if (_mediaInfoHud.IsOpen) _mediaInfoHud.Update(title, rows);
        else _mediaInfoHud.Show(title, rows);
    }

    private void TopBarShortcutsBtn_Click(object sender, RoutedEventArgs e) => ToggleShortcutSheet();

    private void ToggleShortcutSheet()
    {
        if (ShortcutSheetOverlay is null) return;
        if (ShortcutSheetOverlay.Visibility == Visibility.Visible)
        {
            CloseShortcutSheet();
            return;
        }
        _ = CaptureFrozenBackdropForModalAsync();
        CloseCommandPalette();
        ShortcutSheetOverlay.Visibility = Visibility.Visible;
        UpdateVideoStageVisibility();
    }

    private void CloseShortcutSheet()
    {
        if (ShortcutSheetOverlay is null || ShortcutSheetOverlay.Visibility != Visibility.Visible) return;
        ShortcutSheetOverlay.Visibility = Visibility.Collapsed;
        UpdateVideoStageVisibility();
    }

    private void ShortcutSheetBackdrop_Click(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ShortcutSheetOverlay)) CloseShortcutSheet();
    }

    private void ShortcutSheetClose_Click(object sender, RoutedEventArgs e) => CloseShortcutSheet();

    // =========================================================================
    // 4. Non-Blackout Frozen Backdrop for Modals (Ctrl+K, ?, Settings)
    // =========================================================================

    private async Task CaptureFrozenBackdropForModalAsync()
    {
        if (VideoFrozenBackdropImage is null || !_videoPlaying || _audioOnly || _activeMode != AppMode.Watch ||
            _ownedMediaPath is not { } media || !File.Exists(media))
        {
            return;
        }
        double posSec = Math.Max(0, (_engine?.Read()?.PositionMilliseconds ?? 0) / 1000.0);
        try
        {
            BitmapSource? frame = await Task.Run(() => GrabQuickPreviewFrame(media, posSec)).ConfigureAwait(false);
            if (frame is not null)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (VideoFrozenBackdropImage is not null)
                    {
                        VideoFrozenBackdropImage.Source = frame;
                        if (AnyScreenOpen && _activeMode == AppMode.Watch && _videoPlaying && !_audioOnly)
                        {
                            VideoFrozenBackdropImage.Visibility = Visibility.Visible;
                        }
                    }
                });
            }
        }
        catch
        {
        }
    }

    private static BitmapSource? GrabQuickPreviewFrame(string mediaPath, double posSeconds)
    {
        FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
        if (!ff.Ready) return null;
        string tmp = Path.Combine(Path.GetTempPath(), $"lowbeam_modal_{Guid.NewGuid():N}.jpg");
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = ff.FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (string a in new[]
            {
                "-hide_banner", "-loglevel", "error", "-y",
                "-ss", posSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", mediaPath, "-frames:v", "1", "-q:v", "4", tmp
            })
            {
                psi.ArgumentList.Add(a);
            }
            using Process? p = Process.Start(psi);
            if (p is null) return null;
            _ = p.StandardError.ReadToEnd();
            p.WaitForExit(1800);
            if (!File.Exists(tmp) || new FileInfo(tmp).Length < 256) return null;
            byte[] bytes = File.ReadAllBytes(tmp);
            using MemoryStream ms = new(bytes);
            BitmapImage bmp = new();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    // =========================================================================
    // 5. Right-Click Context Menus (Video, Waveform, Pictures)
    // =========================================================================

    private static MenuItem MakeCtxItem(string header, Action click)
    {
        MenuItem item = new() { Header = header };
        item.Click += (_, _) => click();
        return item;
    }

    private void ShowVideoContextMenu()
    {
        if (AnyScreenOpen || _activeMode != AppMode.Watch) return;
        ContextMenu menu = new()
        {
            Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("EdgeBrush"),
            BorderThickness = new Thickness(1)
        };
        menu.Items.Add(MakeCtxItem("Play / Pause (Space)", () => PlayPauseButton_Click(PlayPauseButton, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCtxItem("Copy Current Frame (Ctrl+C)", CopyCurrentFrameOrPhotoToClipboard));
        menu.Items.Add(MakeCtxItem("Send Frame to Pictures Mode", () => SendCurrentFrameToPictures_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Take Screenshot (S)", () => TakeScreenshot()));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCtxItem("Mark Trim Start (I)", ClipMarkIn));
        menu.Items.Add(MakeCtxItem("Mark Trim End (O)", ClipMarkOut));
        menu.Items.Add(MakeCtxItem("Open Trim Bar", () => ClipButton_Click(ClipButton, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCtxItem("Auto-Sync Subtitles (alass)", () => AlassAutoSyncSubs_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Compare with Another Video…", () => CompareWithAnotherVideo_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Media Info HUD (Ctrl+I)", ToggleMediaInfoHud));
        menu.Items.Add(MakeCtxItem("Keyboard Shortcuts (?)", ToggleShortcutSheet));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCtxItem(_fullscreen ? "Exit Fullscreen (F11)" : "Fullscreen (F11)", () => SetFullscreen(!_fullscreen)));
        menu.PlacementTarget = VideoStage;
        menu.IsOpen = true;
    }

    private void ShowWaveformContextMenu()
    {
        ContextMenu menu = new()
        {
            Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("EdgeBrush"),
            BorderThickness = new Thickness(1)
        };
        menu.Items.Add(MakeCtxItem("Play / Pause (Space)", () => PlayPauseButton_Click(PlayPauseButton, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCtxItem("Mark Start (I)", ClipMarkIn));
        menu.Items.Add(MakeCtxItem("Mark End (O)", ClipMarkOut));
        menu.Items.Add(MakeCtxItem("Clear Markers", ClipClear));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCtxItem(SoundWaveform.SelectRangeMode ? "Switch to Scrub Mode" : "Switch to Drag-Select Mode", () =>
        {
            SoundWaveform.SelectRangeMode = !SoundWaveform.SelectRangeMode;
            if (SoundWaveformSelectToggle is not null) SoundWaveformSelectToggle.IsChecked = SoundWaveform.SelectRangeMode;
        }));
        menu.Items.Add(MakeCtxItem("Reset Waveform Zoom (1×)", () => SoundWaveform.ResetZoom()));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCtxItem("Remove Dead Air (Save Copy)", () => RemoveDeadAir_Click(this, new RoutedEventArgs())));
        menu.Items.Add(MakeCtxItem("Auto-Sync Subtitles (alass)", () => AlassAutoSyncSubs_Click(this, new RoutedEventArgs())));
        menu.PlacementTarget = SoundWaveform;
        menu.IsOpen = true;
    }

    // =========================================================================
    // 6. Ctrl+C Copy Frame/Photo, Send Frame to Pictures & 2-Video Compare
    // =========================================================================

    private void CopyFrameButton_Click(object sender, RoutedEventArgs e) => CopyCurrentFrameOrPhotoToClipboard();

    private void CopyCurrentFrameOrPhotoToClipboard()
    {
        if (_activeMode == AppMode.Pictures)
        {
            PictureCopyImage_Click(PictureCopyImageBtn, new RoutedEventArgs());
            return;
        }
        if (_engine is not { HasMedia: true } || _audioOnly)
        {
            ActionStatusText.Text = "Open a video first to copy a frame.";
            return;
        }
        string tempPng = Path.Combine(Path.GetTempPath(), $"lowbeam_clipframe_{Guid.NewGuid():N}.png");
        _ = Task.Run(() =>
        {
            bool ok = _engine.TakeScreenshot(tempPng);
            if (!ok || !File.Exists(tempPng)) return (BitmapSource?)null;
            byte[] bytes = File.ReadAllBytes(tempPng);
            using MemoryStream ms = new(bytes);
            BitmapImage bmp = new();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            try { File.Delete(tempPng); } catch { }
            return (BitmapSource)bmp;
        }).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result is { } img)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        Clipboard.SetImage(img);
                        ActionStatusText.Text = "Copied current video frame to clipboard";
                        ShowToast("Copied frame to clipboard (Ctrl+V anywhere).", null);
                    }
                    catch (Exception ex)
                    {
                        ActionStatusText.Text = $"Clipboard copy failed: {ex.Message}";
                    }
                });
            }
        });
    }

    private async void SendCurrentFrameToPictures_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media) || _audioOnly || _engine is not { HasMedia: true })
        {
            ShowToast("Open a video first to send a frame to Pictures Mode.", null);
            return;
        }
        string outDir = Path.Combine(Path.GetTempPath(), "lowbeam_frames");
        Directory.CreateDirectory(outDir);
        string stem = Path.GetFileNameWithoutExtension(media);
        long posMs = _engine.Read()?.PositionMilliseconds ?? 0;
        string pngPath = Path.Combine(outDir, $"{stem}_{ClipTime(posMs).Replace(':', '.')}.png");
        for (int n = 2; File.Exists(pngPath); n++)
        {
            pngPath = Path.Combine(outDir, $"{stem}_{ClipTime(posMs).Replace(':', '.')} ({n}).png");
        }
        ActionStatusText.Text = "Capturing frame for Pictures Mode…";
        bool ok = await Task.Run(() => _engine.TakeScreenshot(pngPath));
        if (!ok || !File.Exists(pngPath))
        {
            ShowToast("Could not capture current frame.", null);
            return;
        }
        _engine.Pause();
        OpenPictureInPicturesMode(pngPath);
        ShowToast("Opened video frame in Pictures Mode — restore, crop, or upscale freely.", null);
    }

    private void CompareWithAnotherVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media) || MediaRegistry.IsAudio(media))
        {
            ShowToast("Open a video first, then pick a second video to compare against.", null);
            return;
        }
        OpenFileDialog dlg = new()
        {
            Title = "Choose Second Video to Compare Side-by-Side",
            Filter = "Video Files|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.m4v;*.ts;*.mts|All Files|*.*",
            InitialDirectory = Path.GetDirectoryName(media) ?? string.Empty,
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true || !File.Exists(dlg.FileName)) return;

        VideoCompareRuntimeValidation runtime = VideoCompareRuntimeValidator.Validate();
        if (runtime.Ready)
        {
            try
            {
                VideoCompareLaunchPlan plan = VideoCompareService.CreatePlan(media, dlg.FileName);
                _ = VideoCompareService.Launch(runtime, plan);
                ActionStatusText.Text = $"Comparing with {Path.GetFileName(dlg.FileName)}";
                return;
            }
            catch (Exception ex)
            {
                ShowToast($"External video-compare failed ({ex.Message}); trying in-window compare…", null);
            }
        }
        // Fallback to in-window Split-Wipe compare if external video-compare isn't installed
        OfferWatchCompare(dlg.FileName, isWholeVideo: true);
    }

    // =========================================================================
    // 7. Saved Look & Audio Presets
    // =========================================================================

    private void RefreshPresetCombos()
    {
        _syncingPresetUi = true;
        try
        {
            if (LookPresetCombo is not null)
            {
                LookPresetCombo.Items.Clear();
                foreach (SavedLookPreset p in _presetStore.GetLookPresets())
                {
                    LookPresetCombo.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p });
                }
                if (LookPresetCombo.Items.Count > 0) LookPresetCombo.SelectedIndex = 0;
            }
            if (AudioPresetCombo is not null)
            {
                AudioPresetCombo.Items.Clear();
                foreach (SavedAudioPreset p in _presetStore.GetAudioPresets())
                {
                    AudioPresetCombo.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p });
                }
                if (AudioPresetCombo.Items.Count > 0) AudioPresetCombo.SelectedIndex = 0;
            }
        }
        finally
        {
            _syncingPresetUi = false;
        }
    }

    private void LookPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPresetUi || !IsLoaded || LookPresetCombo?.SelectedItem is not ComboBoxItem { Tag: SavedLookPreset preset }) return;
        ApplyLookToSliders(preset.Look);
        if (!string.IsNullOrWhiteSpace(preset.LutPath) && File.Exists(preset.LutPath))
        {
            ApplyCubeLut(preset.LutPath, preset.LutStrength);
        }
        else if (preset.Look.IsNeutral)
        {
            ClearActiveLutInternal();
        }
        ActionStatusText.Text = $"Look preset: {preset.Name}";
    }

    private void SaveLookPreset_Click(object sender, RoutedEventArgs e)
    {
        string name = PromptShortName("Save Look Preset", "Preset name (e.g. Warm Night, Clean VHS):", $"Look {DateTime.Now:MMM d HH:mm}");
        if (string.IsNullOrWhiteSpace(name)) return;
        _presetStore.SaveLookPreset(new SavedLookPreset(name, CurrentLook, _activeLutPath, _activeLutStrength));
        RefreshPresetCombos();
        ShowToast($"Saved Look preset \"{name}\".", null);
    }

    private void DeleteLookPreset_Click(object sender, RoutedEventArgs e)
    {
        if (LookPresetCombo?.SelectedItem is not ComboBoxItem { Tag: SavedLookPreset preset }) return;
        if (preset.IsBuiltIn)
        {
            ShowToast("Built-in presets cannot be deleted.", null);
            return;
        }
        if (_presetStore.DeleteLookPreset(preset.Name))
        {
            RefreshPresetCombos();
            ShowToast($"Deleted Look preset \"{preset.Name}\".", null);
        }
    }

    private void AudioPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPresetUi || !IsLoaded || AudioPresetCombo?.SelectedItem is not ComboBoxItem { Tag: SavedAudioPreset preset }) return;
        _voiceBoost = preset.VoiceBoost;
        _liveNoiseReduction = preset.NoiseReduction;
        if (_engine is not null)
        {
            _engine.VoiceBoost = preset.VoiceBoost;
            _engine.VoiceAmount = preset.VoiceAmount;
            _engine.NightMode = preset.NightMode;
            _engine.NoiseReduction = preset.NoiseReduction;
            _engine.AutoLevelVolume = preset.AutoLevel;
        }
        _picLoading = true;
        try
        {
            PicVoices.Value = preset.VoiceBoost ? preset.VoiceAmount : 0;
            if (SoundInspectorVoicesSlider is not null) SoundInspectorVoicesSlider.Value = PicVoices.Value;
        }
        finally { _picLoading = false; }
        if (WatchNightModeToggle is not null) WatchNightModeToggle.IsChecked = preset.NightMode;
        if (WatchRemoveNoiseToggle is not null) WatchRemoveNoiseToggle.IsChecked = preset.NoiseReduction;
        if (SoundAutoLevelToggle is not null) SoundAutoLevelToggle.IsChecked = preset.AutoLevel;
        EnhanceCopyService.StemEngine = NormalizeStemEngine(preset.StemEngine);
        SaveStemEngine(EnhanceCopyService.StemEngine);
        SyncStemEngineCombos();
        RefreshVoiceBoostButton();
        RefreshSoundModeButtons();
        UpdatePictureLabels();
        UpdateActiveAudioChainPill();
        ActionStatusText.Text = $"Audio preset: {preset.Name}";
    }

    private void SaveAudioPreset_Click(object sender, RoutedEventArgs e)
    {
        string name = PromptShortName("Save Audio Preset", "Preset name (e.g. Clear Dialogue, Whisper Night):", $"Audio {DateTime.Now:MMM d HH:mm}");
        if (string.IsNullOrWhiteSpace(name)) return;
        _presetStore.SaveAudioPreset(new SavedAudioPreset(
            name,
            _voiceBoost,
            PicVoices?.Value ?? 0,
            WatchNightModeToggle?.IsChecked == true,
            _liveNoiseReduction,
            _engine?.AutoLevelVolume == true,
            EnhanceCopyService.StemEngine));
        RefreshPresetCombos();
        ShowToast($"Saved Audio preset \"{name}\".", null);
    }

    private void DeleteAudioPreset_Click(object sender, RoutedEventArgs e)
    {
        if (AudioPresetCombo?.SelectedItem is not ComboBoxItem { Tag: SavedAudioPreset preset }) return;
        if (preset.IsBuiltIn)
        {
            ShowToast("Built-in presets cannot be deleted.", null);
            return;
        }
        if (_presetStore.DeleteAudioPreset(preset.Name))
        {
            RefreshPresetCombos();
            ShowToast($"Deleted Audio preset \"{preset.Name}\".", null);
        }
    }

    private string PromptShortName(string title, string label, string defaultText)
    {
        Window dlg = new()
        {
            Title = title,
            Width = 360,
            Height = 155,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (System.Windows.Media.Brush)FindResource("CanvasBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
            Owner = this
        };
        StackPanel sp = new() { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 0, 0, 8), Foreground = (System.Windows.Media.Brush)FindResource("MutedTextBrush") });
        TextBox box = new()
        {
            Text = defaultText,
            Height = 30,
            Padding = new Thickness(8, 4, 8, 4),
            Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("EdgeBrush")
        };
        box.SelectAll();
        sp.Children.Add(box);
        StackPanel row = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        Button cancel = new() { Content = "Cancel", Width = 72, Height = 28, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        Button ok = new() { Content = "Save", Width = 72, Height = 28, IsDefault = true };
        ok.Click += (_, _) => dlg.DialogResult = true;
        row.Children.Add(cancel);
        row.Children.Add(ok);
        sp.Children.Add(row);
        dlg.Content = sp;
        dlg.Loaded += (_, _) => box.Focus();
        return dlg.ShowDialog() == true ? box.Text.Trim() : string.Empty;
    }

    // =========================================================================
    // 8. Phase 3 Engine & Export Controls (.cube LUT, Deinterlace, RTX HDR, VMAF)
    // =========================================================================

    private void PickCubeLut_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new()
        {
            Title = "Load .cube 3D LUT Color Look",
            Filter = "3D LUT Files (*.cube)|*.cube|All Files|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true || !File.Exists(dlg.FileName)) return;
        ApplyCubeLut(dlg.FileName, PicLutStrengthSlider?.Value ?? 100.0);
    }

    private void ApplyCubeLut(string cubePath, double strength)
    {
        _activeLutPath = cubePath;
        _activeLutStrength = Math.Clamp(strength, 0.0, 100.0);
        if (WatchLutNameText is not null) WatchLutNameText.Text = Path.GetFileName(cubePath);
        if (WatchLutClearBtn is not null) WatchLutClearBtn.Visibility = Visibility.Visible;
        if (PicLutStrengthRow is not null) PicLutStrengthRow.Visibility = Visibility.Visible;
        if (PicLutStrengthValueText is not null) PicLutStrengthValueText.Text = $"{Math.Round(_activeLutStrength):0}%";
        _engine?.SetLut(_activeLutPath, _activeLutStrength);
        SyncLookCarryOverUi();
        ActionStatusText.Text = $"Loaded 3D LUT: {Path.GetFileName(cubePath)} ({Math.Round(_activeLutStrength):0}%)";
    }

    private void ClearCubeLut_Click(object sender, RoutedEventArgs e)
    {
        ClearActiveLutInternal();
        ActionStatusText.Text = "3D LUT cleared";
    }

    private void ClearActiveLutInternal(bool updateEngine = true)
    {
        _activeLutPath = null;
        _activeLutStrength = 100.0;
        if (WatchLutNameText is not null) WatchLutNameText.Text = "No .cube LUT loaded";
        if (WatchLutClearBtn is not null) WatchLutClearBtn.Visibility = Visibility.Collapsed;
        if (PicLutStrengthRow is not null) PicLutStrengthRow.Visibility = Visibility.Collapsed;
        if (updateEngine) _engine?.SetLut(null, 0);
        SyncLookCarryOverUi();
    }

    private DispatcherTimer? _lutApplyTimer;

    private void PicLutStrengthSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _activeLutPath is null) return;
        _activeLutStrength = Math.Clamp(e.NewValue, 0.0, 100.0);
        if (PicLutStrengthValueText is not null) PicLutStrengthValueText.Text = $"{Math.Round(_activeLutStrength):0}%";
        _lutApplyTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _lutApplyTimer.Stop();
        _lutApplyTimer.Tick -= LutApplyTimer_Tick;
        _lutApplyTimer.Tick += LutApplyTimer_Tick;
        _lutApplyTimer.Start();
    }

    private void LutApplyTimer_Tick(object? sender, EventArgs e)
    {
        _lutApplyTimer?.Stop();
        if (_activeLutPath is not null)
        {
            _engine?.SetLut(_activeLutPath, _activeLutStrength);
        }
    }

    private void WatchLiveDeinterlaceToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        bool on = WatchLiveDeinterlaceToggle?.IsChecked == true;
        _engine.LiveDeinterlace = on;
        ActionStatusText.Text = on ? "Live Deinterlace (bwdif) ON" : "Live Deinterlace OFF";
    }

    private void WatchRtxHdrToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        bool on = WatchRtxHdrToggle?.IsChecked == true;
        _engine.RtxVideoHdr = on;
        ActionStatusText.Text = on
            ? "RTX Video HDR requested (requires Windows HDR display + NVIDIA App RTX HDR enabled)"
            : "RTX Video HDR OFF";
    }

    private async void VmafShrinkRun_Click(object sender, RoutedEventArgs e)
    {
        if (_vmafShrinkCts is not null)
        {
            _vmafShrinkCts.Cancel();
            ActionStatusText.Text = "Cancelling VMAF shrink…";
            return;
        }
        if (_ownedMediaPath is not { } media || !File.Exists(media) || MediaRegistry.IsAudio(media))
        {
            ShowToast("Open a video first to shrink it with VMAF.", null);
            return;
        }
        if (!TryBeginGpuWorkflow("VMAF Video Shrink", out string? busy))
        {
            ShowToast(busy!, null);
            return;
        }

        double targetVmaf = 92.0;
        if (VmafTargetCombo?.SelectedItem is ComboBoxItem { Tag: string tag } &&
            double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
        {
            targetVmaf = parsed;
        }

        string? lookVf = (EnhIncludeLookCheck?.IsChecked == true && HasActiveLookAdjustments)
            ? ColorCastAnalyzer.BuildFfmpegFilter(CurrentLook, _activeLutPath, _activeLutStrength)
            : null;
        if (lookVf == "null") lookVf = null;

        using CancellationTokenSource cts = new();
        _vmafShrinkCts = cts;
        object? origText = VmafShrinkRunBtn?.Content;
        if (VmafShrinkRunBtn is not null) VmafShrinkRunBtn.Content = "Cancel Shrink";
        ActionStatusText.Text = $"Analyzing optimal AV1 quality for VMAF {targetVmaf:0}…";
        try
        {
            VmafShrinkResult res = await VmafShrinkService.ShrinkAsync(
                media, targetVmaf, lookVf,
                (pct, msg) => Dispatcher.BeginInvoke(() => ActionStatusText.Text = $"{Math.Round(pct):0}% · {msg}"),
                cts.Token);
            RememberCopy(res.OutputPath, $"VMAF {targetVmaf:0} AV1 Shrink");
            RefreshRecentCopies();
            if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                OfferWatchCompare(res.OutputPath, isWholeVideo: true);
            }
            ActionStatusText.Text = res.Summary;
            ShowToast(res.Summary, res.OutputPath);
        }
        catch (OperationCanceledException)
        {
            ActionStatusText.Text = "VMAF shrink cancelled.";
        }
        catch (Exception ex)
        {
            ActionStatusText.Text = $"VMAF shrink failed: {ex.Message}";
            ShowToast($"VMAF shrink failed: {ex.Message}", null);
        }
        finally
        {
            _vmafShrinkCts = null;
            if (VmafShrinkRunBtn is not null && origText is not null) VmafShrinkRunBtn.Content = origText;
            EndGpuWorkflow("VMAF Video Shrink");
        }
    }

    // =========================================================================
    // 9. Phase 4 Harmonic Audio & Subtitles Controls (Stem-Fission, alass, Dual Subs, Timing, Style, Silence)
    // =========================================================================

    private AudioStageChain BuildCurrentOfflineAudioChain()
    {
        string baseMode = _samAudioLiveActive ? "sam_audio" : (!_stemMusicOn ? "stem" : "original");
        return new AudioStageChain(
            BaseMode: baseMode,
            StemEngine: EnhanceCopyService.StemEngine,
            SamPrompt: _samAudioLiveActive ? _lastSamAudioPrompt : null,
            DeClip: _deClipEnabled,
            DeReverb: _metaDeReverbLiveActive ? "stem_fission_dereverb" : "off",
            BandwidthRescue: _liveVoiceRescueOn);
    }

    private string? GetActiveAudioPipelineHash(string mediaPath)
    {
        if (!string.Equals(_ownedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase)) return null;
        AudioStageChain chain = BuildCurrentOfflineAudioChain();
        return chain.HasOfflineStages ? AudioPipelineService.ComputePipelineHash(mediaPath, chain) : null;
    }

    private string GetActiveAudioChainSummary()
    {
        AudioStageChain chain = BuildCurrentOfflineAudioChain();
        List<string> liveParts = [];
        if (_voiceBoost) liveParts.Add("Voice Boost");
        if (WatchNightModeToggle?.IsChecked == true) liveParts.Add("Night Mode");
        if (_liveNoiseReduction) liveParts.Add("Live Hiss");
        if (_engine?.AutoLevelVolume == true) liveParts.Add("Auto-Level");

        string offline = chain.HasOfflineStages ? chain.ShortSummary() : "Original";
        return liveParts.Count > 0 ? $"{offline} + Live({string.Join(", ", liveParts)})" : offline;
    }

    private void UpdateActiveAudioChainPill()
    {
        AudioStageChain chain = BuildCurrentOfflineAudioChain();
        string text = $"Audio chain: {GetActiveAudioChainSummary()}";
        if (WatchAudioChainBadgeText is not null) WatchAudioChainBadgeText.Text = text;
        if (SoundAudioChainBadgeText is not null) SoundAudioChainBadgeText.Text = text;
        if (WatchSubsCleanedBadge is not null)
        {
            WatchSubsCleanedBadge.Visibility = chain.HasOfflineStages ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void WatchDeClipToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = sender is CheckBox cb && cb.IsChecked == true;
        _deClipEnabled = on;
        if (_engine is not null) _engine.DeClip = on;
        if (WatchDeClipToggle is not null) WatchDeClipToggle.IsChecked = on;
        if (SoundDeClipToggle is not null) SoundDeClipToggle.IsChecked = on;
        UpdateActiveAudioChainPill();
        ActionStatusText.Text = on ? "De-Clip (adeclip) active live & for audio rescue" : "De-Clip off";
    }

    private async void MetaStudioDeReverbLive_Click(object sender, RoutedEventArgs e) =>
        await RunMetaStudioDeReverbAsync(liveAttach: true);

    private async void MetaStudioDeReverbCopy_Click(object sender, RoutedEventArgs e) =>
        await RunMetaStudioDeReverbAsync(liveAttach: false);

    private async Task RunMetaStudioDeReverbAsync(bool liveAttach)
    {
        if (_metaDeReverbCts is not null)
        {
            _metaDeReverbCts.Cancel();
            ActionStatusText.Text = "Cancelling Meta Studio De-Reverb…";
            return;
        }
        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open a video or audio file first.", null);
            return;
        }
        if (!TryBeginGpuWorkflow("Meta Studio De-Reverb", out string? busy))
        {
            ShowToast(busy!, null);
            return;
        }

        using CancellationTokenSource cts = new();
        _metaDeReverbCts = cts;
        if (WatchMetaDeReverbLiveBtn is not null) WatchMetaDeReverbLiveBtn.Content = liveAttach ? "Cancel" : "Apply Live";
        if (WatchMetaDeReverbCopyBtn is not null) WatchMetaDeReverbCopyBtn.Content = !liveAttach ? "Cancel" : "Save Copy";
        if (SoundMetaDeReverbBtn is not null) SoundMetaDeReverbBtn.Content = "Cancel Meta De-Reverb";
        ActionStatusText.Text = "Running Meta Studio De-Reverb (dereverb-v1-Large, MIT)…";

        try
        {
            // Chain harmoniously onto active cleaned vocal track if Music Off / SAM-Audio is active
            string sourceInput = GetActiveCleanedAudioPathForSubtitles(media) ?? media;
            if (liveAttach)
            {
                AudioStageChain chain = BuildCurrentOfflineAudioChain() with { DeReverb = "stem_fission_dereverb" };
                string wavOut;
                if (_deClipEnabled)
                {
                    PreparedAudioResult prep = await AudioPipelineService.PrepareChainAsync(
                        sourceInput,
                        new AudioStageChain(BaseMode: "original", DeClip: true, DeReverb: "stem_fission_dereverb"),
                        (pct, msg) => Dispatcher.BeginInvoke(() => ActionStatusText.Text = $"{Math.Round(pct):0}% · {msg}"),
                        cts.Token);
                    wavOut = prep.PreparedWavPath;
                }
                else
                {
                    string hash = AudioPipelineService.ComputePipelineHash(media, chain);
                    string dir = AudioPipelineService.CacheDirectoryFor(hash);
                    Directory.CreateDirectory(dir);
                    wavOut = Path.Combine(dir, "dereverb_48k.wav");
                    if (!File.Exists(wavOut) || new FileInfo(wavOut).Length < 4096)
                    {
                        await AudioPipelineService.RunStemFissionAsync(
                            sourceInput, "dereverb-v1-Large", wavOut, null, muxVideo: false, 0, null,
                            (pct, msg) => Dispatcher.BeginInvoke(() => ActionStatusText.Text = $"{Math.Round(pct):0}% · {msg}"),
                            cts.Token);
                    }
                }
                if (_engine is not null && string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
                {
                    const string title = "Meta Studio De-Reverb";
                    _engine.AddAudioTrack(wavOut, title);
                    (IReadOnlyList<TrackInfo> tracks, _) = _engine.ReadAudioTracks();
                    TrackInfo? added = tracks.LastOrDefault(t => t.Name.Contains(title, StringComparison.Ordinal));
                    if (added is not null)
                    {
                        _engine.SetAudioTrack(added.Id);
                        _metaDeReverbLiveActive = true;
                        _metaDeReverbLiveWavPath = wavOut;
                        UpdateActiveAudioChainPill();
                        ShowToast("Meta Studio De-Reverb active live! Subtitles can now use this echo-free voice.", null);
                        if (_autoSubtitles || _subsGenerated)
                        {
                            RegenerateSubtitles("Meta De-Reverb active: refreshing subtitles from dry speech…");
                        }
                    }
                }
            }
            else
            {
                (double startSec, double durSec) = _audioEnhanceScope == EnhanceScopeMode.WholeVideo
                    ? (0.0, 0.0)
                    : ResolveScopeRange(_audioEnhanceScope);
                bool audioOnly = MediaRegistry.IsAudio(media);
                string dir = Path.GetDirectoryName(media)!;
                string stem = Path.GetFileNameWithoutExtension(media);
                string ext = audioOnly ? ".wav" : ".mp4";
                string outPath = Path.Combine(dir, $"{stem} (studio dereverb){ext}");
                for (int n = 2; File.Exists(outPath); n++) outPath = Path.Combine(dir, $"{stem} (studio dereverb {n}){ext}");

                await AudioPipelineService.RunStemFissionAsync(
                    media, "dereverb-v1-Large", outPath, null, muxVideo: !audioOnly,
                    startSec, durSec > 0 ? durSec : null,
                    (pct, msg) => Dispatcher.BeginInvoke(() => ActionStatusText.Text = $"{Math.Round(pct):0}% · {msg}"),
                    cts.Token);
                RememberCopy(outPath, "Meta Studio De-Reverb");
                RefreshRecentCopies();
                ShowToast($"Saved echo-free copy: {Path.GetFileName(outPath)}", outPath);
            }
        }
        catch (OperationCanceledException)
        {
            ActionStatusText.Text = "Meta Studio De-Reverb cancelled.";
        }
        catch (Exception ex)
        {
            ActionStatusText.Text = $"Meta Studio De-Reverb failed: {ex.Message}";
            ShowToast($"Meta Studio De-Reverb failed: {ex.Message}", null);
        }
        finally
        {
            _metaDeReverbCts = null;
            if (WatchMetaDeReverbLiveBtn is not null) WatchMetaDeReverbLiveBtn.Content = "Apply Live";
            if (WatchMetaDeReverbCopyBtn is not null) WatchMetaDeReverbCopyBtn.Content = "Save Copy";
            if (SoundMetaDeReverbBtn is not null) SoundMetaDeReverbBtn.Content = "Meta Studio De-Reverb (MIT)";
            EndGpuWorkflow("Meta Studio De-Reverb");
        }
    }

    private async void AlassAutoSyncSubs_Click(object sender, RoutedEventArgs e)
    {
        if (_alassSyncCts is not null)
        {
            _alassSyncCts.Cancel();
            ActionStatusText.Text = "Cancelling subtitle auto-sync…";
            return;
        }
        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open a video or audio file first.", null);
            return;
        }

        string? subPath = !string.IsNullOrWhiteSpace(_ownedSubtitlePath) && File.Exists(_ownedSubtitlePath)
            ? _ownedSubtitlePath
            : _transcriptDocument?.SourcePath;

        using CancellationTokenSource cts = new();
        _alassSyncCts = cts;
        if (WatchAlassAutoSyncBtn is not null) WatchAlassAutoSyncBtn.Content = "Cancel Sync";
        if (SoundAlassAutoSyncBtn is not null) SoundAlassAutoSyncBtn.Content = "Cancel Sync";
        try
        {
            string? cleanedWav = GetActiveCleanedAudioPathForSubtitles(media);
            string syncedPath = await Task.Run(() => SubtitleSyncService.AutoSyncSubtitleAsync(
                media,
                subPath,
                embeddedSubtitleStreamIndex: 0,
                preCleanedAudioWavPath: cleanedWav,
                status: s => Dispatcher.BeginInvoke(() => ActionStatusText.Text = s),
                ct: cts.Token));
            if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
            {
                _ownedSubtitlePath = syncedPath;
                _engine?.ResetDelay(audio: false);
                _engine?.ReloadSubtitle(syncedPath);
                LoadTranscriptDocument(syncedPath, media, announce: false);
                RefreshTimingReadout();
                RefreshLockedSubtitlesUi();
            }
            ActionStatusText.Text = $"Auto-synced subtitles: {Path.GetFileName(syncedPath)}";
            ShowToast($"Subtitles aligned to speech! Saved non-destructive copy: {Path.GetFileName(syncedPath)}", syncedPath);
        }
        catch (OperationCanceledException)
        {
            ActionStatusText.Text = "Subtitle auto-sync cancelled.";
        }
        catch (Exception ex)
        {
            ActionStatusText.Text = $"Auto-sync failed: {ex.Message}";
            ShowToast($"Auto-sync failed: {ex.Message}", null);
        }
        finally
        {
            _alassSyncCts = null;
            if (WatchAlassAutoSyncBtn is not null) WatchAlassAutoSyncBtn.Content = "Auto-Sync Subtitles (alass)";
            if (SoundAlassAutoSyncBtn is not null) SoundAlassAutoSyncBtn.Content = "Auto-Sync Subtitles (alass)";
        }
    }

    private void RefreshDualSubtracksCombo()
    {
        if (WatchDualSubCombo is null || _engine is null) return;
        _syncingDualSubUi = true;
        try
        {
            WatchDualSubCombo.Items.Clear();
            WatchDualSubCombo.Items.Add(new ComboBoxItem { Content = "Off (Single Subtitle)", Tag = 0, IsSelected = true });
            (IReadOnlyList<TrackInfo> tracks, _) = _engine.ReadSubtitleTracks();
            foreach (TrackInfo t in tracks.Where(t => t.Id > 0))
            {
                WatchDualSubCombo.Items.Add(new ComboBoxItem { Content = t.Name, Tag = t.Id });
            }
            WatchDualSubCombo.SelectedIndex = 0;
        }
        finally
        {
            _syncingDualSubUi = false;
        }
    }

    private void WatchDualSubCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDualSubUi || _engine is null || WatchDualSubCombo?.SelectedItem is not ComboBoxItem { Tag: int id }) return;
        _engine.SetSecondarySubtitleTrack(id > 0 ? id : null);
        ActionStatusText.Text = id > 0 ? "Dual subtitles ON (2nd track shown at top)" : "Dual subtitles OFF";
    }

    private void RefreshTimingReadout()
    {
        double subD = _engine?.GetDelaySeconds(audio: false) ?? 0.0;
        double audD = _engine?.GetDelaySeconds(audio: true) ?? 0.0;
        if (SubDelayReadoutText is not null) SubDelayReadoutText.Text = $"Subs {(subD >= 0 ? "+" : "")}{subD:0.0}s";
        if (AudioDelayReadoutText is not null) AudioDelayReadoutText.Text = $"Audio {(audD >= 0 ? "+" : "")}{audD:0.0}s";
    }

    private void ResetSubDelay_Click(object sender, RoutedEventArgs e)
    {
        _engine?.ResetDelay(audio: false);
        RefreshTimingReadout();
        ActionStatusText.Text = "Subtitles timing reset to 0.0s";
    }

    private void ResetAudioDelay_Click(object sender, RoutedEventArgs e)
    {
        _engine?.ResetDelay(audio: true);
        RefreshTimingReadout();
        ActionStatusText.Text = "Audio timing reset to 0.0s";
    }

    private void SubStyle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _engine is null) return;
        int fontSize = (int)Math.Round(SubStyleSizeSlider?.Value ?? 44);
        int posPct = (int)Math.Round(SubStylePosSlider?.Value ?? 96);
        bool darkBox = SubStyleBoxToggle?.IsChecked == true;
        _engine.SetSubtitleStyle(fontSize, posPct, darkBox);
    }

    private void SilenceThresholdSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        _silenceThresholdDb = Math.Round(SoundSilenceDbSlider?.Value ?? -35.0, 1);
        _silenceMinSec = Math.Round(SoundSilenceMinSlider?.Value ?? 0.6, 2);
        if (SoundSilenceDbValueText is not null) SoundSilenceDbValueText.Text = $"{_silenceThresholdDb:0} dB";
        if (SoundSilenceMinValueText is not null) SoundSilenceMinValueText.Text = $"{_silenceMinSec:0.0}s";
        _ = PreviewSilenceOverlaysAsync();
    }

    private async Task PreviewSilenceOverlaysAsync()
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media)) return;
        _silencePreviewCts?.Cancel();
        _silencePreviewCts?.Dispose();
        CancellationTokenSource cts = new();
        _silencePreviewCts = cts;
        try
        {
            await Task.Delay(250, cts.Token);
            FfmpegRuntimeValidation ff = await Task.Run(() => FfmpegRuntimeValidator.Validate(), cts.Token);
            if (!ff.Ready) return;
            (IReadOnlyList<SilenceSpan> spans, long durMs) = await SilenceDetectionService.DetectSilencesAsync(
                media, ff.FfmpegPath, noiseDb: _silenceThresholdDb, minDurationSec: _silenceMinSec, cancellationToken: cts.Token);
            if (cts.IsCancellationRequested || durMs <= 0) return;
            _silencesByMedia[media] = spans;
            List<(double StartFrac, double EndFrac)> fracs = spans
                .Select(s => (Math.Clamp(s.StartMs / (double)durMs, 0.0, 1.0), Math.Clamp(s.EndMs / (double)durMs, 0.0, 1.0)))
                .ToList();
            SoundWaveform.SetCutOverlays(fracs);
            ActionStatusText.Text = $"Silence preview: {spans.Count} gap(s) at {_silenceThresholdDb:0} dB / {_silenceMinSec:0.0}s";
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void SoundWaveformSelectToggle_Click(object sender, RoutedEventArgs e)
    {
        SoundWaveform.SelectRangeMode = SoundWaveformSelectToggle?.IsChecked == true;
        ActionStatusText.Text = SoundWaveform.SelectRangeMode
            ? "Waveform drag selects Marked range (Shift+drag also works anytime)"
            : "Waveform drag scrubs playhead (hold Shift+drag to select a range)";
    }

    private void SoundWaveformResetZoom_Click(object sender, RoutedEventArgs e)
    {
        SoundWaveform.ResetZoom();
        ActionStatusText.Text = "Waveform zoom reset to 1×";
    }

    // =========================================================================
    // 10. Native Chapters & TransNetV2 GPU Shot-Boundary Chapters
    // =========================================================================

    private void LoadNativeChaptersForMedia()
    {
        _videoChapters = _engine?.ReadChapters().ToList() ?? [];
        _chapterTimestampsMs = _videoChapters.Select(c => c.TimeMs).ToArray();
        DrawClipKeyframeTicks();
    }

    private async Task JumpChapterAsync(int delta)
    {
        if (_videoChapters.Count == 0)
        {
            ActionStatusText.Text = "No chapters in this video — open Scenes → Detect AI Chapters (TransNetV2).";
            return;
        }
        long nowMs = _engine?.Read()?.PositionMilliseconds ?? (long)TimelineSlider.Value;
        (string Title, long TimeMs)? target = delta > 0
            ? _videoChapters.Cast<(string Title, long TimeMs)?>().FirstOrDefault(c => c!.Value.TimeMs > nowMs + 800)
            : _videoChapters.Cast<(string Title, long TimeMs)?>().LastOrDefault(c => c!.Value.TimeMs < nowMs - 1500);
        if (target is null)
        {
            target = delta > 0 ? _videoChapters[^1] : _videoChapters[0];
        }
        await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, target.Value.TimeMs));
        ActionStatusText.Text = $"Chapter: {target.Value.Title} ({FormatTime(target.Value.TimeMs)})";
    }

    private async void ChaptersScenesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_videoChapters.Count == 0)
        {
            LoadNativeChaptersForMedia();
        }
        if (_videoChapters.Count == 0)
        {
            ShowShelfMessage("No embedded chapters yet", "Click 'AI Chapters (TransNetV2)' to detect real scene cuts on GPU.", retry: false);
            return;
        }
        // Jump menu / status summary of chapters
        ScenesStatusText.Text = $"{_videoChapters.Count} chapter(s) · Use Ctrl+PgUp / Ctrl+PgDn to jump";
        if (_ownedMediaPath is not null)
        {
            await OpenScenesAsync(forceRefresh: false);
        }
    }

    private async void RunTransNetV2Chapters_Click(object sender, RoutedEventArgs e)
    {
        if (_transNetCts is not null)
        {
            _transNetCts.Cancel();
            ActionStatusText.Text = "Cancelling AI chapter detection…";
            return;
        }
        if (_ownedMediaPath is not { } media || !File.Exists(media) || MediaRegistry.IsAudio(media))
        {
            ShowToast("Open a video first to detect AI chapters.", null);
            return;
        }
        if (!File.Exists(LowbeamPaths.VisionPython) || !File.Exists(LowbeamPaths.TransNetV2Script))
        {
            ShowToast("TransNetV2 script or vision Python runtime is missing.", null);
            return;
        }
        if (!TryBeginGpuWorkflow("TransNetV2 Chapters", out string? busy))
        {
            ShowToast(busy!, null);
            return;
        }

        using CancellationTokenSource cts = new();
        _transNetCts = cts;
        if (DetectChaptersAiBtn is not null) DetectChaptersAiBtn.Content = "Cancel AI Chapters";
        ScenesStatusText.Text = "Scanning shot boundaries with TransNetV2…";
        try
        {
            List<(string Title, long TimeMs)> detected = await GpuJobCoordinator.Shared.EnqueueAsync(
                "Detect AI Chapters (TransNetV2)",
                Path.GetFileName(media),
                async (ctx, token) =>
                {
                    FfmpegRuntimeValidation ff = FfmpegRuntimeValidator.Validate();
                    string shotsJsonPath = Path.Combine(Path.GetTempPath(), $"lowbeam_transnet_{Guid.NewGuid():N}.json");
                    ProcessStartInfo psi = new()
                    {
                        FileName = LowbeamPaths.VisionPython,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.ArgumentList.Add("-I");
                    psi.ArgumentList.Add(LowbeamPaths.TransNetV2Script);
                    psi.ArgumentList.Add("--input");
                    psi.ArgumentList.Add(media);
                    psi.ArgumentList.Add("--output");
                    psi.ArgumentList.Add(shotsJsonPath);
                    if (ff.Ready)
                    {
                        psi.ArgumentList.Add("--ffmpeg");
                        psi.ArgumentList.Add(ff.FfmpegPath);
                        psi.ArgumentList.Add("--ffprobe");
                        psi.ArgumentList.Add(ff.FfprobePath);
                    }
                    using Process p = new() { StartInfo = psi };
                    if (!p.Start()) throw new InvalidOperationException("Could not start transnetv2_shots.py");
                    ctx.TrackProcess(p);
                    using CancellationTokenRegistration reg = token.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
                    try
                    {
                        Task<string> errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
                        while (await p.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                        {
                            if (line.StartsWith("PROGRESS ", StringComparison.Ordinal))
                            {
                                string[] parts = line[9..].Split('|', 2);
                                if (double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                                {
                                    ctx.ReportProgress(pct, parts.Length > 1 ? parts[1].Trim() : "Detecting shots…");
                                }
                            }
                        }
                        await p.WaitForExitAsync(token).ConfigureAwait(false);
                        string err = (await errTask.ConfigureAwait(false)).Trim();
                        if (p.ExitCode != 0 || !File.Exists(shotsJsonPath))
                        {
                            throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "TransNetV2 did not return shot boundaries." : err);
                        }
                        string rawJson = await File.ReadAllTextAsync(shotsJsonPath, token).ConfigureAwait(false);
                        List<(string, long)> result = [];
                        using JsonDocument doc = JsonDocument.Parse(rawJson);
                        JsonElement arr = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("shots_ms", out var shotsEl)
                            ? shotsEl
                            : doc.RootElement;
                        int idx = 1;
                        foreach (JsonElement el in arr.EnumerateArray())
                        {
                            long ms = el.ValueKind == JsonValueKind.Number
                                ? el.GetInt64()
                                : (el.TryGetProperty("start_sec", out var s) ? (long)Math.Round(s.GetDouble() * 1000.0) : 0L);
                            result.Add(($"Scene {idx++}", Math.Max(0L, ms)));
                        }
                        return result;
                    }
                    finally
                    {
                        ctx.UntrackProcess(p);
                        try { if (File.Exists(shotsJsonPath)) File.Delete(shotsJsonPath); } catch { }
                    }
                },
                cts.Token);

            _videoChapters = detected;
            _chapterTimestampsMs = detected.Select(c => c.TimeMs).ToArray();
            DrawClipKeyframeTicks();
            ScenesStatusText.Text = $"Found {detected.Count} AI scenes · Jump with Ctrl+PgUp / Ctrl+PgDn";
            ActionStatusText.Text = $"Detected {detected.Count} chapters (gold ticks on timeline)";
            ShowToast($"Detected {detected.Count} scenes with TransNetV2 — jump with Ctrl+PgUp / Ctrl+PgDn.", null);
        }
        catch (OperationCanceledException)
        {
            ActionStatusText.Text = "AI chapter detection cancelled.";
        }
        catch (Exception ex)
        {
            ActionStatusText.Text = $"AI chapters failed: {ex.Message}";
            ShowToast($"AI chapters failed: {ex.Message}", null);
        }
        finally
        {
            _transNetCts = null;
            if (DetectChaptersAiBtn is not null) DetectChaptersAiBtn.Content = "AI Chapters (TransNetV2)";
            EndGpuWorkflow("TransNetV2 Chapters");
        }
    }

    // 1-click Google Drive sign-in + auto-folder creation + Colab notebook sync & URL discovery
    private async void SettingsSetupRclone_Click(object sender, RoutedEventArgs e)
    {
        string? rclone = CloudGpuService.FindRcloneExe();
        if (rclone is null)
        {
            ShowToast("rclone.exe not found yet — installing via winget or place rclone.exe in PATH.", null);
            return;
        }
        if (SettingsSetupRcloneBtn is not null) SettingsSetupRcloneBtn.IsEnabled = false;
        try
        {
            SettingsStatusText.Text = "Opened Google Drive sign-in — click Allow in Chrome; Lowbeam finishes the rest automatically.";
            if (SettingsCloudGpuStatusText is not null)
            {
                SettingsCloudGpuStatusText.Text = "Waiting for Google Drive sign-in in Chrome…";
            }

            // Detached, non-redirected console window so Google OAuth browser sign-in never hangs Lowbeam
            using Process? proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{rclone}\" config create gdrive drive scope=drive || pause\"",
                UseShellExecute = true,
                CreateNoWindow = false
            });
            if (proc is not null)
            {
                await proc.WaitForExitAsync();
            }

            CloudGpuSettings current = CloudGpuSettingsStore.Load();
            CloudGpuHealth health = await Task.Run(() => CloudGpuService.InspectAsync(current));
            if (health.Ready)
            {
                if (SettingsCloudGpuStatusText is not null)
                {
                    SettingsCloudGpuStatusText.Text = "Creating LowbeamCloud folders & syncing Colab worker notebook…";
                }
                string? discoveredUrl = await Task.Run(() => CloudGpuService.EnsureRemoteFoldersAsync(current));
                CloudGpuSettings updated = current with
                {
                    Enabled = true,
                    NotebookUrl = !string.IsNullOrWhiteSpace(discoveredUrl) ? discoveredUrl : current.NotebookUrl
                };
                CloudGpuSettingsStore.Save(updated);
                SyncCloudGpuUi();

                const string readyMsg = "Google Drive connected, Colab notebook synced & linked automatically — Cloud GPU is ready.";
                if (SettingsCloudGpuStatusText is not null) SettingsCloudGpuStatusText.Text = readyMsg;
                SettingsStatusText.Text = readyMsg;
                ShowToast("Cloud GPU linked automatically! No URL paste needed.", null);
            }
            else
            {
                if (SettingsCloudGpuStatusText is not null) SettingsCloudGpuStatusText.Text = health.Summary;
                SettingsStatusText.Text = health.Summary;
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Could not complete rclone setup: {ex.Message}", null);
        }
        finally
        {
            if (SettingsSetupRcloneBtn is not null) SettingsSetupRcloneBtn.IsEnabled = true;
        }
    }
}
