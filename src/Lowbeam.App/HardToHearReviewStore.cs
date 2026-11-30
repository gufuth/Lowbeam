using System.IO;
using System.Text;

namespace Lowbeam.App;

internal static class HardToHearReviewStore
{
    private const int MaximumReviewedCharacters = 20_000;

    internal static TimedTextDocument SaveReviewedCopy(
        TimedTextDocument source,
        long rangeStartMilliseconds,
        long rangeEndMilliseconds,
        string? reviewedText)
    {
        string directory = Path.GetDirectoryName(source.SourcePath) ?? throw new InvalidDataException(
            "The transcript review has no owned output directory.");
        string destination = Path.Combine(
            directory,
            Path.GetFileNameWithoutExtension(source.SourcePath) + "-reviewed.srt");
        WriteReviewedSubtitle(destination, rangeStartMilliseconds, rangeEndMilliseconds, reviewedText, overwrite: true);
        return TimedTextService.Load(destination);
    }

    internal static void ExportReviewedCopy(
        string destinationPath,
        long rangeStartMilliseconds,
        long rangeEndMilliseconds,
        string? reviewedText) =>
        WriteReviewedSubtitle(
            Path.GetFullPath(destinationPath),
            rangeStartMilliseconds,
            rangeEndMilliseconds,
            reviewedText,
            overwrite: false);

    private static void WriteReviewedSubtitle(
        string destinationPath,
        long rangeStartMilliseconds,
        long rangeEndMilliseconds,
        string? reviewedText,
        bool overwrite)
    {
        if (rangeStartMilliseconds < 0 || rangeEndMilliseconds <= rangeStartMilliseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(rangeEndMilliseconds), "The reviewed subtitle range is invalid.");
        }

        string text = reviewedText?.Trim() ?? string.Empty;
        if (text.Length > MaximumReviewedCharacters)
        {
            throw new ArgumentException(
                $"Reviewed text is limited to {MaximumReviewedCharacters:N0} characters.",
                nameof(reviewedText));
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            text = "[unclear or inaudible]";
        }

        string fullPath = Path.GetFullPath(destinationPath);
        if (!overwrite && File.Exists(fullPath))
        {
            throw new IOException("The export destination already exists; choose a new file name.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? string.Empty);
        string temporaryPath = $"{fullPath}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            DurableFile.WithFileLock(fullPath, () =>
            {
                TimedTextService.WriteSubRip(
                    temporaryPath,
                    [new TimedTextCue(1, rangeStartMilliseconds, rangeEndMilliseconds, text)]);
                File.Move(temporaryPath, fullPath, overwrite);
            });
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
