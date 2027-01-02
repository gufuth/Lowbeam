namespace Lowbeam.App;

/// <summary>What the player window needs from a playback engine. Two engines implement it: mpv (preferred) and libVLC (fallback).</summary>
internal interface IPlaybackEngine : IDisposable
{
    bool HasMedia { get; }
    bool VoiceBoost { get; set; }
    bool AutoLevelVolume { get => false; set { } }
    bool NoiseReduction { get => false; set { } }
    bool NightMode { get => false; set { } }
    bool DeClip { get => false; set { } }
    bool LiveDeinterlace { get => false; set { } }
    bool RtxVideoHdr { get => false; set { } }
    string? ActiveLutPath => null;
    double ActiveLutStrength => 100.0;
    bool SetLut(string? cubePath, double strengthPercent = 100.0) => false;
    void SetHoldOriginalLut(bool hold) { }
    double GetDelaySeconds(bool audio) => 0.0;
    void ResetDelay(bool audio) { }
    void SetSecondarySubtitleTrack(int? trackId) { }
    void SetSubtitleStyle(int fontSize, int verticalPosPercent, bool darkBox) { }
    IReadOnlyList<(string Title, long TimeMs)> ReadChapters() => [];
    IReadOnlyList<(string Label, string Value)> ReadMediaInfoRows(string? activeAudioSummary = null) => [];
    long PlaybackRestartGeneration => 0;
    bool HasCompareTrack => false;
    string? LastCompareStatusNote => null;
    bool AttachCompareVideo(string restoredPath) => false;
    void SetCompareHoldOriginal(bool holdOriginal) { }
    void SetCompareSplitWipe(bool enable, double splitFraction = 0.5) { }
    void UpdateCompareSplitPosition(double splitFraction) { }
    void ClearCompareVideo() { }
    /// <summary>How strong the voice boost is, 0 to 100.</summary>
    double VoiceAmount { get; set; }
    /// <summary>Applies live picture tuning while the film plays. Returns false when this engine cannot.</summary>
    bool SetPicture(PictureLook look);
    string? SetUpscaleMode(string mode) => null;
    /// <summary>Turns NVIDIA RTX Video Super Resolution on or off. Returns a plain-words note when it cannot run.</summary>
    string? SetRtx(bool on);
    /// <summary>True only when the video filter is really in place and the decoder is feeding it.</summary>
    bool RtxActive { get; }
    string Name { get; }

    bool Open(string mediaPath, string? subtitlePath, nint windowHandle, long startMilliseconds, bool startPaused = false);
    EngineSnapshot? Read();
    void Play();
    void Pause();
    void Seek(long milliseconds);
    void SeekFast(long milliseconds) => Seek(milliseconds);
    bool TryReadPlayhead(out long positionMs, out long durationMs)
    {
        positionMs = 0;
        durationMs = 0;
        return false;
    }
    void StepFrame(bool forward, long currentMilliseconds, double framesPerSecond);
    void SetVolume(int percent);
    void SetMuted(bool muted);
    void SetRate(double rate);
    void SetZoom(double zoom, double panX, double panY, int videoWidth, int videoHeight);
    void SetOrientation(int rotateDegrees, bool flipHorizontal, bool flipVertical);
    void AddSubtitle(string subtitlePath);

    /// <summary>Shows a subtitle file whose contents just changed (live captions growing).</summary>
    void ReloadSubtitle(string subtitlePath) => AddSubtitle(subtitlePath);
    (string? Title, string? Artist, string? Album, string? ArtUri) ReadMeta();
    (IReadOnlyList<TrackInfo> Tracks, int Current) ReadAudioTracks();
    (IReadOnlyList<TrackInfo> Tracks, int Current) ReadSubtitleTracks();
    void SetAudioTrack(int id);

    /// <summary>Adds a sound file to the playing video as an extra audio track (does not switch to it).</summary>
    void AddAudioTrack(string path, string title);

    /// <summary>Plays the voice and music stems with each one switched on or off. When both are on, plays the
    /// original sound track instead.</summary>
    void SetStemMix(int voiceTrack, int musicTrack, bool voiceOn, bool musicOn, int originalTrack);
    void SetSubtitleTrack(int id);
    /// <summary>Moves subtitle or sound timing by a step. Returns the new value in seconds, or null when this engine cannot.</summary>
    double? NudgeDelay(bool audio, double deltaSeconds);
    /// <summary>Makes subtitles bigger or smaller. Returns the new scale, or null when this engine cannot.</summary>
    double? NudgeSubtitleScale(double delta);
    /// <summary>Loops the current film. Returns false when this engine cannot.</summary>
    bool SetRepeat(bool on);
    /// <summary>Saves the picture on screen to a PNG at full video size. Returns false when this engine cannot.</summary>
    bool TakeScreenshot(string pngPath);
    void Stop();
}
