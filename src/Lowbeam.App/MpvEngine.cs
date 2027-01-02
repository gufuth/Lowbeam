using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Lowbeam.App;

/// <summary>
/// libmpv host (vo=gpu-next, D3D11). Proven by the engine proof: exact frame step, backward step,
/// precise seek, window behaviour. The library is loaded from beside the app or LOWBEAM_MPV_DIR.
/// </summary>
internal sealed class MpvEngine : IPlaybackEngine
{
    private const string Dll = "libmpv-2.dll";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private nint _h;

    // Use the lighter profile when running over RDP or on software rendering.
    private static string BaseProfile => GpuPicker.IsRemoteSession || !GpuPicker.HardwareVisible ? "fast" : "high-quality";

    private static string DefaultHwdec
    {
        get
        {
            string? forced = Environment.GetEnvironmentVariable("LOWBEAM_HWDEC");
            if (!string.IsNullOrWhiteSpace(forced))
            {
                return forced;
            }
            return GpuPicker.IsRemoteSession ? "no" : "auto-safe";
        }
    }
    private long _wid;
    private bool _disposed;
    private bool _hasMedia;
    private bool _voiceBoost;
    private bool _autoLevelVolume;
    private bool _noiseReduction;
    private readonly object _gate = new();
    private readonly List<string> _artFiles = [];
    private string? _artPath;
    private int _generation;
    private volatile bool _started;
    private volatile bool _loaded;
    private volatile bool _failed;
    private volatile string? _expectedPath;
    private volatile string? _obsPath;
    private volatile string? _obsColormatrix;
    private volatile string? _obsPixelFormat;
    private long _obsTimePosBits = BitConverter.DoubleToInt64Bits(double.NaN);
    private long _obsDurationBits = BitConverter.DoubleToInt64Bits(double.NaN);
    private volatile bool _obsSeeking;
    private int _primaryVideoTrackId = 1;
    private Pump? _pump;

    private const int MpvFormatString = 1;
    private const int MpvFormatFlag = 3;
    private const int MpvFormatDouble = 5;
    private const ulong ObsTimePos = 101;
    private const ulong ObsDuration = 102;
    private const ulong ObsSeeking = 103;
    private const ulong ObsPath = 104;
    private const ulong ObsColormatrix = 105;
    private const ulong ObsPixelFormat = 106;

    /// <summary>One event-pump thread, bound to one mpv handle. It never touches a newer instance.</summary>
    private sealed class Pump
    {
        internal nint Handle;
        internal volatile bool Stop;
        internal Thread? Thread;
    }

    private MpvEngine() { }

    public string Name => "mpv";
    public bool HasMedia => _hasMedia && _h != nint.Zero;

    internal static string? FindDirectory()
    {
        string? env = Environment.GetEnvironmentVariable("LOWBEAM_MPV_DIR");
        string[] candidates =
        [
            env ?? string.Empty,
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "mpv"),
            Path.Combine(LowbeamPaths.RepoRoot, "libmpv"),
            Path.Combine(LowbeamPaths.AppDataRoot, "Components", "mpv")
        ];
        foreach (string dir in candidates)
        {
            if (dir.Length > 0 && File.Exists(Path.Combine(dir, Dll)))
            {
                return dir;
            }
        }

        return null;
    }

    internal static MpvEngine? TryCreate(out string reason)
    {
        string? directory = FindDirectory();
        if (directory is null)
        {
            reason = "mpv engine file (libmpv-2.dll) not found";
            return null;
        }

        try
        {
            SetDllDirectory(directory);
            // Prove the library loads and answers before we commit to it.
            nint probe = mpv_create();
            if (probe == nint.Zero)
            {
                reason = "mpv could not start";
                return null;
            }

            mpv_terminate_destroy(probe);
            reason = string.Empty;
            return new MpvEngine();
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
                or MarshalDirectiveException or SEHException)
        {
            reason = $"mpv could not load: {exception.Message}";
            return null;
        }
    }

    private bool EnsureInstance(nint windowHandle)
    {
        if (_h != nint.Zero && _wid == windowHandle)
        {
            return true;
        }

        DestroyInstance();
        _h = mpv_create();
        if (_h == nint.Zero)
        {
            return false;
        }

        _wid = windowHandle;
        string shaderCacheDir = Path.Combine(LowbeamPaths.AppDataRoot, "Cache", "Shaders");
        try { Directory.CreateDirectory(shaderCacheDir); } catch { }
        (string, string)[] options =
        [
            ("wid", ((long)windowHandle).ToString(Inv)),
            ("vo", "gpu-next"), ("gpu-api", "d3d11"), ("profile", BaseProfile),
            ("hwdec", DefaultHwdec), ("hwdec-codecs", "all"),
            ("gpu-shader-cache-dir", shaderCacheDir),
            ("icc-profile-auto", "yes"),
            ("keep-open", "yes"), ("target-colorspace-hint", "auto"),
            ("osd-level", "0"), ("osc", "no"), ("terminal", "no"), ("idle", "yes"),
            ("input-default-bindings", "no"), ("input-vo-keyboard", "no"), ("input-cursor", "no"),
            ("drag-and-drop", "no"),
            ("cursor-autohide", "no"), ("force-window", "yes"), ("config", "no"),
            ("sub-font-size", "42"), ("sub-color", "#F4E9D8"), ("sub-border-size", "2"),
            ("sub-shadow-offset", "1"), ("sub-auto", "no"), ("sub-codepage", "utf8"), ("audio-display", "embedded-first"),
            ("save-position-on-quit", "no"), ("ytdl", "no"), ("screenshot-high-bit-depth", "no"),
            ("hr-seek", "yes"), ("hr-seek-framedrop", "yes"), ("hr-seek-demuxer-offset", "1.5"),
            ("cache", "yes"), ("demuxer-max-bytes", "1024MiB"), ("demuxer-max-back-bytes", "512MiB"),
            ("tone-mapping", "st2094-10"), ("hdr-compute-peak", "yes"),
            ("allow-delayed-peak-detect", "no"), ("hdr-peak-decay-rate", "200"),
            ("sub-hdr-peak", "200"), ("image-subs-hdr-peak", "200"),
            ("interpolation", "no")
        ];
        List<string> problems = [];
        mpv_set_option_string(_h, "video-sync", "audio");
        if (!GpuPicker.IsRemoteSession)
        {
            mpv_set_option_string(_h, "d3d11-sync-interval", "1");
            mpv_set_option_string(_h, "d3d11-output-format", "rgb10_a2");
            mpv_set_option_string(_h, "d3d11-flip", "yes");
            mpv_set_option_string(_h, "swapchain-depth", "2");
        }

        string? gpuName = GpuPicker.PickName();
        if (!string.IsNullOrWhiteSpace(gpuName))
        {
            mpv_set_option_string(_h, "d3d11-adapter", gpuName);
        }

        string? debugLog = Environment.GetEnvironmentVariable("LOWBEAM_MPV_LOG");
        if (!string.IsNullOrWhiteSpace(debugLog))
        {
            mpv_set_option_string(_h, "log-file", debugLog);
            mpv_set_option_string(_h, "msg-level", "all=v");
        }

        foreach ((string key, string value) in options)
        {
            int rc = mpv_set_option_string(_h, key, value);
            if (rc < 0)
            {
                problems.Add($"option {key}={value}: {ErrorText(rc)}");
            }
        }

        ApplyUserConfOverrides(_h, problems);

        mpv_request_log_messages(_h, "no");
        int init = mpv_initialize(_h);
        if (init < 0)
        {
            problems.Add("initialize: " + ErrorText(init));
        }

        if (problems.Count > 0)
        {
            WriteLog(problems);
        }

        if (init < 0)
        {
            DestroyInstance();
            return false;
        }

        // Observe hot playback properties asynchronously so the 50ms UI timer and event pump never stall on _gate.
        _ = mpv_observe_property(_h, ObsTimePos, "time-pos", MpvFormatDouble);
        _ = mpv_observe_property(_h, ObsDuration, "duration", MpvFormatDouble);
        _ = mpv_observe_property(_h, ObsSeeking, "seeking", MpvFormatFlag);
        _ = mpv_observe_property(_h, ObsPath, "path", MpvFormatString);
        _ = mpv_observe_property(_h, ObsColormatrix, "video-params/colormatrix", MpvFormatString);
        _ = mpv_observe_property(_h, ObsPixelFormat, "video-params/pixelformat", MpvFormatString);

        Pump pump = new() { Handle = _h };
        pump.Thread = new Thread(() => RunPump(pump)) { IsBackground = true, Name = "mpv-events" };
        _pump = pump;
        pump.Thread.Start();
        return true;
    }

    private static string ErrorText(int rc) => Marshal.PtrToStringUTF8(mpv_error_string(rc)) ?? rc.ToString(Inv);

    private static void WriteLog(IEnumerable<string> lines)
    {
        LowbeamLog.Mpv(lines);
    }

    private static string? NormalizeMediaPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        try
        {
            return Path.GetFullPath(path).Replace('/', '\\').Trim();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return path.Replace('/', '\\').Trim();
        }
    }

    private bool MatchesExpectedPath()
    {
        string? expected = _expectedPath;
        if (string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }
        string? actual = NormalizeMediaPath(_obsPath ?? Str("path"));
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private void HandlePropertyChange(nint ev)
    {
        ulong replyId = (ulong)Marshal.ReadInt64(ev, 8);
        nint propPtr = Marshal.ReadIntPtr(ev, 16);
        if (propPtr == nint.Zero)
        {
            return;
        }

        // struct mpv_event_property { const char *name [0]; mpv_format format [8]; void *data [16]; }
        int format = Marshal.ReadInt32(propPtr, 8);
        nint dataPtr = Marshal.ReadIntPtr(propPtr, 16);
        switch (replyId)
        {
            case ObsTimePos:
                double pos = (format == MpvFormatDouble && dataPtr != nint.Zero)
                    ? BitConverter.Int64BitsToDouble(Marshal.ReadInt64(dataPtr))
                    : double.NaN;
                Interlocked.Exchange(ref _obsTimePosBits, BitConverter.DoubleToInt64Bits(pos));
                break;
            case ObsDuration:
                double dur = (format == MpvFormatDouble && dataPtr != nint.Zero)
                    ? BitConverter.Int64BitsToDouble(Marshal.ReadInt64(dataPtr))
                    : double.NaN;
                Interlocked.Exchange(ref _obsDurationBits, BitConverter.DoubleToInt64Bits(dur));
                break;
            case ObsSeeking:
                _obsSeeking = format == MpvFormatFlag && dataPtr != nint.Zero && Marshal.ReadInt32(dataPtr) != 0;
                break;
            case ObsPath:
                if (format == MpvFormatString && dataPtr != nint.Zero)
                {
                    nint strPtr = Marshal.ReadIntPtr(dataPtr);
                    _obsPath = strPtr != nint.Zero ? Marshal.PtrToStringUTF8(strPtr) : null;
                }
                else
                {
                    _obsPath = null;
                }
                break;
            case ObsColormatrix:
                if (format == MpvFormatString && dataPtr != nint.Zero)
                {
                    nint strPtr = Marshal.ReadIntPtr(dataPtr);
                    _obsColormatrix = strPtr != nint.Zero ? Marshal.PtrToStringUTF8(strPtr) : null;
                }
                else
                {
                    _obsColormatrix = null;
                }
                break;
            case ObsPixelFormat:
                if (format == MpvFormatString && dataPtr != nint.Zero)
                {
                    nint strPtr = Marshal.ReadIntPtr(dataPtr);
                    _obsPixelFormat = strPtr != nint.Zero ? Marshal.PtrToStringUTF8(strPtr) : null;
                }
                else
                {
                    _obsPixelFormat = null;
                }
                break;
        }
    }

    private void RunPump(Pump pump)
    {
        while (!pump.Stop)
        {
            nint ev = mpv_wait_event(pump.Handle, 0.2);
            if (ev == nint.Zero)
            {
                continue;
            }

            int id = Marshal.ReadInt32(ev);
            if (id == 1)
            {
                break;
            }

            switch (id)
            {
                case 6: // START_FILE
                    if (MatchesExpectedPath())
                    {
                        _started = true;
                        _failed = false;
                        _loaded = false;
                    }
                    break;
                case 8: // FILE_LOADED
                    if (_started && MatchesExpectedPath())
                    {
                        _loaded = true;
                        ApplyDolbyVisionPeakGuard();
                    }

                    break;
                case 21: // PLAYBACK_RESTART
                    Interlocked.Increment(ref _playbackRestartGen);
                    PlaybackRestarted?.Invoke();
                    break;
                case 22: // PROPERTY_CHANGE
                    HandlePropertyChange(ev);
                    break;
                case 7: // END_FILE: data -> { int reason; int error }
                    nint data = Marshal.ReadIntPtr(ev, 16);
                    if (_started && MatchesExpectedPath())
                    {
                        if (!_loaded && data != nint.Zero && Marshal.ReadInt32(data, 0) == 4)
                        {
                            _failed = true;
                            WriteLog(["end-file error: " + ErrorText(Marshal.ReadInt32(data, 4))]);
                        }
                        _started = false;
                    }

                    break;
            }
        }
    }

    private void DestroyInstance()
    {
        Pump? pump = _pump;
        _pump = null;
        if (pump is not null)
        {
            pump.Stop = true;
            if (pump.Handle != nint.Zero)
            {
                mpv_wakeup(pump.Handle);
            }

            pump.Thread?.Join(5000);
        }

        lock (_gate)
        {
            if (_h != nint.Zero)
            {
                nint h = _h;
                _h = nint.Zero;
                mpv_terminate_destroy(h);
            }

            _hasMedia = false;
        }
    }

    public bool Open(string mediaPath, string? subtitlePath, nint windowHandle, long startMilliseconds, bool startPaused = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!EnsureInstance(windowHandle))
        {
            return false;
        }

        // Per-file options travel with the file, so a fast reopen can never attach a subtitle to the wrong film.
        List<string> perFile = [];
        if (startMilliseconds > 0)
        {
            perFile.Add("start=" + (startMilliseconds / 1000.0).ToString("0.###", Inv));
        }

        if (startPaused)
        {
            perFile.Add("pause=yes");
        }

        if (subtitlePath is not null && File.Exists(subtitlePath))
        {
            perFile.Add($"sub-files=%{Encoding.UTF8.GetByteCount(subtitlePath)}%{subtitlePath}");
        }

        lock (_gate)
        {
            _generation++;
            _expectedPath = NormalizeMediaPath(mediaPath);
            _obsPath = null;
            _obsColormatrix = null;
            _obsPixelFormat = null;
            Interlocked.Exchange(ref _obsTimePosBits, BitConverter.DoubleToInt64Bits(double.NaN));
            Interlocked.Exchange(ref _obsDurationBits, BitConverter.DoubleToInt64Bits(double.NaN));
            _obsSeeking = false;
            _started = _loaded = _failed = false;
            _voiceChannelsChecked = false;
            _voiceSurround = false;
            _lastVoiceChannelCount = 0;
            _voiceChannelDelayUntilMs = 0;
            _artPath = null;
            _lastManagedSubtitlePath = null;
            _primaryVideoTrackId = 1;
            // Clear any previous file's stem filter graph, compare overlay, track overrides, and external files before loading the next file.
            _compareRestoredPath = null;
            _compareTrackId = 0;
            _compareHoldingOriginal = false;
            _compareSplitActive = false;
            CleanupSplitWipeShaderFile();
            Set("lavfi-complex", string.Empty);
            Set("vid", "auto");
            Set("aid", "auto");
            Set("sid", "auto");
            Set("secondary-sid", "no");
            Set("audio-files", string.Empty);
            Set("sub-files", string.Empty);
            Set("sub-visibility", "yes");
            Set("hdr-compute-peak", "yes");
            _activeLutSourcePath = null;
            _activeLutStrength = 100.0;
            _activeLutAppliedPath = null;
            Set("image-lut", string.Empty);
            Set("pause", "no");
            if (_hwNow != DefaultHwdec)
            {
                Set("hwdec", DefaultHwdec);
                _hwNow = DefaultHwdec;
            }
            ApplyPictureShaders();
            ApplyAudioFilters();
            int rc = perFile.Count > 0
                ? CommandAsync("loadfile", mediaPath, "replace", "-1", string.Join(',', perFile))
                : CommandAsync("loadfile", mediaPath, "replace");
            if (rc < 0)
            {
                WriteLog([$"loadfile {Path.GetFileName(mediaPath)}: {ErrorText(rc)}"]);
            }

            _hasMedia = rc >= 0;
            return _hasMedia;
        }
    }

    public bool AutoLevelVolume
    {
        get => _autoLevelVolume;
        set
        {
            if (_autoLevelVolume == value)
            {
                return;
            }
            _autoLevelVolume = value;
            ApplyVoiceBoost();
        }
    }

    public bool NoiseReduction
    {
        get => _noiseReduction;
        set
        {
            if (_noiseReduction == value)
            {
                return;
            }
            _noiseReduction = value;
            ApplyVoiceBoost();
        }
    }

    public bool VoiceBoost
    {
        get => _voiceBoost;
        set
        {
            _voiceBoost = value;
            ApplyVoiceBoost();
        }
    }

    private double _voiceAmount = 100;
    private PictureLook _look = PictureLook.Neutral;
    private bool _rtxWanted;
    private string _hwNow = "auto-safe";

    public bool RtxActive { get; private set; }

    public double VoiceAmount
    {
        get => _voiceAmount;
        set
        {
            _voiceAmount = Math.Clamp(value, 0, 100);
            ApplyVoiceBoost();
        }
    }

    private static string F(double value) => value.ToString("0.##", Inv);

    public bool SetPicture(PictureLook look)
    {
        if (_h == nint.Zero)
        {
            return false;
        }

        _look = look;
        // Shadows use gamma (lifts darks far more than highlights); the rest are plain colour controls.
        Set("gamma", F(Math.Pow(look.Shadows / 100, 0.9) * 14));
        Set("brightness", F(look.Brightness * 0.28));
        Set("contrast", F(look.Contrast * 0.70));
        Set("saturation", F(look.Colour * 0.90));
        Set("hue", F(Math.Clamp(look.Hue / 1.8, -100, 100)));
        ApplyVideoFilters();
        return true;
    }

    private string _upscaleMode = "off";

    public string UpscaleMode => _upscaleMode;

    public string? SetRtx(bool on) => SetUpscaleMode(on ? "rtx" : "off");

    public string? SetUpscaleMode(string mode)
    {
        _upscaleMode = mode.ToLowerInvariant() switch
        {
            "rtx" or "artcnn" or "crisp" or "cinema" => mode.ToLowerInvariant(),
            _ => "off"
        };
        _rtxWanted = _upscaleMode == "rtx";
        if (_h == nint.Zero)
        {
            return _upscaleMode != "off" ? "Play a video first." : null;
        }

        return ApplyVideoFilters();
    }

    private bool _liveDeinterlace;
    private bool _rtxVideoHdr;
    private string? _activeLutSourcePath;
    private double _activeLutStrength = 100.0;
    private string? _activeLutAppliedPath;
    private bool _holdingOriginalLut;

    public bool LiveDeinterlace
    {
        get => _liveDeinterlace;
        set
        {
            if (_liveDeinterlace == value) return;
            _liveDeinterlace = value;
            if (_h != nint.Zero) Set("vf", BuildVf());
        }
    }

    public bool RtxVideoHdr
    {
        get => _rtxVideoHdr;
        set
        {
            if (_rtxVideoHdr == value) return;
            _rtxVideoHdr = value;
            if (_h != nint.Zero) ApplyVideoFilters();
        }
    }

    public string? ActiveLutPath => _activeLutSourcePath;
    public double ActiveLutStrength => _activeLutStrength;

    public bool SetLut(string? cubePath, double strengthPercent = 100.0)
    {
        _activeLutStrength = Math.Clamp(strengthPercent, 0.0, 100.0);
        if (string.IsNullOrWhiteSpace(cubePath) || !File.Exists(cubePath) || _activeLutStrength <= 0.5)
        {
            _activeLutSourcePath = string.IsNullOrWhiteSpace(cubePath) ? null : cubePath;
            _activeLutAppliedPath = null;
            if (_h != nint.Zero) Set("image-lut", string.Empty);
            return true;
        }
        try
        {
            _activeLutSourcePath = Path.GetFullPath(cubePath);
            _activeLutAppliedPath = LutCubeBlender.PrepareBlendedCube(_activeLutSourcePath, _activeLutStrength);
            if (_h != nint.Zero && !_holdingOriginalLut)
            {
                Set("image-lut", _activeLutAppliedPath);
            }
            return true;
        }
        catch (Exception ex)
        {
            WriteLog([$"image-lut failed: {ex.Message}"]);
            return false;
        }
    }

    public void SetHoldOriginalLut(bool hold)
    {
        _holdingOriginalLut = hold;
        if (_h == nint.Zero) return;
        Set("image-lut", hold ? string.Empty : (_activeLutAppliedPath ?? string.Empty));
    }

    private void ApplyDolbyVisionPeakGuard()
    {
        try
        {
            double dvProfile = Num("current-tracks/video/dolby-vision-profile") ?? 0;
            string cm = (_obsColormatrix ?? Str("video-params/colormatrix") ?? string.Empty).ToLowerInvariant();
            bool isDoVi = dvProfile > 0.5 || cm.Contains("dolbyvision", StringComparison.Ordinal);
            Set("hdr-compute-peak", isDoVi ? "no" : "yes");
        }
        catch
        {
        }
    }

    private static readonly string ShaderDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Shaders");

    private static readonly string[] ShaderFiles = ["lb_whitebalance.glsl", "lb_shadows.glsl", "lb_denoise_knlm.glsl", "lb_sharpen_cas.glsl", "lb_clarity.glsl"];

    /// <summary>Loads the GPU picture shaders (shadow lift, denoise, sharpen) and sets their live strengths.</summary>
    private void ApplyPictureShaders()
    {
        // Banding uses mpv's own debander (libplacebo), which is widely used and tested.
        double band = Math.Clamp(_look.Banding / 100, 0, 1);
        Set("deband", band > 0.001 ? "yes" : "no");
        if (band > 0.001)
        {
            Set("deband-iterations", band > 0.6 ? "4" : "2");
            Set("deband-threshold", F(16 + 64 * band));
            Set("deband-range", F(12 + 20 * band));
            Set("deband-grain", F(6 + 18 * band));
        }

        bool anyLook = _look.Shadows > 0 || _look.Grain > 0 || _look.Sharp > 0 || _look.Clarity > 0
            || Math.Abs(_look.Temp) > 0.01 || Math.Abs(_look.Tint) > 0.01;
        bool skipHeavy = GpuPicker.IsRemoteSession;
        List<string> paths = [];
        if (anyLook)
        {
            paths.AddRange(ShaderFiles
                .Where(f => !skipHeavy || !string.Equals(f, "lb_denoise_knlm.glsl", StringComparison.OrdinalIgnoreCase))
                .Select(f => System.IO.Path.Combine(ShaderDir, f))
                .Where(System.IO.File.Exists)
                .Select(p => p.Replace('\\', '/')));
        }
        if (!skipHeavy && _upscaleMode == "cinema")
        {
            string krig = System.IO.Path.Combine(ShaderDir, "KrigBilateral.glsl");
            string ssim = System.IO.Path.Combine(ShaderDir, "SSimSuperRes.glsl");
            if (System.IO.File.Exists(krig)) paths.Add(krig.Replace('\\', '/'));
            if (System.IO.File.Exists(ssim)) paths.Add(ssim.Replace('\\', '/'));
            Set("scale", "ewa_lanczossharp");
        }
        else if (!skipHeavy && _upscaleMode == "artcnn")
        {
            string upShader = System.IO.Path.Combine(ShaderDir, "lb_artcnn_lite.glsl");
            if (System.IO.File.Exists(upShader))
            {
                paths.Add(upShader.Replace('\\', '/'));
            }
        }
        else if (_upscaleMode == "crisp")
        {
            string crispShader = System.IO.Path.Combine(ShaderDir, "lb_crisp_live.glsl");
            if (System.IO.File.Exists(crispShader))
            {
                paths.Add(crispShader.Replace('\\', '/'));
            }
        }
        if (_compareSplitActive && !string.IsNullOrEmpty(_compareSplitShaderPath) && System.IO.File.Exists(_compareSplitShaderPath))
        {
            paths.Add(_compareSplitShaderPath.Replace('\\', '/'));
        }
        if (paths.Count == 0)
        {
            Set("glsl-shaders", string.Empty);
            Set("glsl-shader-opts", string.Empty);
            return;
        }

        Set("glsl-shaders", string.Join(';', paths));
        ApplyPictureShaderOpts();
    }

    private void ApplyPictureShaderOpts()
    {
        bool anyLook = _look.Shadows > 0 || _look.Grain > 0 || _look.Sharp > 0 || _look.Clarity > 0
            || Math.Abs(_look.Temp) > 0.01 || Math.Abs(_look.Tint) > 0.01;
        List<string> opts = [];
        if (anyLook)
        {
            opts.Add($"LB_LIFT={F(Math.Pow(_look.Shadows / 100, 0.9) * 0.8)}");
            opts.Add($"KNL_STR={F(Math.Sqrt(_look.Grain / 100) * 0.2)}");
            opts.Add($"CAS_STR={F(Math.Sqrt(_look.Sharp / 100))}");
            opts.Add($"LB_CLARITY={F(_look.Clarity / 100)}");
            opts.Add($"WB_TEMP={F(_look.Temp / 100)}");
            opts.Add($"WB_TINT={F(_look.Tint / 100)}");
        }
        if (_compareSplitActive)
        {
            opts.Add($"SPLIT_X={F(Math.Clamp(_compareSplitX, 0.02, 0.98))}");
        }
        if (opts.Count > 0)
        {
            Set("glsl-shader-opts", string.Join(',', opts));
        }
    }

    // One place decides the decoder and filter chain, because RTX needs the picture to stay on the
    // graphics card while grain and sharpening filters need it copied back to the CPU.
    private string? ApplyVideoFilters()
    {
        // Grain and sharpening run as a GPU shader (non-local means denoise plus adaptive sharpen),
        // so the picture never leaves the graphics card and RTX can run at the same time.
        string? note = null;
        bool useRtx = _rtxWanted && !_compareSplitActive;
        string hardware = _compareSplitActive ? "d3d11va-copy" : (useRtx ? "d3d11va" : DefaultHwdec);
        if (hardware != _hwNow)
        {
            Set("hwdec", hardware);
            _hwNow = hardware;
        }

        ApplyPictureShaders();
        bool alreadyBigEnough = false;
        if (useRtx)
        {
            double videoHeight = Num("video-params/h") ?? 0;
            double screenHeight = Num("osd-dimensions/h") ?? 0;
            if (videoHeight > 0 && screenHeight > 0 && videoHeight >= screenHeight * 0.95)
            {
                // The picture is already as big as the screen; upscaling it further only wastes the GPU.
                alreadyBigEnough = true;
                _vsrFilter = null;
            }
            else
            {
                double scale = videoHeight > 0 && screenHeight > 0
                    ? Math.Clamp(Math.Floor(screenHeight / videoHeight * 10) / 10, 1.5, 4)
                    : 2;
                bool is10Bit = IsSource10Bit();
                _vsrFilter = $"@vsr:d3d11vpp=scaling-mode=nvidia:scale={F(scale)}:format={(is10Bit ? "p010" : "nv12")}";
            }
        }
        else
        {
            _vsrFilter = null;
        }

        Set("vf", BuildVf());

        RtxActive = useRtx && !alreadyBigEnough && (Str("vf") ?? string.Empty).Contains("d3d11vpp", StringComparison.Ordinal);
        if (useRtx && !alreadyBigEnough && !RtxActive && _vsrFilter is not null && _vsrFilter.Contains("format=p010", StringComparison.Ordinal))
        {
            // Fallback to nv12 if the graphics driver rejects 10-bit p010 for VSR on this stream.
            _vsrFilter = _vsrFilter.Replace("format=p010", "format=nv12", StringComparison.Ordinal);
            Set("vf", BuildVf());
            RtxActive = (Str("vf") ?? string.Empty).Contains("d3d11vpp", StringComparison.Ordinal);
        }
        if (_rtxWanted && _compareSplitActive)
        {
            note = "Live RTX Upscale is paused while Split Wipe is active — it resumes automatically when Split Wipe turns off.";
        }
        else if (alreadyBigEnough)
        {
            note = "This video is already as big as your screen, so RTX upscaling was skipped.";
        }
        else if (useRtx && !RtxActive)
        {
            note = "The graphics driver did not accept RTX Super Resolution for this video.";
        }

        return note;
    }

    private long _playbackRestartGen;
    private bool _nightMode;
    private double _playbackRate = 1.0;
    private bool _rubberbandProbed;
    private bool _rubberbandSupported;
    private string? _compareRestoredPath;
    private bool _compareHoldingOriginal;
    private bool _compareSplitActive;
    private double _compareSplitX = 0.5;
    private string? _compareSplitShaderPath;

    public long PlaybackRestartGeneration => Volatile.Read(ref _playbackRestartGen);
    internal event Action? PlaybackRestarted;
    public bool HasCompareTrack => _compareRestoredPath is not null;
    public bool CompareSplitActive => _compareSplitActive;

    public bool NightMode
    {
        get => _nightMode;
        set
        {
            if (_nightMode == value) return;
            _nightMode = value;
            ApplyAudioFilters();
        }
    }

    private bool _deClip;

    public bool DeClip
    {
        get => _deClip;
        set
        {
            if (_deClip == value) return;
            _deClip = value;
            ApplyAudioFilters();
        }
    }

    internal static string BuildAfString(
        double playbackRate,
        bool rubberbandSupported,
        bool voiceBoost,
        double voiceAmount,
        bool voiceSurround,
        bool nightMode,
        bool noiseReduction,
        bool autoLevelVolume,
        bool deClip = false)
    {
        List<string> chain = [];
        if (Math.Abs(playbackRate - 1.0) > 0.01)
        {
            string pitch = playbackRate is >= 0.85 and <= 1.2
                ? "@pitch:scaletempo"
                : playbackRate > 2.2 && rubberbandSupported
                    ? "@pitch:rubberband"
                    : "@pitch:scaletempo2";
            chain.Add(pitch);
        }

        double k = voiceAmount / 100.0;
        double nr = Math.Clamp(5 + 8 * k, 5, 13);
        string centre = voiceSurround
            ? "pan=stereo|FL=1.0*c2+0.22*c0+0.1*c4|FR=1.0*c2+0.22*c1+0.1*c5,"
            : string.Empty;

        string? lavfi = null;
        if (voiceBoost)
        {
            double effectiveNr = noiseReduction ? Math.Max(nr, 12) : nr;
            string nf = noiseReduction ? "-35" : "-40";
            // Compose AutoLevel cleanly with VoiceBoost and NightMode instead of silently dropping it.
            string leveler = nightMode
                ? (autoLevelVolume
                    ? "speechnorm=e=6.25:r=0.00005:t=0.02:c=1.0:p=0.92:l=1,dynaudnorm=f=180:g=15:p=0.9:m=6:r=0.45:n=1"
                    : "speechnorm=e=6.25:r=0.00005:t=0.02:c=1.0:p=0.92:l=1")
                : (autoLevelVolume
                    ? "dynaudnorm=f=150:g=15:p=0.9:m=12:r=0.45:n=1"
                    : "dynaudnorm=f=250:g=21:p=0.9:m=25:s=8");
            lavfi = $"{centre}highpass=f=90,{leveler},afftdn=nr={F(effectiveNr)}:nf={nf}:tn=1,equalizer=f=170:t=o:w=1:g={F(-2 * k)},equalizer=f=1000:t=o:w=1:g={F(2.5 * k)},equalizer=f=3000:t=o:w=1:g={F(3.5 * k)},acompressor=threshold=0.09:ratio={F(2 + 2 * k)}:attack=10:release=250:makeup={F(1 + 2 * k)},alimiter=limit=0.95";
        }
        else if (nightMode)
        {
            string nrPart = noiseReduction ? "afftdn=nr=12:nf=-35:tn=1," : string.Empty;
            string alPart = autoLevelVolume ? ",dynaudnorm=f=180:g=15:p=0.9:m=6:r=0.45:n=1" : string.Empty;
            lavfi = $"highpass=f=85,{nrPart}acompressor=threshold=0.1:ratio=3:attack=10:release=200:makeup=1:link=maximum,speechnorm=e=6.25:r=0.00005:t=0.02:c=1.0:p=0.92:l=1{alPart}";
        }
        else if (autoLevelVolume && noiseReduction)
        {
            lavfi = "highpass=f=85,afftdn=nr=12:nf=-35:tn=1,dynaudnorm=f=150:g=15:p=0.9:m=4:r=0.45:n=1,alimiter=limit=0.95";
        }
        else if (noiseReduction)
        {
            lavfi = "highpass=f=85,afftdn=nr=12:nf=-35:tn=1";
        }
        else if (autoLevelVolume)
        {
            lavfi = "highpass=f=85,dynaudnorm=f=150:g=15:p=0.9:m=4:r=0.45:n=1,alimiter=limit=0.95";
        }

        if (deClip)
        {
            lavfi = string.IsNullOrEmpty(lavfi) ? "adeclip" : $"adeclip,{lavfi}";
        }

        if (!string.IsNullOrEmpty(lavfi))
        {
            chain.Add($"lavfi=[{lavfi}]");
        }
        return string.Join(',', chain);
    }

    private void ApplyVoiceBoost() => ApplyAudioFilters();

    private void ApplyAudioFilters()
    {
        if (_h == nint.Zero)
        {
            return;
        }

        if (_playbackRate > 2.2 && !_rubberbandProbed)
        {
            _rubberbandProbed = true;
            int rc;
            lock (_gate)
            {
                rc = _h != nint.Zero ? mpv_set_property_string(_h, "af", "@pitch:rubberband") : -1;
            }
            _rubberbandSupported = rc >= 0;
        }

        string af = BuildAfString(
            _playbackRate, _rubberbandSupported,
            _voiceBoost, _voiceAmount, _voiceSurround,
            _nightMode, _noiseReduction, _autoLevelVolume, _deClip);
        Set("af", af);
    }

    internal static string BuildSplitWipeGlsl(double splitX)
    {
        string sx = Math.Clamp(splitX, 0.02, 0.98).ToString("0.####", Inv);
        return
            "//!HOOK MAIN\n" +
            "//!DESC Lowbeam 60fps Before/After Split Wipe\n" +
            "//!BIND HOOKED\n" +
            "//!WIDTH HOOKED.w 2 /\n" +
            "//!HEIGHT HOOKED.h\n" +
            "//!PARAM SPLIT_X\n" +
            "//!TYPE float\n" +
            "//!MINIMUM 0.02\n" +
            "//!MAXIMUM 0.98\n" +
            $"{sx}\n\n" +
            "vec4 hook() {\n" +
            "    float x = HOOKED_pos.x;\n" +
            "    float sx = SPLIT_X;\n" +
            "    if (abs(x - sx) < 0.002) {\n" +
            "        return vec4(0.902, 0.737, 0.416, 1.0);\n" +
            "    }\n" +
            "    vec2 uv = x < sx ? vec2(x * 0.5, HOOKED_pos.y) : vec2(0.5 + x * 0.5, HOOKED_pos.y);\n" +
            "    return HOOKED_tex(uv);\n" +
            "}\n";
    }

    private int _compareTrackId;

    private int FindLatestVideoTrackId()
    {
        int count = (int)Math.Max(0, Num("track-list/count") ?? 0);
        int maxId = 0;
        for (int i = 0; i < count; i++)
        {
            if (Str($"track-list/{i}/type") == "video")
            {
                int id = (int)(Num($"track-list/{i}/id") ?? 0);
                if (id > maxId) maxId = id;
            }
        }
        return maxId > 1 ? maxId : 2;
    }

    private bool IsSource10Bit()
    {
        string fmt = (_obsPixelFormat ?? Str("video-params/pixelformat") ?? string.Empty).ToLowerInvariant();
        return fmt.Contains("10", StringComparison.Ordinal) || fmt.Contains("12", StringComparison.Ordinal) || fmt.Contains("p010", StringComparison.Ordinal);
    }

    private void CleanupSplitWipeShaderFile()
    {
        string? prev = _compareSplitShaderPath;
        _compareSplitShaderPath = null;
        if (!string.IsNullOrEmpty(prev))
        {
            try { if (File.Exists(prev)) File.Delete(prev); } catch (IOException) { }
        }
    }

    private int FindActivePrimaryVideoTrackId()
    {
        if (Num("vid") is double currentVid && currentVid >= 1)
        {
            return (int)currentVid;
        }
        int count = (int)Math.Max(0, Num("track-list/count") ?? 0);
        for (int i = 0; i < count; i++)
        {
            if (Str($"track-list/{i}/type") == "video" && !Flag($"track-list/{i}/albumart"))
            {
                int id = (int)(Num($"track-list/{i}/id") ?? 0);
                if (id >= 1) return id;
            }
        }
        return 1;
    }

    public bool AttachCompareVideo(string restoredPath)
    {
        if (!HasMedia || string.IsNullOrWhiteSpace(restoredPath) || !System.IO.File.Exists(restoredPath))
        {
            return false;
        }
        ClearCompareVideo();
        _primaryVideoTrackId = FindActivePrimaryVideoTrackId();
        int rc = Command("video-add", restoredPath, "auto");
        if (rc < 0)
        {
            return false;
        }
        _compareTrackId = FindLatestVideoTrackId();
        _compareRestoredPath = restoredPath;
        _compareHoldingOriginal = false;
        Set("vid", _compareTrackId.ToString(Inv));
        return true;
    }

    public void SetCompareHoldOriginal(bool showOriginal)
    {
        if (_compareRestoredPath is null || _compareSplitActive || _compareHoldingOriginal == showOriginal)
        {
            return;
        }
        _compareHoldingOriginal = showOriginal;
        int origId = Math.Max(1, _primaryVideoTrackId);
        Set("vid", showOriginal ? origId.ToString(Inv) : (_compareTrackId > 0 ? _compareTrackId : origId + 1).ToString(Inv));
    }

    public string? LastCompareStatusNote { get; private set; }

    public bool SetCompareSplitWipe(bool enable, double splitX = 0.5)
    {
        if (!HasMedia || _compareRestoredPath is null)
        {
            return false;
        }
        int origId = Math.Max(1, _primaryVideoTrackId);
        int cmpId = _compareTrackId > 0 && _compareTrackId != origId ? _compareTrackId : origId + 1;
        if (!enable)
        {
            if (!_compareSplitActive) return true;
            _compareSplitActive = false;
            CleanupSplitWipeShaderFile();
            Set("lavfi-complex", string.Empty);
            Set("vid", _compareHoldingOriginal ? origId.ToString(Inv) : cmpId.ToString(Inv));
            LastCompareStatusNote = ApplyVideoFilters();
            return true;
        }

        _compareSplitX = Math.Clamp(splitX, 0.02, 0.98);
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lowbeam_shaders");
        System.IO.Directory.CreateDirectory(dir);
        CleanupSplitWipeShaderFile();
        _compareSplitShaderPath = System.IO.Path.Combine(dir, $"lb_split_wipe_{Environment.ProcessId}_{Guid.NewGuid():N}.glsl");
        System.IO.File.WriteAllText(_compareSplitShaderPath, BuildSplitWipeGlsl(_compareSplitX));

        _compareSplitActive = true;
        LastCompareStatusNote = ApplyVideoFilters();
        string fmt = IsSource10Bit() ? "p010" : "yuv420p";
        Set("vid", "no");
        Set("lavfi-complex", $"[vid{origId}]setsar=1,format={fmt}[a];[vid{cmpId}]setsar=1,format={fmt}[b];[a][b]scale2ref[v1][v2];[v1][v2]hstack=inputs=2[vo]");
        return true;
    }

    public void UpdateCompareSplitPosition(double splitX)
    {
        if (!_compareSplitActive) return;
        _compareSplitX = Math.Clamp(splitX, 0.02, 0.98);
        // Live uniform update via glsl-shader-opts — 60fps smooth with zero disk writes or shader recompiles.
        ApplyPictureShaderOpts();
    }

    public void ClearCompareVideo()
    {
        if (_compareSplitActive)
        {
            SetCompareSplitWipe(false);
        }
        if (_compareRestoredPath is not null)
        {
            int oldId = _compareTrackId;
            int origId = Math.Max(1, _primaryVideoTrackId);
            _compareRestoredPath = null;
            _compareTrackId = 0;
            _compareHoldingOriginal = false;
            Set("vid", origId.ToString(Inv));
            if (oldId > 0 && oldId != origId)
            {
                Command("video-remove", oldId.ToString(Inv));
            }
        }
    }

    private bool _voiceSurround;
    private bool _voiceChannelsChecked;
    private int _lastVoiceChannelCount;
    private long _voiceChannelDelayUntilMs;
    private string? _lastManagedSubtitlePath;

    /// <summary>Once the sound is playing, find out whether it is surround and, if so, retune Voices once.</summary>
    private void CheckVoiceChannels()
    {
        if (!_voiceBoost ||
            Environment.TickCount64 < _voiceChannelDelayUntilMs ||
            Num("audio-params/channel-count") is not double count)
        {
            return;
        }

        int ch = (int)Math.Round(count);
        if (_voiceChannelsChecked && ch == _lastVoiceChannelCount)
        {
            return;
        }

        _voiceChannelsChecked = true;
        _lastVoiceChannelCount = ch;
        bool surround = ch >= 6;
        if (surround != _voiceSurround)
        {
            _voiceSurround = surround;
            ApplyVoiceBoost();
        }
    }

    public EngineSnapshot? Read()
    {
        if (_h == nint.Zero || !_hasMedia)
        {
            return null;
        }

        if (_failed)
        {
            return new EngineSnapshot(0, 0, 7, (int)Math.Round(Num("volume") ?? 0), Flag("mute"), Num("speed") ?? 1.0, 0, 0, 0);
        }
        if (!_loaded)
        {
            return new EngineSnapshot(0, 0, 2, (int)Math.Round(Num("volume") ?? 0), Flag("mute"), Num("speed") ?? 1.0, 0, 0, 0);
        }

        CheckVoiceChannels();
        double? duration = Num("duration");
        bool paused = Flag("pause");
        bool ended = Flag("eof-reached");
        int state = ended
            ? EngineSnapshot.StateEnded
            : paused
                ? EngineSnapshot.StatePaused
                : EngineSnapshot.StatePlaying;

        return new EngineSnapshot(
            (long)Math.Max(0, (Num("time-pos") ?? 0) * 1000),
            (long)Math.Max(0, (duration ?? 0) * 1000),
            state,
            (int)Math.Round(Num("volume") ?? 0),
            Flag("mute"),
            Num("speed") ?? 1.0,
            (int)(Num("video-params/w") ?? 0),
            (int)(Num("video-params/h") ?? 0),
            Num("container-fps") ?? 0);
    }

    public void Play()
    {
        if (!HasMedia)
        {
            return;
        }

        if (Flag("eof-reached"))
        {
            Command("seek", "0", "absolute");
        }

        Set("pause", "no");
    }

    public void Pause()
    {
        if (HasMedia)
        {
            Set("pause", "yes");
        }
    }

    public void Seek(long milliseconds)
    {
        if (HasMedia)
        {
            CommandAsync("seek", (Math.Max(0, milliseconds) / 1000.0).ToString("0.###", Inv), "absolute");
        }
    }

    /// <summary>Fast keyframe seek for buttery live-drag scrubbing without stalling the UI thread.</summary>
    public void SeekFast(long milliseconds)
    {
        if (HasMedia)
        {
            CommandAsync("seek", (Math.Max(0, milliseconds) / 1000.0).ToString("0.###", Inv), "absolute+keyframes");
        }
    }

    public bool TryReadPlayhead(out long positionMs, out long durationMs)
    {
        positionMs = 0;
        durationMs = 0;
        if (_h == nint.Zero || !_hasMedia || !_loaded || _failed || _obsSeeking)
        {
            return false;
        }
        // Read lock-free from mpv_observe_property cache so the 50ms UI timer never stalls on _gate.
        double pos = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _obsTimePosBits));
        double dur = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _obsDurationBits));
        if (double.IsNaN(pos) || double.IsNaN(dur))
        {
            return false;
        }
        positionMs = (long)Math.Max(0, pos * 1000.0);
        durationMs = (long)Math.Max(0, dur * 1000.0);
        return true;
    }

    public void StepFrame(bool forward, long currentMilliseconds, double framesPerSecond)
    {
        if (!HasMedia)
        {
            return;
        }

        Set("pause", "yes");
        CommandAsync(forward ? "frame-step" : "frame-back-step");
    }

    public void SetVolume(int percent)
    {
        if (_h != nint.Zero)
        {
            Set("volume", Math.Clamp(percent, 0, 100).ToString(Inv));
        }
    }

    public void SetMuted(bool muted)
    {
        if (_h != nint.Zero)
        {
            Set("mute", muted ? "yes" : "no");
        }
    }

    public void SetRate(double rate)
    {
        if (_h != nint.Zero)
        {
            _playbackRate = Math.Clamp(rate, 0.25, 4.0);
            Set("speed", _playbackRate.ToString("0.###", Inv));
            ApplyAudioFilters();
        }
    }

    public double? NudgeDelay(bool audio, double deltaSeconds)
    {
        string name = audio ? "audio-delay" : "sub-delay";
        double next = Math.Round(Math.Clamp((Num(name) ?? 0) + deltaSeconds, -30, 30), 2);
        if (!HasMedia)
        {
            return null;
        }

        Set(name, next.ToString("0.##", Inv));
        return next;
    }

    public double? NudgeSubtitleScale(double delta)
    {
        if (!HasMedia)
        {
            return null;
        }

        double next = Math.Round(Math.Clamp((Num("sub-scale") ?? 1) + delta, 0.5, 3), 2);
        Set("sub-scale", next.ToString("0.##", Inv));
        return next;
    }

    public bool SetRepeat(bool on)
    {
        if (_h == nint.Zero)
        {
            return false;
        }

        Set("loop-file", on ? "inf" : "no");
        return true;
    }

    private string? _vsrFilter;
    private bool _flipH;
    private bool _flipV;

    public double GetDelaySeconds(bool audio) => HasMedia ? Math.Round(Num(audio ? "audio-delay" : "sub-delay") ?? 0.0, 2) : 0.0;

    public void ResetDelay(bool audio)
    {
        if (HasMedia) Set(audio ? "audio-delay" : "sub-delay", "0");
    }

    public void SetSecondarySubtitleTrack(int? trackId)
    {
        if (!HasMedia) return;
        Set("secondary-sid", trackId is int id && id > 0 ? id.ToString(Inv) : "no");
    }

    public void SetSubtitleStyle(int fontSize, int verticalPosPercent, bool darkBox)
    {
        if (_h == nint.Zero) return;
        Set("sub-font-size", Math.Clamp(fontSize, 20, 84).ToString(Inv));
        Set("sub-pos", Math.Clamp(verticalPosPercent, 50, 100).ToString(Inv));
        Set("sub-back-color", darkBox ? "#AA0F1012" : "#00000000");
    }

    public IReadOnlyList<(string Title, long TimeMs)> ReadChapters()
    {
        if (!HasMedia) return [];
        int count = (int)Math.Max(0, Num("chapter-list/count") ?? 0);
        if (count == 0) return [];
        List<(string, long)> chapters = new(count);
        for (int i = 0; i < count; i++)
        {
            string title = Str($"chapter-list/{i}/title") ?? $"Chapter {i + 1}";
            long ms = (long)Math.Max(0, (Num($"chapter-list/{i}/time") ?? 0) * 1000.0);
            chapters.Add((title, ms));
        }
        return chapters;
    }

    public IReadOnlyList<(string Label, string Value)> ReadMediaInfoRows(string? activeAudioSummary = null)
    {
        if (!HasMedia) return [("Status", "No media loaded")];
        List<(string, string)> rows = [];
        int vw = (int)(Num("video-params/w") ?? 0);
        int vh = (int)(Num("video-params/h") ?? 0);
        double fps = Num("estimated-vf-fps") ?? Num("container-fps") ?? 0;
        string vcodec = Str("video-codec") ?? Str("video-format") ?? "none";
        string pixFmt = _obsPixelFormat ?? Str("video-params/pixelformat") ?? "";
        string primaries = Str("video-params/primaries") ?? "";
        string gamma = Str("video-params/gamma") ?? "";
        double dvProfile = Num("current-tracks/video/dolby-vision-profile") ?? 0;
        string hwdec = Str("hwdec-current") ?? "software";
        double vBitrate = (Num("video-bitrate") ?? 0) / 1_000_000.0;
        double aBitrate = (Num("audio-bitrate") ?? 0) / 1000.0;
        string acodec = Str("audio-codec-name") ?? Str("audio-codec") ?? "none";
        int aCh = (int)(Num("audio-params/channel-count") ?? 0);
        int aSr = (int)(Num("audio-params/samplerate") ?? 0);
        int dropped = (int)(Num("frame-drop-count") ?? 0);

        if (vw > 0 && vh > 0)
        {
            rows.Add(("Video", $"{vw}×{vh} · {fps:0.##} fps · {vcodec}"));
            string colorStr = dvProfile > 0.5
                ? $"Dolby Vision P{dvProfile:0} ({pixFmt})"
                : $"{(string.IsNullOrEmpty(gamma) ? "SDR" : gamma.ToUpperInvariant())} / {(string.IsNullOrEmpty(primaries) ? "bt.709" : primaries)} ({pixFmt})";
            rows.Add(("Color / HDR", colorStr));
            rows.Add(("Decoder", $"{hwdec} · vo=gpu-next (d3d11) · drop={dropped}"));
            if (vBitrate > 0.01) rows.Add(("Video Bitrate", $"{vBitrate:0.2} Mbps"));
        }
        rows.Add(("Audio", $"{acodec} · {aCh}ch · {(aSr > 0 ? $"{aSr / 1000.0:0.#} kHz" : "—")}{(aBitrate > 1 ? $" · {aBitrate:0} kbps" : "")}"));
        string shaders = Str("glsl-shaders") ?? "";
        string lut = _activeLutSourcePath is not null ? $"{Path.GetFileName(_activeLutSourcePath)} ({_activeLutStrength:0}%)" : "None";
        rows.Add(("Shaders / LUT", $"{(string.IsNullOrWhiteSpace(shaders) ? "None" : $"{shaders.Split(';').Length} active")} · LUT: {lut}"));
        if (!string.IsNullOrWhiteSpace(activeAudioSummary)) rows.Add(("Audio Chain", activeAudioSummary));
        rows.Add(("Sync Delays", $"Subs {GetDelaySeconds(false):+0.0;-0.0;0.0}s · Audio {GetDelaySeconds(true):+0.0;-0.0;0.0}s"));
        return rows;
    }

    private string BuildVf()
    {
        List<string> parts = new();
        if (_liveDeinterlace) { parts.Add("@deint:bwdif=mode=send_frame:parity=auto:deint=interlaced"); }
        if (_flipH) { parts.Add("@lbflh:hflip"); }
        if (_flipV) { parts.Add("@lbflv:vflip"); }
        if (_vsrFilter is not null) { parts.Add(_vsrFilter); }
        if (_rtxVideoHdr && !_compareSplitActive) { parts.Add("@rtxhdr:d3d11vpp=nvidia-true-hdr"); }
        return string.Join(',', parts);
    }

    /// <summary>Turn the picture (0, 90, 180, 270 degrees) and mirror it left-right or upside-down.</summary>
    public void SetOrientation(int rotateDegrees, bool flipHorizontal, bool flipVertical)
    {
        if (!HasMedia)
        {
            return;
        }

        _flipH = flipHorizontal;
        _flipV = flipVertical;
        Set("video-rotate", (((rotateDegrees % 360) + 360) % 360).ToString(Inv));
        Set("vf", BuildVf());
    }

    public void SetZoom(double zoom, double panX, double panY, int videoWidth, int videoHeight)
    {
        if (!HasMedia)
        {
            return;
        }

        if (zoom <= 1.001)
        {
            Set("video-zoom", "0");
            Set("video-pan-x", "0");
            Set("video-pan-y", "0");
            return;
        }

        double edge = (zoom - 1) / (2 * zoom);
        Set("video-zoom", Math.Log2(zoom).ToString("0.####", Inv));
        Set("video-pan-x", (-Math.Clamp(panX, -1, 1) * edge).ToString("0.####", Inv));
        Set("video-pan-y", (-Math.Clamp(panY, -1, 1) * edge).ToString("0.####", Inv));
    }

    public void AddSubtitle(string subtitlePath)
    {
        lock (_gate)
        {
            if (HasMedia && File.Exists(subtitlePath))
            {
                Command("sub-add", subtitlePath, "select");
                Set("sub-visibility", "yes");
            }
        }
    }

    public void ReloadSubtitle(string subtitlePath)
    {
        lock (_gate)
        {
            if (!HasMedia || !File.Exists(subtitlePath))
            {
                return;
            }

            string normalized = Path.GetFullPath(subtitlePath);
            int count = (int)(Num("track-list/count") ?? 0);
            string? oldManagedId = null;
            for (int i = 0; i < count; i++)
            {
                if (Str($"track-list/{i}/type") != "sub")
                {
                    continue;
                }
                string extRaw = (Str($"track-list/{i}/external-filename") ?? string.Empty).Replace('/', '\\');
                if (string.IsNullOrWhiteSpace(extRaw))
                {
                    continue;
                }
                string extNorm;
                try { extNorm = Path.GetFullPath(extRaw); } catch { extNorm = extRaw; }
                string id = ((int)(Num($"track-list/{i}/id") ?? 0)).ToString(Inv);

                if (string.Equals(extNorm, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    Command("sub-reload", id);
                    Set("sub-visibility", "yes");
                    Set("sid", id);
                    _lastManagedSubtitlePath = normalized;
                    return;
                }
                if (_lastManagedSubtitlePath is not null &&
                    string.Equals(extNorm, _lastManagedSubtitlePath, StringComparison.OrdinalIgnoreCase))
                {
                    oldManagedId = id;
                }
            }

            if (oldManagedId is not null)
            {
                Command("sub-remove", oldManagedId);
            }
            Command("sub-add", subtitlePath, "select");
            Set("sub-visibility", "yes");
            _lastManagedSubtitlePath = normalized;
        }
    }

    public (string? Title, string? Artist, string? Album, string? ArtUri) ReadMeta()
    {
        if (!HasMedia)
        {
            return default;
        }

        string? title = Str("metadata/by-key/title");
        string? artist = Str("metadata/by-key/artist");
        string? album = Str("metadata/by-key/album");
        return (title, artist, album, ReadCoverArt());
    }

    private string? ReadCoverArt()
    {
        if (_artPath is not null)
        {
            return new Uri(_artPath).AbsoluteUri;
        }

        int count = (int)(Num("track-list/count") ?? 0);
        bool hasArt = false;
        for (int i = 0; i < count; i++)
        {
            if (Str($"track-list/{i}/type") == "video" && Str($"track-list/{i}/albumart") == "yes")
            {
                hasArt = true;
                break;
            }
        }

        if (!hasArt)
        {
            return null;
        }

        try
        {
            string path = Path.Combine(Path.GetTempPath(), $"lowbeam_cover_{Environment.ProcessId}_{_generation}.png");
            if (Command("screenshot-to-file", path, "video") >= 0 && File.Exists(path))
            {
                _artPath = path;
                _artFiles.Add(path);
                return new Uri(path).AbsoluteUri;
            }
        }
        catch (IOException)
        {
        }

        return null;
    }

    public (IReadOnlyList<TrackInfo> Tracks, int Current) ReadAudioTracks() => ReadTracks("audio", "aid");

    public (IReadOnlyList<TrackInfo> Tracks, int Current) ReadSubtitleTracks() => ReadTracks("sub", "sid");

    private (IReadOnlyList<TrackInfo> Tracks, int Current) ReadTracks(string type, string selectedProperty)
    {
        if (!HasMedia)
        {
            return ([], -1);
        }

        List<TrackInfo> tracks = [new TrackInfo(-1, "Off")];
        int count = (int)(Num("track-list/count") ?? 0);
        for (int i = 0; i < count; i++)
        {
            if (Str($"track-list/{i}/type") != type)
            {
                continue;
            }

            int id = (int)(Num($"track-list/{i}/id") ?? 0);
            string name = Str($"track-list/{i}/title") ?? string.Empty;
            string lang = Str($"track-list/{i}/lang") ?? string.Empty;
            string label = (name.Length, lang.Length) switch
            {
                (> 0, > 0) => $"{name} ({lang})",
                (> 0, _) => name,
                (_, > 0) => lang,
                _ => $"Track {id}"
            };
            tracks.Add(new TrackInfo(id, label));
        }

        string? selected = Str(selectedProperty);
        int current = int.TryParse(selected, NumberStyles.Integer, Inv, out int parsed) ? parsed : -1;
        return (tracks, current);
    }

    /// <summary>Adds a sound file to the playing video as an extra audio track (does not switch to it).</summary>
    public void AddAudioTrack(string path, string title)
    {
        if (HasMedia)
        {
            Command("audio-add", path, "auto", title);
        }
    }

    /// <summary>Voice and music on or off. Both on plays the original track; otherwise mixes the two stems with
    /// the off one muted (a filter graph, so the video itself is untouched).</summary>
    public void SetStemMix(int voiceTrack, int musicTrack, bool voiceOn, bool musicOn, int originalTrack)
    {
        if (!HasMedia)
        {
            return;
        }

        // Switching aid does not disturb video lavfi-complex (Split Wipe), so both tools work harmoniously.
        if (voiceOn && musicOn)
        {
            Set("aid", originalTrack.ToString(Inv));
            _voiceChannelsChecked = false;
            _voiceSurround = false;
            _lastVoiceChannelCount = 0;
            _voiceChannelDelayUntilMs = Environment.TickCount64 + 350;
            ApplyVoiceBoost();
        }
        else if (voiceOn)
        {
            Set("aid", voiceTrack.ToString(Inv));
            _voiceChannelsChecked = true;
            _voiceSurround = false;
            _lastVoiceChannelCount = 2;
            _voiceChannelDelayUntilMs = 0;
            ApplyVoiceBoost();
        }
        else if (musicOn)
        {
            Set("aid", musicTrack.ToString(Inv));
            _voiceChannelsChecked = true;
            _voiceSurround = false;
            _lastVoiceChannelCount = 2;
            _voiceChannelDelayUntilMs = 0;
            ApplyVoiceBoost();
        }
        else
        {
            Set("aid", "no");
        }
    }

    public void SetAudioTrack(int id)
    {
        if (HasMedia)
        {
            Set("aid", id < 0 ? "no" : id.ToString(Inv));
            _voiceChannelsChecked = false;
            _voiceSurround = false;
            _lastVoiceChannelCount = 0;
            _voiceChannelDelayUntilMs = Environment.TickCount64 + 350;
            ApplyVoiceBoost();
        }
    }

    public void SetSubtitleTrack(int id)
    {
        if (HasMedia)
        {
            Set("sid", id < 0 ? "no" : id.ToString(Inv));
        }
    }

    public bool TakeScreenshot(string pngPath)
    {
        try
        {
            return Command("screenshot-to-file", pngPath, "video") >= 0 && File.Exists(pngPath);
        }
        catch (IOException)
        {
            return false;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _expectedPath = null;
            if (_h != nint.Zero)
            {
                Command("stop");
            }

            _hasMedia = false;
            _failed = _loaded = _started = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CleanupSplitWipeShaderFile();
        DestroyInstance();
        foreach (string file in _artFiles)
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    /// <summary>
    /// While a copy job is using the graphics card, lighten mpv's scalers without clobbering user Look/deband state via apply-profile.
    /// </summary>
    internal void SetLightMode(bool light)
    {
        if (_h == nint.Zero) return;
        if (light)
        {
            Set("scale", "bilinear");
            Set("cscale", "bilinear");
            Set("dscale", "bilinear");
            Set("deband", "no");
        }
        else
        {
            Set("scale", "spline36");
            Set("cscale", "spline36");
            Set("dscale", "mitchell");
            ApplyPictureShaders();
        }
    }

    private static void ApplyUserConfOverrides(nint handle, List<string> problems)
    {
        try
        {
            string confPath = LowbeamPaths.MpvUserConfPath;
            if (!File.Exists(confPath))
            {
                return;
            }
            foreach ((string key, string value) in ParseUserConf(File.ReadAllText(confPath)))
            {
                int rc = mpv_set_option_string(handle, key, value);
                if (rc < 0)
                {
                    problems.Add($"mpv-user.conf {key}={value}: {ErrorText(rc)}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"mpv-user.conf read failed: {ex.Message}");
        }
    }

    internal static IReadOnlyList<(string Key, string Value)> ParseUserConf(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Array.Empty<(string, string)>();
        }
        List<(string, string)> result = [];
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();
            if (key.Length == 0 || val.Length == 0)
            {
                continue;
            }
            if (key.Equals("wid", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("config", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("input-default-bindings", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            result.Add((key, val));
        }
        return result;
    }

    private int Command(params string[] args)
    {
        lock (_gate) { return CommandLocked(args, async: false); }
    }

    private int CommandAsync(params string[] args)
    {
        lock (_gate) { return CommandLocked(args, async: true); }
    }

    private int CommandLocked(string[] args, bool async = false)
    {
        if (_h == nint.Zero)
        {
            return -1;
        }

        nint[] pointers = new nint[args.Length + 1];
        for (int i = 0; i < args.Length; i++)
        {
            pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
        }

        try
        {
            return async ? mpv_command_async(_h, 0, pointers) : mpv_command(_h, pointers);
        }
        finally
        {
            for (int i = 0; i < args.Length; i++)
            {
                Marshal.FreeCoTaskMem(pointers[i]);
            }
        }
    }

    private void Set(string name, string value)
    {
        lock (_gate)
        {
            if (_h != nint.Zero)
            {
                int rc = mpv_set_property_string(_h, name, value);
                if (rc < 0)
                {
                    WriteLog([$"set {name}={value}: {ErrorText(rc)}"]);
                }
            }
        }
    }

    private string? Str(string name)
    {
        lock (_gate)
        {
            if (_h == nint.Zero)
            {
                return null;
            }

            nint p = mpv_get_property_string(_h, name);
            if (p == nint.Zero)
            {
                return null;
            }

            try { return Marshal.PtrToStringUTF8(p); }
            finally { mpv_free(p); }
        }
    }

    private double? Num(string name)
    {
        lock (_gate)
        {
            return _h != nint.Zero && mpv_get_property(_h, name, 5, out double value) >= 0 ? value : null;
        }
    }

    private bool Flag(string name) => Str(name) == "yes";

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectory(string path);

    [DllImport(Dll)] private static extern nint mpv_create();
    [DllImport(Dll)] private static extern int mpv_initialize(nint h);
    [DllImport(Dll)] private static extern int mpv_set_option_string(nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Dll)] private static extern int mpv_set_property_string(nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Dll)] private static extern int mpv_command(nint h, nint[] args);
    [DllImport(Dll)] private static extern int mpv_command_async(nint h, ulong replyUserdata, nint[] args);
    [DllImport(Dll)] private static extern int mpv_get_property(nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out double value);
    [DllImport(Dll)] private static extern nint mpv_get_property_string(nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Dll)] private static extern void mpv_free(nint p);
    [DllImport(Dll)] private static extern void mpv_terminate_destroy(nint h);
    [DllImport(Dll)] private static extern int mpv_request_log_messages(nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string level);
    [DllImport(Dll)] private static extern void mpv_wakeup(nint h);
    [DllImport(Dll)] private static extern nint mpv_error_string(int error);
    [DllImport(Dll)] private static extern nint mpv_wait_event(nint h, double timeout);
    [DllImport(Dll)] private static extern int mpv_observe_property(nint h, ulong replyUserdata, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format);
}
