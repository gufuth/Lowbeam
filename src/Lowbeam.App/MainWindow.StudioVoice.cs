using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;

namespace Lowbeam.App;

public partial class MainWindow
{
    private string? _activeGpuWorkflow;

    /// <summary>
    /// Unified single-GPU workflow gate spanning multi-step pipelines (such as Auto-Dub: Transcribe -> Translate -> Bandit v2 -> Qwen3-TTS)
    /// so no Watch, Sound, or Pictures GPU action can interleave between sub-steps.
    /// </summary>
    private bool TryBeginGpuWorkflow(string workflowName, out string? busyReason)
    {
        if (GpuJobCoordinator.Shared.IsBusy)
        {
            busyReason = "Another GPU job is already running. One graphics-card job at a time.";
            return false;
        }
        string? existing = Interlocked.CompareExchange(ref _activeGpuWorkflow, workflowName, null);
        if (existing is not null)
        {
            busyReason = $"{existing} is already running. Wait for it or cancel it first.";
            return false;
        }
        busyReason = null;
        return true;
    }

    private void EndGpuWorkflow(string workflowName)
    {
        Interlocked.CompareExchange(ref _activeGpuWorkflow, null, workflowName);
    }

    private bool _voiceDubKeepBg = true;
    private bool _voiceSwapTranslate;
    private string? _uploadedVoiceRefPath;
    private CancellationTokenSource? _voiceDubCts;

    private void AudioSubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (AudioLivePanel is null || AudioDubPanel is null)
        {
            return;
        }
        bool live = AudioSubTabLive?.IsChecked == true;
        AudioLivePanel.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        AudioDubPanel.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        if (AudioRangeBar is not null)
        {
            AudioRangeBar.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void DubKeepBgToggle_Click(object sender, RoutedEventArgs e)
    {
        bool val = (sender as System.Windows.Controls.CheckBox)?.IsChecked == true;
        _voiceDubKeepBg = val;
        if (WatchDubKeepBgToggle is not null) WatchDubKeepBgToggle.IsChecked = val;
        if (SoundDubKeepBgToggle is not null) SoundDubKeepBgToggle.IsChecked = val;
    }

    private void VoiceSwapTranslateToggle_Click(object sender, RoutedEventArgs e)
    {
        bool val = (sender as System.Windows.Controls.CheckBox)?.IsChecked == true;
        _voiceSwapTranslate = val;
        if (WatchVoiceSwapTranslateToggle is not null) WatchVoiceSwapTranslateToggle.IsChecked = val;
        if (SoundVoiceSwapTranslateToggle is not null) SoundVoiceSwapTranslateToggle.IsChecked = val;
    }

    private void VoiceRefPick_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new()
        {
            Title = "Choose Voice Sample (5–30s clear speech)",
            Filter = "Audio & Video Files|*.wav;*.mp3;*.m4a;*.flac;*.ogg;*.aac;*.mp4;*.mkv;*.mov|All Files|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true || !File.Exists(dlg.FileName))
        {
            return;
        }
        _uploadedVoiceRefPath = dlg.FileName;
        string name = Path.GetFileName(dlg.FileName);
        if (WatchVoiceRefNameText is not null)
        {
            WatchVoiceRefNameText.Text = name;
            WatchVoiceRefNameText.Foreground = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        }
        if (SoundVoiceRefNameText is not null)
        {
            SoundVoiceRefNameText.Text = name;
            SoundVoiceRefNameText.Foreground = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        }
    }

    private void SetVoiceDubStatus(string? text, double? progressPct = null)
    {
        bool show = !string.IsNullOrWhiteSpace(text);
        if (WatchVoiceDubStatusText is not null)
        {
            WatchVoiceDubStatusText.Text = text ?? string.Empty;
            WatchVoiceDubStatusText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        if (SoundVoiceDubStatusText is not null)
        {
            SoundVoiceDubStatusText.Text = text ?? string.Empty;
            SoundVoiceDubStatusText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        if (AudioEnhProgress is not null)
        {
            if (progressPct is { } pct)
            {
                AudioEnhProgress.Visibility = Visibility.Visible;
                AudioEnhProgress.IsIndeterminate = pct < 0;
                if (pct >= 0) AudioEnhProgress.Value = Math.Clamp(pct, 0, 100);
            }
            else if (!show)
            {
                AudioEnhProgress.Visibility = Visibility.Collapsed;
            }
        }
        if (SoundEnhanceProgressPanel is not null && SoundEnhanceProgressBar is not null && SoundEnhanceProgressText is not null)
        {
            if (progressPct is { } pct)
            {
                SoundEnhanceProgressPanel.Visibility = Visibility.Visible;
                SoundEnhanceProgressBar.IsIndeterminate = pct < 0;
                if (pct >= 0) SoundEnhanceProgressBar.Value = Math.Clamp(pct, 0, 100);
                if (show) SoundEnhanceProgressText.Text = text!;
            }
            else if (!show)
            {
                SoundEnhanceProgressPanel.Visibility = Visibility.Collapsed;
            }
        }
        if (show)
        {
            ActionStatusText.Text = text!;
        }
    }

    private void SetVoiceDubButtonsState(bool running, bool customSwap)
    {
        if (WatchAutoDubBtn is not null)
        {
            WatchAutoDubBtn.Content = running && !customSwap ? "Cancel Auto-Dub" : "Auto-Dub to English (Original Voice)";
            WatchAutoDubBtn.IsEnabled = !running || !customSwap;
        }
        if (SoundAutoDubBtn is not null)
        {
            SoundAutoDubBtn.Content = running && !customSwap ? "Cancel Auto-Dub" : "Auto-Dub to English (Original Voice)";
            SoundAutoDubBtn.IsEnabled = !running || !customSwap;
        }
        if (WatchVoiceSwapBtn is not null)
        {
            WatchVoiceSwapBtn.Content = running && customSwap ? "Cancel Voice Swap" : "Swap Voice to Chosen File";
            WatchVoiceSwapBtn.IsEnabled = !running || customSwap;
        }
        if (SoundVoiceSwapBtn is not null)
        {
            SoundVoiceSwapBtn.Content = running && customSwap ? "Cancel Voice Swap" : "Swap Voice to Chosen File";
            SoundVoiceSwapBtn.IsEnabled = !running || customSwap;
        }
    }

    private async void VoiceAutoDub_Click(object sender, RoutedEventArgs e)
    {
        await RunVoiceDubOrSwapFromUiAsync(customSwap: false);
    }

    private async void VoiceSwap_Click(object sender, RoutedEventArgs e)
    {
        await RunVoiceDubOrSwapFromUiAsync(customSwap: true);
    }

    private async Task RunVoiceDubOrSwapFromUiAsync(bool customSwap)
    {
        if (_voiceDubCts is not null)
        {
            _voiceDubCts.Cancel();
            SetVoiceDubStatus("Cancelling voice job…");
            return;
        }
        if (_ownedMediaPath is not { } media || !File.Exists(media))
        {
            ShowToast("Open a video or audio file first.", null);
            return;
        }
        if (customSwap && (string.IsNullOrWhiteSpace(_uploadedVoiceRefPath) || !File.Exists(_uploadedVoiceRefPath)))
        {
            ShowToast("Click 'Choose Voice File…' first to pick a short voice recording.", null);
            return;
        }
        string workflowLabel = customSwap ? "Voice Swap (Qwen3-TTS)" : "Auto-Dub (Qwen3-TTS)";
        if (!TryBeginGpuWorkflow(workflowLabel, out string? busyReason))
        {
            ShowToast(busyReason!, null);
            return;
        }

        // Capture range & duration BEFORE any async awaits so a media switch can never mix Video B's duration onto Video A.
        (double startSec, double durSec) = ResolveScopeRange(_audioEnhanceScope);
        bool isWhole = _audioEnhanceScope == EnhanceScopeMode.WholeVideo;
        long rawDurMs = _engine?.Read()?.LengthMilliseconds ?? 0;
        long durMs = rawDurMs > 0 ? rawDurMs : (long)Math.Max(0, TimelineSlider.Maximum);
        double fullSec = Math.Max(1.0, durMs / 1000.0);

        using CancellationTokenSource cts = new();
        _voiceDubCts = cts;
        SetVoiceDubButtonsState(running: true, customSwap: customSwap);
        string? tempSrt = null;
        try
        {
            // Step 1: Reuse locked subtitles if enabled; otherwise auto-transcribe (with mandatory Gemini cost guard!)
            TimedTextDocument? sourceDoc = _nativeTranscriptDoc ?? _transcriptDocument;
            if (sourceDoc is not { Cues.Count: > 0 } &&
                LockedTranscriptStore.TryGetState(media) is { Exists: true, UseLocked: true } locked &&
                !string.IsNullOrWhiteSpace(locked.SrtPath) &&
                File.Exists(locked.SrtPath))
            {
                sourceDoc = TimedTextService.Load(locked.SrtPath);
            }

            if (sourceDoc is not { Cues.Count: > 0 })
            {
                if (_subEngine == LocalTranscriptionEngine.GeminiTranscribe1)
                {
                    if (!GeminiApiKeyStore.HasKey())
                    {
                        throw new InvalidOperationException("Gemini Transcribe 1 is selected, but no Gemini API key is saved in Settings. Switch to a local engine (Whisper Large-v3 or Qwen3-ASR) or add a key.");
                    }
                    if (!ConfirmGeminiCloudCallIfNeeded(media))
                    {
                        SetVoiceDubStatus("Cancelled before sending audio to Gemini Cloud.");
                        return;
                    }
                }

                SetVoiceDubStatus("Step 1/3: Transcribing speech so timings match the speaker…", -1);
                FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate(), cts.Token);
                if (!ffmpeg.Ready)
                {
                    throw new InvalidOperationException("FFmpeg is not ready on this PC.");
                }
                LocalTranscriptionAdmission? admission = await Task.Run(GetTranscriptionAdmission, cts.Token);
                string fallbackEngineId = _subEngine switch
                {
                    LocalTranscriptionEngine.GeminiTranscribe1 => "gemini-transcribe-1",
                    LocalTranscriptionEngine.Qwen3Asr => "qwen3-asr-1.7b",
                    LocalTranscriptionEngine.ParakeetV3 => "parakeet-v3",
                    _ => "faster-whisper-large-v3"
                };
                LocalTranscriptionWorkerManifest manifest = admission?.Manifest ?? new LocalTranscriptionWorkerManifest(
                    fallbackEngineId, "1", string.Empty, 0, string.Empty, string.Empty, fallbackEngineId, 0, string.Empty, []);
                LocalTranscriptionService service = new(
                    Path.Combine(LowbeamPaths.AppDataRoot, "Transcription"),
                    ffmpeg,
                    manifest,
                    new WhisperCppTranscriptionWorker());
                IProgress<LocalTranscriptionProgress> prog = new Progress<LocalTranscriptionProgress>(u =>
                {
                    if (!cts.IsCancellationRequested && !string.IsNullOrWhiteSpace(u.Detail))
                    {
                        SetVoiceDubStatus($"Step 1/3: {u.Detail}", Math.Clamp(u.Fraction * 33.0, 2, 33));
                    }
                });
                LocalTranscriptionResult res = await service.GenerateAsync(
                    media,
                    new LocalTranscriptionOptions(
                        _transcriptionLanguage,
                        RemoveMusic: _subsIgnoreMusic || !_stemMusicOn,
                        CleanAudio: false,
                        RelaxedSpeechFiltering: _subsCatchQuiet,
                        SoundCaptions: false,
                        TranslateToEnglishFlag: false,
                        Engine: _subEngine,
                        PreCleanedAudioPath: GetActiveCleanedAudioPathForSubtitles(media),
                        AudioPipelineHash: GetActiveAudioPipelineHash(media)),
                    prog,
                    cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                string generatedPath = res.Document.SourcePath;
                if (!string.IsNullOrWhiteSpace(generatedPath) && File.Exists(generatedPath))
                {
                    sourceDoc = res.Document;
                    if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
                    {
                        _nativeTranscriptDoc = sourceDoc;
                        LoadTranscriptDocument(generatedPath, media, announce: false);
                    }
                }
            }

            if (sourceDoc is not { Cues.Count: > 0 })
            {
                throw new InvalidOperationException("No spoken lines could be detected to dub or voice-swap.");
            }

            // Step 2: Translate to English when Auto-Dubbing foreign audio (or when Swap Voice + Translate is ON)
            bool alreadyEnglish = _transcriptionLanguage == LocalTranscriptionLanguage.English;
            bool wantEnglish = (!customSwap && !alreadyEnglish) || (customSwap && _voiceSwapTranslate);
            string srtBody;
            if (wantEnglish)
            {
                if (_translatedTranscriptDoc is { Cues.Count: > 0 } &&
                    string.Equals(_translatedSrtCacheMedia, media, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(_translatedSrtCacheText))
                {
                    srtBody = _translatedSrtCacheText;
                }
                else
                {
                    SetVoiceDubStatus("Step 2/3: Translating dialogue to natural English (Gemma 4 local)…", 35);
                    string rawSrt = BuildPlainSrtFromDocument(sourceDoc);
                    string translated = await LocalLlmTranslationService.TranslateSrtAsync(
                        rawSrt,
                        Path.GetFileName(media),
                        (pct, msg) => Dispatcher.BeginInvoke(() => SetVoiceDubStatus($"Step 2/3: {msg}", 35 + pct * 0.25)),
                        cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    if (string.Equals(_ownedMediaPath, media, StringComparison.OrdinalIgnoreCase))
                    {
                        _translatedSrtCacheText = translated;
                        _translatedSrtCacheMedia = media;
                        string savedTrans = WriteTranslatedSidecarSrt(media, translated);
                        _translatedTranscriptDoc = TimedTextService.Load(savedTrans);
                    }
                    srtBody = translated;
                }
            }
            else
            {
                srtBody = BuildPlainSrtFromDocument(sourceDoc);
            }

            tempSrt = Path.Combine(Path.GetTempPath(), $"lowbeam_vdub_{Guid.NewGuid():N}.srt");
            await File.WriteAllTextAsync(tempSrt, srtBody, new UTF8Encoding(false), cts.Token);

            // Step 3: Clone voice & render dubbed/swapped copy (with optional Bandit v2 FX/music preservation)
            string ttsLang = (!customSwap || wantEnglish) ? "English" : MapTranscriptionLangToQwenTts(_transcriptionLanguage);
            SetVoiceDubStatus("Step 3/3: Cloning & voicing speech locally (Qwen3-TTS)…", 62);
            string outPath = await EnhanceCopyService.RunVoiceDubOrSwapAsync(
                media,
                tempSrt,
                customSwap ? _uploadedVoiceRefPath : null,
                ttsLang,
                _voiceDubKeepBg,
                isWhole ? 0.0 : startSec,
                isWhole ? 0.0 : durSec,
                fullSec,
                msg => Dispatcher.BeginInvoke(() => SetVoiceDubStatus(msg, 75)),
                cts.Token,
                preCleanedVoicePath: GetActiveCleanedAudioPathForSubtitles(media));

            RememberCopy(outPath, customSwap ? "Voice swapped (Qwen3-TTS)" : "Auto-dubbed (Original voice)");
            RefreshRecentCopies();
            SetVoiceDubStatus($"Ready: {Path.GetFileName(outPath)} (original untouched).", 100);
            ShowToast($"Ready: {Path.GetFileName(outPath)}", outPath);
        }
        catch (OperationCanceledException)
        {
            SetVoiceDubStatus("Voice dub / swap cancelled.");
        }
        catch (Exception ex)
        {
            SetVoiceDubStatus($"Voice job failed: {ex.Message}");
            ShowToast($"Voice job failed: {ex.Message}", null);
        }
        finally
        {
            _voiceDubCts = null;
            EndGpuWorkflow(workflowLabel);
            SetVoiceDubButtonsState(running: false, customSwap: false);
            if (AudioEnhProgress is not null) AudioEnhProgress.Visibility = Visibility.Collapsed;
            if (SoundEnhanceProgressPanel is not null) SoundEnhanceProgressPanel.Visibility = Visibility.Collapsed;
            if (tempSrt is not null)
            {
                try { if (File.Exists(tempSrt)) File.Delete(tempSrt); } catch (IOException) { }
            }
        }
    }

    private static string BuildPlainSrtFromDocument(TimedTextDocument doc)
    {
        return string.Join("\n\n", doc.Cues.Select((c, idx) =>
            $"{idx + 1}\n{TimeSpan.FromMilliseconds(c.StartMilliseconds):hh\\:mm\\:ss\\,fff} --> {TimeSpan.FromMilliseconds(c.EndMilliseconds):hh\\:mm\\:ss\\,fff}\n{c.Text}"));
    }

    private static string MapTranscriptionLangToQwenTts(LocalTranscriptionLanguage lang) => lang switch
    {
        LocalTranscriptionLanguage.Spanish => "Spanish",
        LocalTranscriptionLanguage.French => "French",
        LocalTranscriptionLanguage.German => "German",
        LocalTranscriptionLanguage.Italian => "Italian",
        LocalTranscriptionLanguage.Portuguese => "Portuguese",
        LocalTranscriptionLanguage.Japanese => "Japanese",
        LocalTranscriptionLanguage.Korean => "Korean",
        LocalTranscriptionLanguage.Chinese => "Chinese",
        LocalTranscriptionLanguage.Russian => "Russian",
        LocalTranscriptionLanguage.English => "English",
        _ => "Auto"
    };
}
