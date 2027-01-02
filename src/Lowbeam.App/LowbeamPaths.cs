using System.IO;

namespace Lowbeam.App;

internal static class LowbeamPaths
{
    internal static string AppDataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam");

    internal static string ToolsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Desktop",
        "PROJECT ZERO",
        "tools");

    internal static string RepoRoot
    {
        get
        {
            string? dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "Lowbeam.slnx")))
                {
                    return dir;
                }
                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            string marker = Path.Combine(AppContext.BaseDirectory, "lowbeam-repo-root.txt");
            if (File.Exists(marker))
            {
                string configured = File.ReadAllText(marker).Trim();
                if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
                {
                    return configured;
                }
            }
            return AppContext.BaseDirectory;
        }
    }

    internal static string PythonScriptsDir
    {
        get
        {
            string local = Path.Combine(AppContext.BaseDirectory, "python");
            return Directory.Exists(local) ? local : Path.Combine(RepoRoot, "python");
        }
    }

    internal static string VisionPython
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable("LOWBEAM_VISION_PYTHON");
            if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            {
                return overridePath;
            }
            return Path.Combine(RepoRoot, ".venv-vision", "Scripts", "python.exe");
        }
    }

    internal static string AudioPython
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable("LOWBEAM_AUDIO_PYTHON");
            if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            {
                return overridePath;
            }
            return Path.Combine(RepoRoot, ".venv-audio", "Scripts", "python.exe");
        }
    }

    internal static string QwenPython
    {
        get
        {
            string? overridePath = Environment.GetEnvironmentVariable("LOWBEAM_QWEN_PYTHON");
            if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            {
                return overridePath;
            }
            return Path.Combine(RepoRoot, ".venv-qwen", "Scripts", "python.exe");
        }
    }

    internal static string AudioSeparateScript => Path.Combine(PythonScriptsDir, "audio_separate.py");

    internal static string CedTaggerScript => Path.Combine(PythonScriptsDir, "ced_tagger.py");

    internal static string DarkIrFastScript => Path.Combine(PythonScriptsDir, "darkir_fast.py");

    internal static string BiRefNetScript => Path.Combine(PythonScriptsDir, "birefnet_cutout.py");

    internal static string LamaInpaintScript => Path.Combine(PythonScriptsDir, "lama_inpaint.py");

    internal static string SeedVr2Script => Path.Combine(PythonScriptsDir, "seedvr2_rescue.py");

    internal static string SpandrelUpscaleScript => Path.Combine(PythonScriptsDir, "spandrel_upscale.py");

    internal static string FastDvdNetScript => Path.Combine(PythonScriptsDir, "fastdvdnet_denoise.py");

    internal static string RawDecodeScript => Path.Combine(PythonScriptsDir, "raw_decode.py");

    internal static string RestormerScript => Path.Combine(PythonScriptsDir, "restormer.py");

    internal static string DdColorScript => Path.Combine(PythonScriptsDir, "ddcolor.py");

    internal static string PulseUpscaleScript => Path.Combine(PythonScriptsDir, "pulse_upscale.py");

    internal static string KandinskySrScript => Path.Combine(PythonScriptsDir, "kandinsky_sr.py");

    internal static string MpvUserConfPath => Path.Combine(AppDataRoot, "mpv-user.conf");

    internal static string ProPainterScript => Path.Combine(PythonScriptsDir, "propainter_erase.py");

    internal static string Sam2TrackScript => Path.Combine(PythonScriptsDir, "sam2_track.py");

    internal static string Siglip2Script => Path.Combine(PythonScriptsDir, "siglip2_scene_search.py");

    internal static string ResembleScript => Path.Combine(PythonScriptsDir, "resemble_voice.py");

    internal static string RifeV426Script => Path.Combine(PythonScriptsDir, "rife_v426.py");

    internal static string ParakeetAsrScript => Path.Combine(PythonScriptsDir, "parakeet_asr.py");

    internal static string WhisperBilingualScript => Path.Combine(PythonScriptsDir, "whisper_bilingual.py");

    internal static string SpeechPrepScript => Path.Combine(PythonScriptsDir, "_speech_prep.py");

    internal static string Qwen3AsrScript => Path.Combine(PythonScriptsDir, "qwen3_asr.py");

    internal static string GeminiTranscribeScript => Path.Combine(PythonScriptsDir, "gemini_transcribe.py");

    internal static string MossFormerScript => Path.Combine(PythonScriptsDir, "mossformer_rescue.py");

    internal static string LavaSrScript => Path.Combine(PythonScriptsDir, "lavasr_rescue.py");

    internal static string SamAudioEraseScript => Path.Combine(PythonScriptsDir, "sam_audio_erase.py");

    internal static string CodeFormerVideoScript => Path.Combine(PythonScriptsDir, "codeformer_video.py");

    internal static string Sam2FxScript => Path.Combine(PythonScriptsDir, "sam2_fx.py");

    internal static string MatAnyoneCutoutScript => Path.Combine(PythonScriptsDir, "matanyone_cutout.py");

    internal static string DepthBokehScript => Path.Combine(PythonScriptsDir, "depth_bokeh.py");

    internal static string VoiceDubSwapScript => Path.Combine(PythonScriptsDir, "voice_dub_swap.py");

    internal static string PhotoPromptEditScript => Path.Combine(PythonScriptsDir, "photo_prompt_edit.py");

    internal static string VadSilenceScript => Path.Combine(PythonScriptsDir, "vad_silence.py");

    internal static string PmrfFacesScript => Path.Combine(PythonScriptsDir, "pmrf_faces.py");

    internal static string OcrFrameScript => Path.Combine(PythonScriptsDir, "ocr_frame.py");

    internal static string DiarizeScript => Path.Combine(PythonScriptsDir, "diarize_speakers.py");

    internal static string TransNetV2Script => Path.Combine(PythonScriptsDir, "transnetv2_shots.py");

    internal static string VmafShrinkScript => Path.Combine(PythonScriptsDir, "vmaf_shrink.py");

    internal static string StemFissionScript => Path.Combine(PythonScriptsDir, "stem_fission_run.py");

    internal static string PhotoGeometryScript => Path.Combine(PythonScriptsDir, "photo_geometry.py");

    internal static string PhotoDedupeScript => Path.Combine(PythonScriptsDir, "photo_dedupe.py");

    internal static string AlassExe
    {
        get
        {
            string beside = Path.Combine(AppContext.BaseDirectory, "tools", "alass", "alass-cli.exe");
            if (File.Exists(beside)) return beside;
            return Path.Combine(RepoRoot, "tools", "alass", "alass-cli.exe");
        }
    }

    internal static string WhisperCppDirectory
    {
        get
        {
            string local = Path.Combine(AppDataRoot, "Components", "WhisperCpp");
            if (File.Exists(Path.Combine(local, "whisper-cli.exe")))
            {
                return local;
            }
            string legacyReadOnly = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PotPlayerStudio",
                "Components",
                "WhisperCpp");
            return Directory.Exists(legacyReadOnly) ? legacyReadOnly : local;
        }
    }
}
