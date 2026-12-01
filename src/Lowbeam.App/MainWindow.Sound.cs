using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Lowbeam.App;

public partial class MainWindow
{
    private sealed record SoundCueRow(long StartMilliseconds, long EndMilliseconds, string TimeText, string SpeakerBadge, string Text);

    private readonly ObservableCollection<SoundCueRow> _soundCueRows = [];
    private readonly Dictionary<string, IReadOnlyList<SpeakerSegment>> _speakerSegmentsByMedia = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<SilenceSpan>> _silencesByMedia = new(StringComparer.OrdinalIgnoreCase);
    private string? _waveformLoadedForPath;
    private string? _translatedSrtCacheText;
    private string? _translatedSrtCacheMedia;
    private bool _showingEnglishTranslation;
    private bool _soundWaveformHooked;
    private bool _speakerLabelsEnabled;
    private bool _skipSilenceEnabled;
    private DateTime _lastSilenceSkipUtc = DateTime.MinValue;

    private async Task LoadSoundStageForMediaAsync(string mediaPath)
    {
        if (!File.Exists(mediaPath))
        {
            return;
        }

        if (!_soundWaveformHooked)
        {
            _soundWaveformHooked = true;
            SoundWaveform.SeekRequested += async frac =>
            {
                long max = (long)Math.Max(0, TimelineSlider.Maximum);
                if (max > 0)
                {
                    await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, (long)Math.Round(frac * max)));
                }
            };
        }

        SoundHeaderTitleText.Text = Path.GetFileName(mediaPath);
        UpdateSoundLangBadge();
        RefreshSoundModeButtons();
        RefreshSoundTranscriptList();

        if (!string.Equals(_waveformLoadedForPath, mediaPath, StringComparison.OrdinalIgnoreCase))
        {
            _waveformLoadedForPath = mediaPath;
            _translatedSrtCacheText = null;
            _translatedSrtCacheMedia = null;
            _showingEnglishTranslation = false;
            _speakerLabelsEnabled = _speakerSegmentsByMedia.ContainsKey(mediaPath);
            SoundSpeakerLabelsToggle.IsChecked = _speakerLabelsEnabled;
            SoundSummaryCard.Visibility = Visibility.Collapsed;
            SoundWaveform.SetPeaks([]);
            double[] peaks = await WaveformService.ExtractPeaksAsync(mediaPath, 220);
            if (string.Equals(_ownedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase))
            {
                SoundWaveform.SetPeaks(peaks);
            }
            if (_skipSilenceEnabled && !_silencesByMedia.ContainsKey(mediaPath))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        FfmpegRuntimeValidation ffmpeg = FfmpegRuntimeValidator.Validate();
                        if (ffmpeg.Ready)
                        {
                            (IReadOnlyList<SilenceSpan> spans, _) = await SilenceDetectionService.DetectSilencesAsync(mediaPath, ffmpeg.FfmpegPath);
                            await Dispatcher.InvokeAsync(() =>
                            {
                                _silencesByMedia[mediaPath] = spans;
                            });
                        }
                    }
                    catch
                    {
                    }
                });
            }
        }
    }

    private void UpdateSoundLangBadge()
    {
        string baseLang = new LocalTranscriptionOptions(_transcriptionLanguage).LanguageLabel;
        SoundLangBadgeText.Text = _showingEnglishTranslation || _translateToEnglish
            ? $"{baseLang} → English"
            : baseLang;
    }

    private void RefreshSoundModeButtons()
    {
        SoundModeVoicesBtn.Content = _stemVoiceOn ? "Voices: ON" : "Voices: OFF";
        SoundModeMusicBtn.Content = _stemMusicOn ? "Music: ON" : "Music: OFF";
        SoundModeSingingBtn.Content = _stemMusicOn ? "Singing: ON" : "Singing: OFF";
        SoundAutoLevelToggle.IsChecked = _engine?.AutoLevelVolume == true;
    }

    private void UpdateSoundWaveformProgress(long posMs, long lenMs)
    {
        if (_activeMode != AppMode.Sound || lenMs <= 0)
        {
            return;
        }
        SoundWaveform.SetProgress(Math.Clamp(posMs / (double)lenMs, 0.0, 1.0));
        if (_clipIn is not null || _clipOut is not null)
        {
            double s = (_clipIn ?? 0L) / (double)lenMs;
            double e = (_clipOut ?? lenMs) / (double)lenMs;
            SoundWaveform.SetSelectionRange(s, e);
        }
        else
        {
            SoundWaveform.SetSelectionRange(null, null);
        }

        if (_skipSilenceEnabled &&
            _ownedMediaPath is { } media &&
            _engine?.Read()?.IsPlaying == true &&
            _silencesByMedia.TryGetValue(media, out IReadOnlyList<SilenceSpan>? spans) &&
            (DateTime.UtcNow - _lastSilenceSkipUtc).TotalMilliseconds >= 400)
        {
            foreach (SilenceSpan sp in spans)
            {
                if (posMs >= sp.StartMs + 80 && posMs < sp.EndMs - 140 && sp.EndMs - sp.StartMs >= 600)
                {
                    _lastSilenceSkipUtc = DateTime.UtcNow;
                    _ = ExecuteControlAsync(new ControlRequest(ControlKind.Seek, Math.Max(0, sp.EndMs - 100)));
                    break;
                }
            }
        }
    }

    private void RefreshSoundTranscriptList()
    {
        _soundCueRows.Clear();
        SoundTranscriptList.ItemsSource = _soundCueRows;

        TimedTextDocument? doc = _showingEnglishTranslation && _translatedSrtCacheText is not null
            ? TimedTextService.ParseSubRipText(_translatedSrtCacheText)
            : _transcriptDocument;

        if (doc is null || doc.Cues.Count == 0)
        {
            return;
        }

        IReadOnlyList<SpeakerSegment>? speakers = null;
        if (_speakerLabelsEnabled && _ownedMediaPath is { } media)
        {
            _speakerSegmentsByMedia.TryGetValue(media, out speakers);
        }

        foreach (TimedTextCue cue in doc.Cues)
        {
            string? spk = _speakerLabelsEnabled
                ? SpeakerDiarizationService.ResolveSpeakerForCue(speakers, cue.StartMilliseconds, cue.EndMilliseconds)
                : null;
            string badge = string.IsNullOrWhiteSpace(spk) ? string.Empty : $"[{spk}] ";
            _soundCueRows.Add(new SoundCueRow(cue.StartMilliseconds, cue.EndMilliseconds, FormatTime(cue.StartMilliseconds), badge, cue.Text.Replace('\n', ' ')));
        }
    }

    private async void SoundModeSinging_Click(object sender, RoutedEventArgs e)
    {
        await ToggleStemAsync(voice: false);
        RefreshSoundModeButtons();
    }

    private void SoundModeNoise_Click(object sender, RoutedEventArgs e)
    {
        Enh_Click(EnhVoicesButton, new RoutedEventArgs());
    }

    private void SoundResemble_Click(object sender, RoutedEventArgs e)
    {
        Enh_Click(EnhResembleButton, new RoutedEventArgs());
    }

    private async void SoundMossFormer_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open an audio or video file first.", null);
            return;
        }
        EnhanceTool? tool = EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == "mossformer");
        if (tool is null)
        {
            return;
        }
        if (EnhanceCopyService.WhyNot(tool) is { } reason)
        {
            ShowToast(reason, null);
            return;
        }

        SoundMossFormerBtn.IsEnabled = false;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
            if (!ffmpeg.Ready)
            {
                ShowToast("FFmpeg is not ready on this PC.", null);
                return;
            }
            string outPath = await EnhanceCopyService.CreateAsync(
                tool, media, 0, 0, ffmpeg,
                msg => Dispatcher.BeginInvoke(() => ActionStatusText.Text = msg),
                CancellationToken.None);
            RememberCopy(outPath, tool.Label);
            ShowToast($"Saved archival clean copy: {Path.GetFileName(outPath)}", outPath);
        }
        catch (Exception ex)
        {
            ShowToast($"MossFormer2 rescue failed: {ex.Message}", null);
        }
        finally
        {
            SoundMossFormerBtn.IsEnabled = true;
        }
    }

    private async void SoundSpeakerLabelsToggle_Click(object sender, RoutedEventArgs e)
    {
        _speakerLabelsEnabled = SoundSpeakerLabelsToggle.IsChecked == true;
        if (!_speakerLabelsEnabled)
        {
            RefreshSoundTranscriptList();
            return;
        }

        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open an audio file first.", null);
            SoundSpeakerLabelsToggle.IsChecked = false;
            _speakerLabelsEnabled = false;
            return;
        }

        if (!_speakerSegmentsByMedia.ContainsKey(media))
        {
            try
            {
                ActionStatusText.Text = "Detecting speakers locally…";
                IReadOnlyList<SpeakerSegment> segs = await SpeakerDiarizationService.DiarizeAsync(media);
                _speakerSegmentsByMedia[media] = segs;
                int uniqueSpeakers = segs.Select(s => s.Speaker).Distinct(StringComparer.Ordinal).Count();
                ActionStatusText.Text = uniqueSpeakers > 0
                    ? $"Detected {uniqueSpeakers} speaker(s)"
                    : "No distinct speech segments found";
            }
            catch (Exception ex)
            {
                SoundSpeakerLabelsToggle.IsChecked = false;
                _speakerLabelsEnabled = false;
                ShowToast($"Speaker labels failed: {ex.Message}", null);
                return;
            }
        }
        RefreshSoundTranscriptList();
    }

    private async void SoundSkipSilenceToggle_Click(object sender, RoutedEventArgs e)
    {
        _skipSilenceEnabled = SoundSkipSilenceToggle.IsChecked == true;
        if (!_skipSilenceEnabled)
        {
            ActionStatusText.Text = "Skip Silence off";
            return;
        }

        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            SoundSkipSilenceToggle.IsChecked = false;
            _skipSilenceEnabled = false;
            return;
        }

        if (!_silencesByMedia.ContainsKey(media))
        {
            try
            {
                FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
                if (!ffmpeg.Ready)
                {
                    return;
                }
                ActionStatusText.Text = "Scanning silent gaps…";
                (IReadOnlyList<SilenceSpan> spans, _) = await SilenceDetectionService.DetectSilencesAsync(media, ffmpeg.FfmpegPath);
                _silencesByMedia[media] = spans;
                ActionStatusText.Text = spans.Count > 0
                    ? $"Skip Silence on ({spans.Count} gaps found)"
                    : "Skip Silence on (no long gaps)";
            }
            catch
            {
                ActionStatusText.Text = "Skip Silence scan failed";
            }
        }
    }

    private async void RemoveDeadAir_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open an audio or video file first.", null);
            return;
        }
        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            ShowToast("FFmpeg is not ready on this PC.", null);
            return;
        }

        string dir = Path.GetDirectoryName(media) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(media);
        string ext = MediaRegistry.IsVideo(media) ? ".mp4" : ".m4a";
        string output = Path.Combine(dir, $"{stem} (no dead air){ext}");
        for (int n = 2; File.Exists(output); n++)
        {
            output = Path.Combine(dir, $"{stem} (no dead air {n}){ext}");
        }

        try
        {
            await GpuJobCoordinator.Shared.EnqueueAsync(
                "Remove Dead Air",
                Path.GetFileName(media),
                async (ctx, ct) =>
                {
                    ctx.ReportProgress(25, "Trimming silent pauses…");
                    string saved = await SilenceDetectionService.ExportWithoutSilenceAsync(media, output, ffmpeg.FfmpegPath, ct);
                    ctx.ReportProgress(100, "Done");
                    return saved;
                });
            RememberCopy(output, "Remove Dead Air");
            ShowToast($"Saved tighter copy: {Path.GetFileName(output)}", output);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, null);
        }
    }

    private void ExportTranscript_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media)
        {
            ShowToast("Open a video or audio file first.", null);
            return;
        }

        TimedTextDocument? doc = _showingEnglishTranslation && _translatedSrtCacheText is not null
            ? TimedTextService.ParseSubRipText(_translatedSrtCacheText)
            : _transcriptDocument;

        if (doc is not { Cues.Count: > 0 })
        {
            ShowToast("Generate subtitles or transcribe the audio first.", null);
            return;
        }

        string dir = Path.GetDirectoryName(media) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string stem = Path.GetFileNameWithoutExtension(media);
        Microsoft.Win32.SaveFileDialog dlg = new()
        {
            InitialDirectory = Directory.Exists(dir) ? dir : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            FileName = $"{stem} transcript",
            Filter = "Plain Text (*.txt)|*.txt|SubRip Subtitles (*.srt)|*.srt|Markdown Summary + Transcript (*.md)|*.md|JSON (*.json)|*.json",
            DefaultExt = ".txt"
        };
        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        IReadOnlyList<SpeakerSegment>? speakers = null;
        if (_speakerLabelsEnabled)
        {
            _speakerSegmentsByMedia.TryGetValue(media, out speakers);
        }
        string? summary = SoundSummaryCard.Visibility == Visibility.Visible ? SoundSummaryText.Text : null;

        try
        {
            TranscriptExportService.ExportToFile(dlg.FileName, doc, Path.GetFileName(media), speakers, summary);
            ShowToast($"Transcript saved: {Path.GetFileName(dlg.FileName)}", dlg.FileName);
        }
        catch (Exception ex)
        {
            ShowToast($"Could not save transcript: {ex.Message}", null);
        }
    }

    private void SoundInspectorVoicesSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _picLoading)
        {
            return;
        }
        PicVoices.Value = SoundInspectorVoicesSlider.Value;
    }

    private void SoundAutoLevelToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null)
        {
            return;
        }
        _engine.AutoLevelVolume = SoundAutoLevelToggle.IsChecked == true;
        ActionStatusText.Text = _engine.AutoLevelVolume ? "Auto-Level Volume on" : "Auto-Level Volume off";
    }

    private void SoundTranscriptOriginal_Click(object sender, RoutedEventArgs e)
    {
        _showingEnglishTranslation = false;
        UpdateSoundLangBadge();
        RefreshSoundTranscriptList();
    }

    private async void SoundTranscriptTranslate_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media)
        {
            ShowToast("Open an audio file first.", null);
            return;
        }

        if (_transcriptDocument is not { Cues.Count: > 0 } doc)
        {
            ShowToast("Click Transcribe Audio first so there is text to translate.", null);
            return;
        }

        if (_translatedSrtCacheText is null || !string.Equals(_translatedSrtCacheMedia, media, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string rawSrt = string.Join("\n\n", doc.Cues.Select((c, idx) =>
                    $"{idx + 1}\n{TimeSpan.FromMilliseconds(c.StartMilliseconds):hh\\:mm\\:ss\\,fff} --> {TimeSpan.FromMilliseconds(c.EndMilliseconds):hh\\:mm\\:ss\\,fff}\n{c.Text}"));
                _translatedSrtCacheText = await LocalLlmTranslationService.TranslateSrtAsync(
                    rawSrt,
                    Path.GetFileName(media),
                    (_, msg) => Dispatcher.BeginInvoke(() => ActionStatusText.Text = msg),
                    CancellationToken.None);
                _translatedSrtCacheMedia = media;
            }
            catch (Exception ex)
            {
                ShowToast($"Translation failed: {ex.Message}", null);
                return;
            }
        }

        _showingEnglishTranslation = true;
        UpdateSoundLangBadge();
        RefreshSoundTranscriptList();
    }

    private void SoundTranscribeNow_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media)
        {
            ShowToast("Open an audio file first.", null);
            return;
        }
        _ = StartAutoTranscriptAsync(media, null, force: true, refresh: true);
    }

    private void SoundTranscriptList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SoundCutHighlightedBtn.IsEnabled = SoundTranscriptList.SelectedItems.Count > 0;
    }

    private async void SoundTranscriptList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SoundTranscriptList.SelectedItem is SoundCueRow row)
        {
            await ExecuteControlAsync(new ControlRequest(ControlKind.Seek, row.StartMilliseconds));
        }
    }

    private async void SoundCutHighlighted_Click(object sender, RoutedEventArgs e)
    {
        List<SoundCueRow> selected = SoundTranscriptList.SelectedItems.OfType<SoundCueRow>().ToList();
        if (selected.Count == 0)
        {
            return;
        }
        long startMs = Math.Max(0, selected.Min(c => c.StartMilliseconds) - 150);
        long endMs = selected.Max(c => c.EndMilliseconds) + 150;
        await CutRangeDirectAsync(startMs, endMs, "Highlighted audio clip");
    }

    private async void TranscriptCutHighlighted_Click(object sender, RoutedEventArgs e)
    {
        List<TimedTextSearchHit> selected = TranscriptResultsList.SelectedItems.OfType<TimedTextSearchHit>().ToList();
        if (selected.Count == 0)
        {
            return;
        }
        long startMs = Math.Max(0, selected.Min(c => c.Cue.StartMilliseconds) - 150);
        long endMs = selected.Max(c => c.Cue.EndMilliseconds) + 150;
        await CutRangeDirectAsync(startMs, endMs, "Highlighted transcript clip");
    }

    private async Task CutRangeDirectAsync(long startMs, long endMs, string jobLabel)
    {
        if (_ownedMediaPath is not { } media || !File.Exists(media) || endMs <= startMs)
        {
            return;
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            ShowToast("FFmpeg is not ready on this PC.", null);
            return;
        }

        bool audioOnly = MediaRegistry.IsAudio(media);
        string dir = Path.GetDirectoryName(media) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(media);
        string ext = audioOnly ? ".m4a" : ".mp4";
        string label = $"{ClipTime(startMs)}-{ClipTime(endMs)}".Replace(':', '.');
        string output = Path.Combine(dir, $"{stem} clip {label}{ext}");
        for (int copy = 2; File.Exists(output); copy++)
        {
            output = Path.Combine(dir, $"{stem} clip {label} ({copy}){ext}");
        }

        try
        {
            double clipSeconds = (endMs - startMs) / 1000d;
            int exitCode = await GpuJobCoordinator.Shared.EnqueueAsync(
                jobLabel,
                Path.GetFileName(media),
                async (ctx, ct) =>
                {
                    string[] args = audioOnly
                        ? [
                            "-hide_banner", "-loglevel", "error", "-stats", "-n",
                            "-ss", (startMs / 1000d).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "-i", media,
                            "-t", clipSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "-vn", "-c:a", "aac", "-b:a", "192k",
                            output
                        ]
                        : [
                            "-hide_banner", "-loglevel", "error", "-stats", "-n",
                            "-ss", (startMs / 1000d).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "-i", media,
                            "-t", clipSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18",
                            "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart",
                            output
                        ];
                    return await GpuJobCoordinator.Shared.RunFfmpegWithProgressAsync(
                        ctx, ffmpeg.FfmpegPath, args, clipSeconds, "Cutting clip…", ct);
                });

            if (exitCode == 0 && File.Exists(output))
            {
                RememberCopy(output, jobLabel);
                ShowToast($"Saved clip: {Path.GetFileName(output)}", output);
            }
            else
            {
                if (File.Exists(output)) { File.Delete(output); }
                ShowToast("Could not cut that clip.", null);
            }
        }
        catch (OperationCanceledException)
        {
            if (File.Exists(output)) { File.Delete(output); }
            ShowToast("Clip cut cancelled.", null);
        }
    }

    private async void SoundSummarize_Click(object sender, RoutedEventArgs e)
    {
        if (_ownedMediaPath is not { } media)
        {
            ShowToast("Open an audio file first.", null);
            return;
        }
        if (_transcriptDocument is not { Cues.Count: > 0 } doc)
        {
            ShowToast("Transcribe the recording first so local AI can summarize it.", null);
            return;
        }

        SoundSummarizeBtn.IsEnabled = false;
        try
        {
            string fullText = string.Join("\n", doc.Cues.Select(c => $"[{FormatTime(c.StartMilliseconds)}] {c.Text.Replace('\n', ' ')}"));
            string summary = await LocalLlmTranslationService.SummarizeTranscriptAsync(
                fullText,
                Path.GetFileName(media),
                CancellationToken.None);
            SoundSummaryText.Text = summary;
            SoundSummaryCard.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ShowToast($"Summary failed: {ex.Message}", null);
        }
        finally
        {
            SoundSummarizeBtn.IsEnabled = true;
        }
    }
}
