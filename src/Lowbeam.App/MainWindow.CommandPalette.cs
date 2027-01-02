using System.Windows;
using System.Windows.Input;

namespace Lowbeam.App;

public partial class MainWindow
{
    private sealed record CommandPaletteItem(string Category, string Title, string Subtitle, Action Execute);

    private readonly List<CommandPaletteItem> _paletteAllItems = [];

    private void GlobalSearchPill_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();

    private void OpenCommandPalette()
    {
        BuildPaletteItems();
        CommandPaletteOverlay.Visibility = Visibility.Visible;
        UpdateVideoStageVisibility();
        CommandPaletteSearchBox.Text = string.Empty;
        FilterPaletteItems(string.Empty);
        CommandPaletteSearchBox.Focus();
    }

    private void CloseCommandPalette()
    {
        if (CommandPaletteOverlay.Visibility != Visibility.Visible)
        {
            return;
        }
        CommandPaletteOverlay.Visibility = Visibility.Collapsed;
        UpdateVideoStageVisibility();
    }

    private void CommandPaletteBackdrop_Click(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, CommandPaletteOverlay))
        {
            CloseCommandPalette();
        }
    }

    private void BuildPaletteItems()
    {
        _paletteAllItems.Clear();

        _paletteAllItems.AddRange(
        [
            new("Mode", "Watch Mode", "Video player with Look, Audio, Text, Studio, Frame", () => SwitchMode(AppMode.Watch)),
            new("Mode", "Pictures Mode", "Universal image viewer, Before/After slider, BiRefNet, LaMa, EXIF strip", () => SwitchMode(AppMode.Pictures)),
            new("Mode", "Sound Mode", "Waveform player, Voices/Music/Singing/Noise separation, AI Summary", () => SoundModeRailButton_Click(SoundModeRailButton, new RoutedEventArgs())),
            new("Tool", "Brighten Dark Scenes (DarkIR)", "Restore very dark video locally with DarkIR AI", () => PicDarkIr_Click(this, new RoutedEventArgs())),
            new("Tool", "Trim Clip", "Open the unified timeline Trim Bar (I / O)", () => ClipButton_Click(ClipButton, new RoutedEventArgs())),
            new("Tool", "Interactive Zoom Box", "Show moveable/resizable square zoom box over video", () => { SelectWatchInspectorTab(InspectorTabFrame); FrameZoomBoxToggle.IsChecked = true; FrameZoomBoxToggle_Click(FrameZoomBoxToggle, new RoutedEventArgs()); }),
            new("Tool", "Toggle Auto Subtitles", "Generate local subtitles automatically", () => AutoSubtitlesButton_Click(AutoSubtitlesButton, new RoutedEventArgs())),
            new("Tool", "Translate Subtitles to English", "Local Gemma 4 translation (0 MB idle VRAM)", () => { WatchTranslateToggle.IsChecked = !(WatchTranslateToggle.IsChecked == true); WatchTranslateToggle_Click(WatchTranslateToggle, new RoutedEventArgs()); }),
            new("Tool", "Remove Music & Singing", "Isolate spoken dialogue and room audio via Bandit+", () => _ = ToggleStemAsync(voice: false)),
            new("Tool", "Copy Text from Frame / Photo (Local OCR)", "Read visible text via RapidOCR and copy to clipboard", () => { if (_activeMode == AppMode.Pictures) PictureCopyText_Click(PictureCopyTextBtn, new RoutedEventArgs()); else FrameCopyText_Click(FrameCopyTextBtn, new RoutedEventArgs()); }),
            new("Tool", "Remove Dead Air / Silence (Export Copy)", "Trim silent pauses (>0.6s) into a new copy", () => RemoveDeadAir_Click(SoundTrimSilenceBtn, new RoutedEventArgs())),
            new("Tool", "Export / Download Full Transcript", "Save transcript as .txt, .srt, .md, or .json", () => ExportTranscript_Click(SoundExportTranscriptBtn, new RoutedEventArgs())),
            new("Tool", "Repair Corrupted Video…", "Fix broken timestamps, sped-up playback, or truncated MP4/MOV via untrunc", () => OpenVideoRepair_Click(this, new RoutedEventArgs())),
            new("Tool", "Take Screenshot (S)", "Save current video frame as PNG", () => TakeScreenshot()),
            new("View", "Up Next Queue (Ctrl+3)", "Manage queued media", () => QueueRailButton_Click(QueueRailButton, new RoutedEventArgs())),
            new("View", "View Transcript & Translation (Text Tab)", "Read Original, English, or Both side-by-side and click any line to jump", () => { if (_activeMode == AppMode.Sound) return; SelectWatchInspectorTab(InspectorTabText); }),
            new("View", "Library & Playlists (Ctrl+2)", "Browse folders and saved playlists", () => LibraryRailButton_Click(LibraryRailButton, new RoutedEventArgs())),
            new("View", "Scenes & Bookmarks (Ctrl+4)", "Jump across detected shots and bookmarks", () => ScenesRailButton_Click(ScenesRailButton, new RoutedEventArgs())),
            new("View", "Focus Mode (Tab)", "Auto-hide controls while watching", () => ToggleFocusMode()),
            new("View", "Fullscreen (F11)", "Toggle monitor fullscreen", () => SetFullscreen(!_fullscreen)),
            new("System", "Settings & Local AI Health (Ctrl+7)", "Inspect CUDA Python, whisper, llama-server, and file associations", () => SettingsRailButton_Click(SettingsRailButton, new RoutedEventArgs())),
            new("System", "Open Logs Folder", "View rotating job, FFmpeg, mpv, and crash logs in File Explorer", () => OpenLogsFolder_Click(this, new RoutedEventArgs())),
        ]);

        if (_transcriptDocument is { Cues.Count: > 0 } doc)
        {
            foreach (TimedTextCue cue in doc.Cues.Take(400))
            {
                long targetMs = cue.StartMilliseconds;
                _paletteAllItems.Add(new("Word", cue.Text.Replace('\n', ' '), FormatTime(targetMs), async () =>
                {
                    await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, targetMs));
                }));
            }
        }

        foreach (StudioBookmark bm in _bookmarks.Where(b => _ownedMediaPath is null || b.MediaPath.Equals(_ownedMediaPath, StringComparison.OrdinalIgnoreCase)).Take(100))
        {
            long targetMs = bm.PositionMilliseconds;
            _paletteAllItems.Add(new("Bookmark", string.IsNullOrWhiteSpace(bm.Label) ? "Saved moment" : bm.Label, FormatTime(targetMs), async () =>
            {
                await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, targetMs));
            }));
        }
    }

    private void FilterPaletteItems(string query)
    {
        string q = query.Trim();
        IEnumerable<CommandPaletteItem> matches = string.IsNullOrEmpty(q)
            ? _paletteAllItems.Where(i => i.Category != "Word").Take(25)
            : _paletteAllItems.Where(i =>
                i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
              .Take(35);

        List<CommandPaletteItem> results = matches.ToList();
        if (q.Length >= 2 && _ownedMediaPath is { } media && MediaRegistry.IsVideo(media))
        {
            results.Insert(0, new CommandPaletteItem(
                "Visual AI",
                $"Search video visually for \"{q}\" (SigLIP 2)",
                "Local AI scans frames on GPU & jumps to matching moments",
                () => _ = RunVisualSceneSearchFromPaletteAsync(media, q)));
        }

        CommandPaletteResultsList.ItemsSource = results;
        if (CommandPaletteResultsList.Items.Count > 0)
        {
            CommandPaletteResultsList.SelectedIndex = 0;
        }
    }

    private CancellationTokenSource? _visualSearchCts;

    private async Task RunVisualSceneSearchFromPaletteAsync(string mediaPath, string query)
    {
        if (!TryBeginGpuWorkflow("Visual scene search", out string? busy))
        {
            ShowToast(busy ?? "Another GPU job is already running.", null);
            return;
        }
        _visualSearchCts?.Cancel();
        _visualSearchCts?.Dispose();
        _visualSearchCts = new CancellationTokenSource();
        CancellationToken ct = _visualSearchCts.Token;
        try
        {
            ActionStatusText.Text = $"Searching scenes for \"{query}\"…";
            IReadOnlyList<VisualSceneHit> hits = await VisualSceneSearchService.SearchAsync(mediaPath, query, cancellationToken: ct);
            if (hits.Count == 0)
            {
                ShowToast($"No visual matches found for \"{query}\".", null);
                return;
            }

            List<CommandPaletteItem> hitItems = hits.Select(h => new CommandPaletteItem(
                "Visual Match",
                $"{FormatTime(h.TimeMilliseconds)}  ·  {query}",
                $"Confidence score {h.Score:0.000} — press Enter to jump here",
                async () => await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, h.TimeMilliseconds)))).ToList();

            CommandPaletteOverlay.Visibility = Visibility.Visible;
            UpdateVideoStageVisibility();
            CommandPaletteResultsList.ItemsSource = hitItems;
            CommandPaletteResultsList.SelectedIndex = 0;
            CommandPaletteResultsList.Focus();
            ActionStatusText.Text = $"Found {hits.Count} matching scenes";
        }
        catch (OperationCanceledException)
        {
            ActionStatusText.Text = "Visual search cancelled";
        }
        catch (Exception ex)
        {
            ShowToast($"Visual search failed: {ex.Message}", null);
        }
        finally
        {
            EndGpuWorkflow("Visual scene search");
        }
    }

    private void CommandPaletteSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        FilterPaletteItems(CommandPaletteSearchBox.Text);

    private void CommandPaletteSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseCommandPalette();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && CommandPaletteResultsList.Items.Count > 0)
        {
            CommandPaletteResultsList.SelectedIndex = Math.Min(CommandPaletteResultsList.Items.Count - 1, Math.Max(0, CommandPaletteResultsList.SelectedIndex + 1));
            e.Handled = true;
        }
        else if (e.Key == Key.Up && CommandPaletteResultsList.Items.Count > 0)
        {
            CommandPaletteResultsList.SelectedIndex = Math.Max(0, CommandPaletteResultsList.SelectedIndex - 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            ExecuteSelectedPaletteItem();
            e.Handled = true;
        }
    }

    private void CommandPaletteResultsList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ExecuteSelectedPaletteItem();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseCommandPalette();
            e.Handled = true;
        }
    }

    private void CommandPaletteResultsList_DoubleClick(object sender, MouseButtonEventArgs e) =>
        ExecuteSelectedPaletteItem();

    private void ExecuteSelectedPaletteItem()
    {
        if (CommandPaletteResultsList.SelectedItem is CommandPaletteItem item)
        {
            CloseCommandPalette();
            item.Execute();
        }
    }
}
