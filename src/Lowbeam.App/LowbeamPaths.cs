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
            return AppContext.BaseDirectory;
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

    internal static string AudioSeparateScript => Path.Combine(RepoRoot, "python", "audio_separate.py");

    internal static string CedTaggerScript => Path.Combine(RepoRoot, "python", "ced_tagger.py");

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
