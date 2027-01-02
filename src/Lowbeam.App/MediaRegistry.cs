using System.IO;

namespace Lowbeam.App;

internal static class MediaRegistry
{
    internal static readonly string[] VideoExtensions =
    [
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v", ".wmv", ".flv", ".mpg", ".mpeg", ".ts", ".m2ts", ".3gp",
        ".mts", ".vob", ".ogv", ".mxf", ".3g2", ".asf", ".wtv", ".f4v", ".divx", ".dvr-ms"
    ];

    internal static readonly string[] AudioExtensions =
    [
        ".mp3", ".flac", ".m4a", ".wav", ".ogg", ".opus", ".aac", ".wma", ".mka", ".aiff", ".ape",
        ".alac", ".ac3", ".eac3", ".dts", ".wv", ".m4b", ".caf", ".amr", ".aif", ".oga",
        ".aifc", ".m4r", ".dsf", ".dff", ".mp2"
    ];

    internal static readonly string[] ImageExtensions =
    [
        ".jpg", ".jpeg", ".png", ".webp", ".avif", ".heic", ".heif", ".bmp", ".gif", ".tif", ".tiff",
        ".jxl", ".jfif", ".ico", ".dng", ".cr2", ".cr3", ".nef", ".arw", ".raf", ".orf", ".rw2", ".tga", ".apng"
    ];

    internal static readonly IReadOnlyList<string> PlaybackExtensions =
        VideoExtensions.Concat(AudioExtensions).ToArray();

    internal static readonly HashSet<string> VideoExtensionSet = new(VideoExtensions, StringComparer.OrdinalIgnoreCase);
    internal static readonly HashSet<string> AudioExtensionSet = new(AudioExtensions, StringComparer.OrdinalIgnoreCase);
    internal static readonly HashSet<string> ImageExtensionSet = new(ImageExtensions, StringComparer.OrdinalIgnoreCase);

    internal static readonly HashSet<string> PlaybackExtensionSet = new(
        PlaybackExtensions,
        StringComparer.OrdinalIgnoreCase);

    internal static readonly HashSet<string> AllSupportedExtensions = new(
        VideoExtensions.Concat(AudioExtensions).Concat(ImageExtensions),
        StringComparer.OrdinalIgnoreCase);

    internal static bool IsSupported(string? path) =>
        !string.IsNullOrWhiteSpace(path) && AllSupportedExtensions.Contains(Path.GetExtension(path));

    internal static bool IsVideo(string? path) =>
        !string.IsNullOrWhiteSpace(path) && VideoExtensionSet.Contains(Path.GetExtension(path));

    internal static bool IsAudio(string? path) =>
        !string.IsNullOrWhiteSpace(path) && AudioExtensionSet.Contains(Path.GetExtension(path));

    internal static bool IsImage(string? path) =>
        !string.IsNullOrWhiteSpace(path) && ImageExtensionSet.Contains(Path.GetExtension(path));

    internal static string BuildOpenFileDialogFilter()
    {
        string all = string.Join(';', AllSupportedExtensions.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).Select(e => "*" + e));
        string video = string.Join(';', VideoExtensions.Select(e => "*" + e));
        string audio = string.Join(';', AudioExtensions.Select(e => "*" + e));
        string image = string.Join(';', ImageExtensions.Select(e => "*" + e));
        return $"All supported media|{all}|Video files|{video}|Audio files|{audio}|Image files|{image}|All files|*.*";
    }

    private static readonly HashSet<string> SubtitleExtensionSet = new(
        [".srt", ".vtt", ".ass", ".ssa", ".lrc", ".sub", ".ttml", ".idx", ".smi"],
        StringComparer.OrdinalIgnoreCase);

    internal static bool IsSubtitle(string? path) =>
        !string.IsNullOrWhiteSpace(path) && SubtitleExtensionSet.Contains(Path.GetExtension(path));

    internal static bool HasAnySupportedDrop(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (Directory.Exists(path))
            {
                return true;
            }
            if (File.Exists(path) && (IsSupported(path) || IsSubtitle(path)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Fast non-blocking check for DragEnter / DragOver: accepts any supported file extension or
    /// any existing directory without recursively walking disk trees on the UI thread.
    /// </summary>
    internal static bool HasAnyFastDropCandidate(IEnumerable<string> paths)
    {
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            if (IsSupported(raw) || Directory.Exists(raw))
            {
                return true;
            }
        }
        return false;
    }

    internal static IReadOnlyList<string> ExpandDroppedPaths(IEnumerable<string> paths, int maxItems = 5000)
    {
        List<string> results = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        void AddIfSupported(string file)
        {
            if (results.Count >= maxItems || !IsSupported(file))
            {
                return;
            }
            string full = Path.GetFullPath(file);
            if (seen.Add(full))
            {
                results.Add(full);
            }
        }

        foreach (string raw in paths)
        {
            if (results.Count >= maxItems || string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            if (File.Exists(raw))
            {
                AddIfSupported(raw);
            }
            else if (Directory.Exists(raw))
            {
                ExpandDirectory(raw, AddIfSupported, () => results.Count >= maxItems);
            }
        }

        return results;
    }

    private static void ExpandDirectory(string root, Action<string> onFile, Func<bool> shouldStop)
    {
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.Count > 0 && !shouldStop())
        {
            string dir = pending.Pop();
            try
            {
                foreach (string file in Directory.GetFiles(dir).OrderBy(f => f, MediaFolderNavigator.NaturalPathComparer))
                {
                    if (shouldStop()) break;
                    onFile(file);
                }
                foreach (string sub in Directory.GetDirectories(dir).OrderByDescending(d => d, MediaFolderNavigator.NaturalPathComparer))
                {
                    pending.Push(sub);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }
        }
    }
}
