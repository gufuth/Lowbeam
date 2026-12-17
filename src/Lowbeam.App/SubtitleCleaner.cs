using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

/// <summary>
/// Tidies whisper output before it is shown: drops the famous made-up credit lines Whisper writes over
/// music and silence, collapses a line repeated back to back, and stops one line sitting on screen for
/// minutes just because the next speech was far away. Measured 15 Nov: a 15-minute French scene had
/// captions lasting 72 s, 207 s and 271 s for a single short sentence.
/// </summary>
internal static partial class SubtitleCleaner
{
    private static readonly Regex TimeLine = TimeLineRegex();
    private static readonly Regex Invented = InventedRegex();

    internal static string Clean(string srt)
    {
        if (string.IsNullOrWhiteSpace(srt))
        {
            return srt;
        }

        List<(double Start, double End, string Text)> cues = ParseCues(srt);

        if (cues.Count == 0)
        {
            return srt;
        }

        cues = RegroupWords(cues);

        List<(double Start, double End, string Text)> kept = [];
        foreach ((double start, double end, string text) in cues)
        {
            string flat = Normalize(text);
            if (flat.Length == 0)
            {
                continue;
            }

            // Sound tags such as [Music] are real captions; only judge spoken text.
            bool isTag = text.StartsWith('[') || text.StartsWith('(') || text.StartsWith('♪');
            if (!isTag && ((flat.Length < 90 && Invented.IsMatch(text)) || IsRepetitionLoop(text)))
            {
                continue;
            }

            if (kept.Count > 0 && Normalize(kept[^1].Text) == flat && start - kept[^1].End < 6.0)
            {
                // Same words again straight away: one line, shown a little longer.
                kept[^1] = (kept[^1].Start, Math.Max(kept[^1].End, end), kept[^1].Text);
                continue;
            }

            kept.Add((start, end, text));
        }

        if (kept.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder output = new();
        for (int i = 0; i < kept.Count; i++)
        {
            (double start, double end, string text) = kept[i];
            double reading = Math.Clamp(1.8 + (text.Length / 10.0), 2.5, 11.0);
            if (!text.StartsWith('['))
            {
                end = Math.Min(end, start + reading);
            }

            if (i + 1 < kept.Count)
            {
                end = Math.Min(end, Math.Max(start + 0.3, kept[i + 1].Start));
            }

            if (end <= start)
            {
                end = start + 0.5;
            }

            output.Append(i + 1).Append('\n')
                .Append(Stamp(start)).Append(" --> ").Append(Stamp(end)).Append('\n')
                .Append(text).Append("\n\n");
        }

        return output.ToString();
    }

    private static List<(double Start, double End, string Text)> ParseCues(string srt)
    {
        List<(double Start, double End, string Text)> cues = [];
        foreach (string block in Regex.Split(srt.Replace("\r\n", "\n").Trim(), "\n\n+"))
        {
            string[] lines = block.Split('\n');
            int timeIndex = Array.FindIndex(lines, l => TimeLine.IsMatch(l));
            if (timeIndex < 0)
            {
                continue;
            }

            Match m = TimeLine.Match(lines[timeIndex]);
            string text = string.Join(' ', lines.Skip(timeIndex + 1).Select(l => l.Trim()).Where(l => l.Length > 0));
            cues.Add((ToSeconds(m, 1), ToSeconds(m, 5), text));
        }

        return cues;
    }

    /// <summary>Joins separately transcribed pieces (each timed from its own zero) into one SRT on the film's clock.</summary>
    internal static string Join(IEnumerable<(string Srt, double OffsetSeconds)> parts)
    {
        List<(double Start, double End, string Text)> all = [];
        foreach ((string srt, double offset) in parts)
        {
            if (string.IsNullOrWhiteSpace(srt))
            {
                continue;
            }

            foreach ((double start, double end, string text) in ParseCues(srt))
            {
                all.Add((start + offset, end + offset, text));
            }
        }

        all.Sort((a, b) => a.Start.CompareTo(b.Start));
        List<(double Start, double End, string Text)> deduped = new(all.Count);
        foreach ((double start, double end, string text) in all)
        {
            string norm = Normalize(text);
            if (deduped.Count > 0 && norm.Length > 0)
            {
                (double pStart, double pEnd, string pText) = deduped[^1];
                string pNorm = Normalize(pText);
                if (Math.Abs(start - pStart) <= 1.5 &&
                    (norm == pNorm || (norm.Length >= 8 && pNorm.Length >= 8 && (norm.Contains(pNorm, StringComparison.Ordinal) || pNorm.Contains(norm, StringComparison.Ordinal)))))
                {
                    if (text.Length > pText.Length)
                    {
                        deduped[^1] = (pStart, Math.Max(pEnd, end), text);
                    }
                    continue;
                }
            }
            deduped.Add((start, end, text));
        }

        StringBuilder output = new();
        for (int i = 0; i < deduped.Count; i++)
        {
            (double start, double end, string text) = deduped[i];
            if (i + 1 < deduped.Count)
            {
                end = Math.Min(end, Math.Max(start + 0.3, deduped[i + 1].Start));
            }

            output.Append(i + 1).Append('\n')
                .Append(Stamp(start)).Append(" --> ").Append(Stamp(end)).Append('\n')
                .Append(text).Append("\n\n");
        }

        return output.ToString();
    }

    private static bool IsRepetitionLoop(string text)
    {
        string[] words = text
            .Split([' ', '\t', '\r', '\n', ',', '.', '!', '?'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.ToLowerInvariant())
            .Where(w => w.Length > 0)
            .ToArray();
        if (words.Length < 3)
        {
            return false;
        }
        int run = 1;
        for (int i = 1; i < words.Length; i++)
        {
            if (string.Equals(words[i], words[i - 1], StringComparison.Ordinal))
            {
                run++;
                if (run >= 5)
                {
                    return true;
                }
            }
            else
            {
                run = 1;
            }
        }
        return false;
    }

    // whisper is asked for one cue per word (the only timing that stays honest when speech detection
    // stitches pieces together). Rebuild readable captions from those words: break on a pause, on a
    // sentence end, or when the line gets long. Already-phrase-level input is left alone.
    private static List<(double Start, double End, string Text)> RegroupWords(
        List<(double Start, double End, string Text)> cues)
    {
        if (cues.Count < 8 ||
            cues.Average(c => c.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length) > 1.25 ||
            cues.Average(c => Math.Max(0, c.End - c.Start)) > 0.45)
        {
            return cues;
        }

        List<(double Start, double End, string Text)> result = [];
        StringBuilder line = new();
        double lineStart = 0;
        double lineEnd = 0;
        foreach ((double start, double end, string raw) in cues)
        {
            string word = raw.Trim();
            if (word.Length == 0)
            {
                continue;
            }

            // A word's own end often stretches over the silence after it; trust only its start.
            double wordEnd = Math.Min(end, start + Math.Max(0.35, (0.07 * word.Length) + 0.15));
            if (line.Length > 0)
            {
                char last = line[^1];
                bool sentenceEnd = last is '.' or '?' or '!' && line.Length >= 14;
                bool pause = start - lineEnd > 0.9;
                bool tooLong = line.Length + 1 + word.Length > 42 || start - lineStart > 6.5;
                if (sentenceEnd || pause || tooLong)
                {
                    result.Add((lineStart, lineEnd + 0.2, line.ToString()));
                    line.Clear();
                }
            }

            if (line.Length == 0)
            {
                lineStart = start;
            }
            else
            {
                line.Append(' ');
            }

            line.Append(word);
            lineEnd = Math.Max(lineEnd, wordEnd);
            if (line.Length == word.Length)
            {
                lineEnd = wordEnd;
            }
        }

        if (line.Length > 0)
        {
            result.Add((lineStart, lineEnd + 0.2, line.ToString()));
        }

        return result.Count == 0 ? cues : result;
    }

    private static string Normalize(string text)
    {
        StringBuilder b = new();
        foreach (char c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                b.Append(c);
            }
        }
        return b.ToString();
    }

    private static double ToSeconds(Match m, int first)
    {
        return (int.Parse(m.Groups[first].Value, CultureInfo.InvariantCulture) * 3600)
            + (int.Parse(m.Groups[first + 1].Value, CultureInfo.InvariantCulture) * 60)
            + int.Parse(m.Groups[first + 2].Value, CultureInfo.InvariantCulture)
            + (int.Parse(m.Groups[first + 3].Value.PadRight(3, '0')[..3], CultureInfo.InvariantCulture) / 1000.0);
    }

    private static string Stamp(double seconds)
    {
        int ms = (int)Math.Round(seconds * 1000);
        return string.Create(CultureInfo.InvariantCulture, $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}");
    }

    [GeneratedRegex(@"(\d+):(\d+):(\d+)[,.](\d+)\s*-->\s*(\d+):(\d+):(\d+)[,.](\d+)")]
    private static partial Regex TimeLineRegex();

    // Credit and sign-off lines Whisper learned from subtitle files and writes over music or silence.
    [GeneratedRegex(
        @"sous-?titr|amara\.org|suscr[ií]bete|suscr[ií]banse|subt[ií]tulos? (por|realizados)|thanks? for watching|thank you for watching|gracias por (ver|vuestra)|merci d.avoir regard|untertitel|subtitles? (by|made)|like and subscribe|www\.|\.com\b|\bcaptioned by\b|abonnez-vous|please subscribe",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InventedRegex();
}
