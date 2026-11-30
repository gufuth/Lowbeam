using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

internal enum TimedTextFormat
{
    SubRip,
    WebVtt
}

internal enum TimedTextAvailability
{
    Ready,
    Missing,
    Changed
}

internal sealed record TimedTextCue(
    int Ordinal,
    long StartMilliseconds,
    long EndMilliseconds,
    string Text)
{
    public string TimeLabel => FormatTime(StartMilliseconds);

    public string DurationLabel => $"{FormatTime(StartMilliseconds)} – {FormatTime(EndMilliseconds)}";

    private static string FormatTime(long milliseconds)
    {
        TimeSpan time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }
}

internal sealed record TimedTextSearchHit(
    TimedTextCue Cue,
    string ContextText)
{
    public string TimeLabel => Cue.TimeLabel;

    public string Text => Cue.Text;

    public long StartMilliseconds => Cue.StartMilliseconds;
}

internal sealed record TimedTextDocument(
    string SourcePath,
    TimedTextFormat Format,
    long SourceLength,
    DateTimeOffset SourceLastWriteTimeUtc,
    IReadOnlyList<TimedTextCue> Cues,
    int IgnoredBlockCount)
{
    public string DisplayName => Path.GetFileName(SourcePath);

    public string FormatLabel => Format == TimedTextFormat.SubRip ? "SRT" : "WEBVTT";

    public TimedTextAvailability Availability
    {
        get
        {
            try
            {
                FileInfo file = new(SourcePath);
                if (!file.Exists)
                {
                    return TimedTextAvailability.Missing;
                }

                return file.Length == SourceLength && file.LastWriteTimeUtc == SourceLastWriteTimeUtc.UtcDateTime
                    ? TimedTextAvailability.Ready
                    : TimedTextAvailability.Changed;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return TimedTextAvailability.Missing;
            }
        }
    }
}

internal static partial class TimedTextService
{
    internal const long MaximumSourceBytes = 16 * 1024 * 1024;
    internal const int MaximumCues = 100_000;
    internal const int MaximumSearchResults = 100;

    [GeneratedRegex(@"^(?<start>\d{1,2}:\d{2}(?::\d{2})?[,.]\d{3})\s+-->\s+(?<end>\d{1,2}:\d{2}(?::\d{2})?[,.]\d{3})(?:\s+.*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex TimingLineRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex MarkupRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    internal static TimedTextDocument Load(string path)
    {
        string fullPath = Path.GetFullPath(path);
        FileInfo file = new(fullPath);
        if (!file.Exists)
        {
            throw new FileNotFoundException("The timed-text file was not found.", fullPath);
        }

        TimedTextFormat format = Path.GetExtension(fullPath).ToLowerInvariant() switch
        {
            ".srt" => TimedTextFormat.SubRip,
            ".vtt" => TimedTextFormat.WebVtt,
            _ => throw new NotSupportedException("Lowbeam transcript search currently supports local SRT and WebVTT files.")
        };
        if (file.Length <= 0 || file.Length > MaximumSourceBytes)
        {
            throw new InvalidDataException($"Timed text must contain 1 byte to {MaximumSourceBytes / 1024 / 1024} MB.");
        }

        string content;
        try
        {
            using StreamReader reader = new(
                fullPath,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: true);
            content = reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            content = File.ReadAllText(fullPath, Encoding.GetEncoding(1252));
        }

        content = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (format == TimedTextFormat.WebVtt &&
            !content.TrimStart('\uFEFF', ' ', '\t', '\n').StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The WebVTT file does not begin with a WEBVTT header.");
        }

        List<TimedTextCue> cues = [];
        int ignoredBlocks = 0;
        foreach (string block in SplitBlocks(content))
        {
            if (format == TimedTextFormat.WebVtt && IsWebVttMetadataBlock(block))
            {
                continue;
            }

            if (!TryParseBlock(block, cues.Count + 1, out TimedTextCue? cue) || cue is null)
            {
                ignoredBlocks++;
                continue;
            }

            cues.Add(cue);
            if (cues.Count > MaximumCues)
            {
                throw new InvalidDataException($"Timed text contains more than {MaximumCues:N0} cues.");
            }
        }

        if (cues.Count == 0)
        {
            throw new InvalidDataException("No valid timed-text cues were found.");
        }

        TimedTextCue[] ordered = cues
            .OrderBy(cue => cue.StartMilliseconds)
            .ThenBy(cue => cue.EndMilliseconds)
            .Select((cue, index) => cue with { Ordinal = index + 1 })
            .ToArray();
        return new TimedTextDocument(
            fullPath,
            format,
            file.Length,
            file.LastWriteTimeUtc,
            ordered,
            ignoredBlocks);
    }

    internal static TimedTextDocument ParseSubRipText(string text)
    {
        string normalized = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        List<TimedTextCue> cues = [];
        int ignoredBlocks = 0;
        foreach (string block in SplitBlocks(normalized))
        {
            if (!TryParseBlock(block, cues.Count + 1, out TimedTextCue? cue) || cue is null)
            {
                ignoredBlocks++;
                continue;
            }
            cues.Add(cue);
        }

        TimedTextCue[] ordered = cues
            .OrderBy(c => c.StartMilliseconds)
            .ThenBy(c => c.EndMilliseconds)
            .Select((c, i) => c with { Ordinal = i + 1 })
            .ToArray();
        return new TimedTextDocument(
            string.Empty,
            TimedTextFormat.SubRip,
            normalized.Length,
            DateTimeOffset.UtcNow,
            ordered,
            ignoredBlocks);
    }

    internal static IReadOnlyList<TimedTextSearchHit> Search(
        TimedTextDocument document,
        string? query,
        int maximumResults = MaximumSearchResults)
    {
        if (maximumResults <= 0 || maximumResults > MaximumSearchResults)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumResults),
                $"Search result limits must be between 1 and {MaximumSearchResults}.");
        }

        string normalizedQuery = query?.Trim() ?? string.Empty;
        if (normalizedQuery.Length > 120)
        {
            throw new ArgumentException("Transcript searches are limited to 120 characters.", nameof(query));
        }

        IEnumerable<TimedTextCue> candidates = document.Cues;
        if (normalizedQuery.Length > 0)
        {
            candidates = candidates.Where(cue =>
                cue.Text.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase));
        }

        Dictionary<int, int> indexes = document.Cues
            .Select((cue, index) => (cue.Ordinal, index))
            .ToDictionary(entry => entry.Ordinal, entry => entry.index);
        return candidates
            .Take(maximumResults)
            .Select(cue =>
            {
                int index = indexes[cue.Ordinal];
                List<string> context = [];
                if (index > 0)
                {
                    context.Add(document.Cues[index - 1].Text);
                }
                if (index + 1 < document.Cues.Count)
                {
                    context.Add(document.Cues[index + 1].Text);
                }

                return new TimedTextSearchHit(cue, string.Join("  ·  ", context));
            })
            .ToArray();
    }

    internal static void WriteSubRip(string path, IReadOnlyList<TimedTextCue> cues)
    {
        if (cues.Count == 0)
        {
            throw new ArgumentException("At least one timed-text cue is required.", nameof(cues));
        }
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? string.Empty);
        StringBuilder builder = new();
        for (int index = 0; index < cues.Count; index++)
        {
            TimedTextCue cue = cues[index];
            if (cue.StartMilliseconds < 0 || cue.EndMilliseconds <= cue.StartMilliseconds || string.IsNullOrWhiteSpace(cue.Text))
            {
                throw new InvalidDataException("Timed-text cues must have valid timing and visible text.");
            }
            builder.Append(index + 1).AppendLine();
            builder.Append(FormatSubRipTimestamp(cue.StartMilliseconds))
                .Append(" --> ")
                .Append(FormatSubRipTimestamp(cue.EndMilliseconds))
                .AppendLine();
            builder.AppendLine(cue.Text.Trim());
            builder.AppendLine();
        }
        File.WriteAllText(fullPath, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string FormatSubRipTimestamp(long milliseconds)
    {
        TimeSpan time = TimeSpan.FromMilliseconds(milliseconds);
        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00},{time.Milliseconds:000}";
    }

    private static IEnumerable<string> SplitBlocks(string content) =>
        Regex.Split(content.Trim(), @"\n[\t ]*\n", RegexOptions.CultureInvariant)
            .Where(block => !string.IsNullOrWhiteSpace(block));

    private static bool IsWebVttMetadataBlock(string block)
    {
        string firstLine = block.Split('\n', 2)[0].TrimStart('\uFEFF').Trim();
        return firstLine.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
            firstLine.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase) ||
            firstLine.Equals("STYLE", StringComparison.OrdinalIgnoreCase) ||
            firstLine.Equals("REGION", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseBlock(string block, int ordinal, out TimedTextCue? cue)
    {
        cue = null;
        string[] lines = block.Split('\n')
            .Select(line => line.TrimEnd())
            .Where(line => line.Length > 0)
            .ToArray();
        int timingIndex = Array.FindIndex(lines, line => TimingLineRegex().IsMatch(line.Trim()));
        if (timingIndex < 0 || timingIndex + 1 >= lines.Length)
        {
            return false;
        }

        Match timing = TimingLineRegex().Match(lines[timingIndex].Trim());
        if (!TryParseTimestamp(timing.Groups["start"].Value, out long start) ||
            !TryParseTimestamp(timing.Groups["end"].Value, out long end) ||
            start < 0 || end <= start)
        {
            return false;
        }

        string text = NormalizeText(string.Join(" ", lines.Skip(timingIndex + 1)));
        if (text.Length == 0)
        {
            return false;
        }

        cue = new TimedTextCue(ordinal, start, end, text);
        return true;
    }

    private static bool TryParseTimestamp(string value, out long milliseconds)
    {
        milliseconds = 0;
        string normalized = value.Replace(',', '.');
        string[] parts = normalized.Split(':');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        int hours = 0;
        int minuteIndex = 0;
        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[0], out hours))
            {
                return false;
            }

            minuteIndex = 1;
        }

        string[] secondsParts = parts[^1].Split('.');
        if (secondsParts.Length != 2 || secondsParts[1].Length != 3 ||
            !int.TryParse(parts[minuteIndex], out int minutes) ||
            !int.TryParse(secondsParts[0], out int seconds) ||
            !int.TryParse(secondsParts[1], out int fraction) ||
            minutes is < 0 or > 59 || seconds is < 0 or > 59 || hours < 0)
        {
            return false;
        }

        try
        {
            milliseconds = checked((((long)hours * 60 + minutes) * 60 + seconds) * 1000 + fraction);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static string NormalizeText(string value)
    {
        string decoded = WebUtility.HtmlDecode(MarkupRegex().Replace(value, " "));
        return WhitespaceRegex().Replace(decoded, " ").Trim();
    }
}
