using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lowbeam.App;

internal readonly record struct LockedTranscriptState(
    bool Exists,
    bool UseLocked,
    string SrtPath,
    string Label);

internal static class LockedTranscriptStore
{
    private sealed record LockedTranscriptMeta(
        bool UseLocked,
        string Label,
        DateTimeOffset LockedAt);

    internal static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "Transcription",
        "Locked");

    private static string MediaKey(string mediaPath)
    {
        FileInfo info = new(mediaPath);
        string identity = info.Exists
            ? $"{info.FullName.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}"
            : Path.GetFullPath(mediaPath).ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16].ToLowerInvariant();
    }

    private static (string SrtPath, string MetaPath) PathsFor(string mediaPath, string? root = null)
    {
        string dir = root ?? DefaultRoot;
        string key = MediaKey(mediaPath);
        return (Path.Combine(dir, $"{key}.srt"), Path.Combine(dir, $"{key}.json"));
    }

    internal static LockedTranscriptState TryGetState(string mediaPath, string? root = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return default;
        }
        (string srtPath, string metaPath) = PathsFor(mediaPath, root);
        if (!File.Exists(srtPath) || new FileInfo(srtPath).Length == 0)
        {
            return default;
        }

        bool useLocked = true;
        string label = "Locked subtitles";
        if (File.Exists(metaPath))
        {
            try
            {
                LockedTranscriptMeta? meta = JsonSerializer.Deserialize<LockedTranscriptMeta>(File.ReadAllText(metaPath));
                if (meta is not null)
                {
                    useLocked = meta.UseLocked;
                    if (!string.IsNullOrWhiteSpace(meta.Label))
                    {
                        label = meta.Label;
                    }
                }
            }
            catch (JsonException) { }
            catch (IOException) { }
        }

        return new LockedTranscriptState(true, useLocked, srtPath, label);
    }

    internal static LockedTranscriptState Lock(string mediaPath, string sourceSrtPath, string label, string? root = null)
    {
        if (!File.Exists(sourceSrtPath))
        {
            throw new FileNotFoundException("No active subtitle file found to lock.", sourceSrtPath);
        }

        TimedTextDocument doc = TimedTextService.Load(sourceSrtPath);
        (string srtPath, string metaPath) = PathsFor(mediaPath, root);
        Directory.CreateDirectory(Path.GetDirectoryName(srtPath)!);

        string srtTmp = srtPath + ".tmp";
        if (doc.Format == TimedTextFormat.SubRip)
        {
            File.Copy(sourceSrtPath, srtTmp, overwrite: true);
        }
        else
        {
            string converted = LocalLlmTranslationService.BuildSrt(doc.Cues);
            File.WriteAllText(srtTmp, converted, new UTF8Encoding(false));
        }
        File.Move(srtTmp, srtPath, overwrite: true);

        LockedTranscriptMeta meta = new(
            UseLocked: true,
            Label: string.IsNullOrWhiteSpace(label) ? "Locked subtitles" : label,
            LockedAt: DateTimeOffset.UtcNow);
        DurableFile.WriteAllText(metaPath, JsonSerializer.Serialize(meta));
        return new LockedTranscriptState(true, true, srtPath, meta.Label);
    }

    internal static LockedTranscriptState SetUseLocked(string mediaPath, bool useLocked, string? root = null)
    {
        LockedTranscriptState current = TryGetState(mediaPath, root);
        if (!current.Exists)
        {
            return current;
        }

        (_, string metaPath) = PathsFor(mediaPath, root);
        LockedTranscriptMeta meta = new(useLocked, current.Label, DateTimeOffset.UtcNow);
        DurableFile.WriteAllText(metaPath, JsonSerializer.Serialize(meta));
        return current with { UseLocked = useLocked };
    }

    internal static void Unlock(string mediaPath, string? root = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return;
        }
        (string srtPath, string metaPath) = PathsFor(mediaPath, root);
        try { if (File.Exists(srtPath)) File.Delete(srtPath); } catch (IOException) { }
        try { if (File.Exists(metaPath)) File.Delete(metaPath); } catch (IOException) { }
    }
}
