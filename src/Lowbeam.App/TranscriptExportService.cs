using System.IO;
using System.Text;
using System.Text.Json;

namespace Lowbeam.App;

internal static class TranscriptExportService
{
    internal static string Format(
        TimedTextDocument document,
        string extension,
        string mediaTitle,
        IReadOnlyList<SpeakerSegment>? speakers = null,
        string? summaryText = null)
    {
        string ext = extension.Trim().ToLowerInvariant();
        if (!ext.StartsWith('.'))
        {
            ext = "." + ext;
        }

        return ext switch
        {
            ".srt" => FormatSrt(document, speakers),
            ".md" => FormatMarkdown(document, mediaTitle, speakers, summaryText),
            ".json" => FormatJson(document, mediaTitle, speakers, summaryText),
            _ => FormatPlainText(document, mediaTitle, speakers)
        };
    }

    internal static void ExportToFile(
        string targetPath,
        TimedTextDocument document,
        string mediaTitle,
        IReadOnlyList<SpeakerSegment>? speakers = null,
        string? summaryText = null)
    {
        string ext = Path.GetExtension(targetPath);
        string content = Format(document, ext, mediaTitle, speakers, summaryText);
        string dir = Path.GetDirectoryName(targetPath) ?? string.Empty;
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string temp = targetPath + ".tmp";
        File.WriteAllText(temp, content, Encoding.UTF8);
        File.Move(temp, targetPath, overwrite: true);
    }

    private static string ResolveTextWithSpeaker(TimedTextCue cue, IReadOnlyList<SpeakerSegment>? speakers)
    {
        string body = cue.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        string? spk = SpeakerDiarizationService.ResolveSpeakerForCue(speakers, cue.StartMilliseconds, cue.EndMilliseconds);
        return string.IsNullOrWhiteSpace(spk) ? body : $"[{spk}] {body}";
    }

    private static string FormatPlainText(TimedTextDocument doc, string mediaTitle, IReadOnlyList<SpeakerSegment>? speakers)
    {
        StringBuilder sb = new();
        sb.AppendLine($"Transcript: {mediaTitle}");
        sb.AppendLine(new string('=', Math.Min(60, mediaTitle.Length + 12)));
        sb.AppendLine();
        foreach (TimedTextCue cue in doc.Cues)
        {
            string ts = FormatShortTime(cue.StartMilliseconds);
            sb.AppendLine($"[{ts}] {ResolveTextWithSpeaker(cue, speakers)}");
        }
        return sb.ToString();
    }

    private static string FormatSrt(TimedTextDocument doc, IReadOnlyList<SpeakerSegment>? speakers)
    {
        StringBuilder sb = new();
        for (int i = 0; i < doc.Cues.Count; i++)
        {
            TimedTextCue cue = doc.Cues[i];
            sb.AppendLine((i + 1).ToString());
            sb.AppendLine($"{FormatSrtTime(cue.StartMilliseconds)} --> {FormatSrtTime(cue.EndMilliseconds)}");
            sb.AppendLine(ResolveTextWithSpeaker(cue, speakers));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string FormatMarkdown(
        TimedTextDocument doc,
        string mediaTitle,
        IReadOnlyList<SpeakerSegment>? speakers,
        string? summaryText)
    {
        StringBuilder sb = new();
        sb.AppendLine($"# Transcript: {mediaTitle}");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(summaryText))
        {
            sb.AppendLine("## Summary");
            sb.AppendLine();
            sb.AppendLine(summaryText.Trim());
            sb.AppendLine();
            sb.AppendLine("## Full Transcript");
            sb.AppendLine();
        }
        foreach (TimedTextCue cue in doc.Cues)
        {
            string ts = FormatShortTime(cue.StartMilliseconds);
            sb.AppendLine($"- **`{ts}`** {ResolveTextWithSpeaker(cue, speakers)}");
        }
        return sb.ToString();
    }

    private static string FormatJson(
        TimedTextDocument doc,
        string mediaTitle,
        IReadOnlyList<SpeakerSegment>? speakers,
        string? summaryText)
    {
        var payload = new
        {
            title = mediaTitle,
            summary = string.IsNullOrWhiteSpace(summaryText) ? null : summaryText.Trim(),
            cues = doc.Cues.Select(c => new
            {
                start_ms = c.StartMilliseconds,
                end_ms = c.EndMilliseconds,
                speaker = SpeakerDiarizationService.ResolveSpeakerForCue(speakers, c.StartMilliseconds, c.EndMilliseconds),
                text = c.Text.Replace('\r', ' ').Replace('\n', ' ').Trim()
            })
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string FormatShortTime(long ms)
    {
        TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}"
            : $"{t.Minutes:D2}:{t.Seconds:D2}";
    }

    private static string FormatSrtTime(long ms)
    {
        TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{(int)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2},{t.Milliseconds:D3}";
    }
}
