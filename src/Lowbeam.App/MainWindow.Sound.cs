using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Lowbeam.App;

public partial class MainWindow
{
    private sealed record SoundCueRow(long StartMilliseconds, long EndMilliseconds, string TimeText, string Text);

    private readonly ObservableCollection<SoundCueRow> _soundCueRows = [];
    private string? _waveformLoadedForPath;
    private string? _translatedSrtCacheText;
    private string? _translatedSrtCacheMedia;
    private bool _showingEnglishTranslation;
    private bool _soundWaveformHooked;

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
            SoundSummaryCard.Visibility = Visibility.Collapsed;
            SoundWaveform.SetPeaks([]);
            double[] peaks = await WaveformService.ExtractPeaksAsync(mediaPath, 220);
            if (string.Equals(_ownedMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase))
            {
                SoundWaveform.SetPeaks(peaks);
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

        foreach (TimedTextCue cue in doc.Cues)
        {
            _soundCueRows.Add(new SoundCueRow(cue.StartMilliseconds, cue.EndMilliseconds, FormatTime(cue.StartMilliseconds), cue.Text.Replace('\n', ' ')));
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
