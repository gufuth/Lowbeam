using System.IO;
using System.Windows;

namespace Lowbeam.App;

/// <summary>"Cut this part": mark a start and an end while watching, save that stretch as its own file
/// beside the video. The original is never touched.</summary>
public partial class MainWindow
{
    private long? _cutStartMilliseconds;
    private long? _cutEndMilliseconds;
    private string? _cutMediaPath;
    private CancellationTokenSource? _cutCancellation;

    private void CutStart_Click(object sender, RoutedEventArgs e) => MarkCut(start: true);

    private void CutEnd_Click(object sender, RoutedEventArgs e) => MarkCut(start: false);

    private void MarkCut(bool start)
    {
        if (_ownedMediaPath is not { } media || _engine?.Read() is not { } state)
        {
            EnhStatus.Text = "Play a video first.";
            return;
        }

        if (_cutMediaPath?.Equals(media, StringComparison.OrdinalIgnoreCase) != true)
        {
            // A different video: start the marks over.
            _cutMediaPath = media;
            _cutStartMilliseconds = null;
            _cutEndMilliseconds = null;
        }

        if (start)
        {
            _cutStartMilliseconds = state.PositionMilliseconds;
        }
        else
        {
            _cutEndMilliseconds = state.PositionMilliseconds;
        }

        RefreshCutUi();
    }

    private void RefreshCutUi()
    {
        string startText = _cutStartMilliseconds is long s ? FormatTime(s) : "not set";
        string endText = _cutEndMilliseconds is long e ? FormatTime(e) : "not set";
        bool ready = _cutStartMilliseconds is long a && _cutEndMilliseconds is long b && b > a;
        CutRangeText.Text = _cutStartMilliseconds is long x && _cutEndMilliseconds is long y && y <= x
            ? $"Start: {startText}. End: {endText}. The end has to come after the start."
            : $"Start: {startText}. End: {endText}.";
        CutGoButton.IsEnabled = ready || _cutCancellation is not null;
    }

    private async void CutGo_Click(object sender, RoutedEventArgs e)
    {
        if (_cutCancellation is not null)
        {
            _cutCancellation.Cancel();
            return;
        }

        if (_ownedMediaPath is not { } media || _cutMediaPath?.Equals(media, StringComparison.OrdinalIgnoreCase) != true ||
            _cutStartMilliseconds is not long start || _cutEndMilliseconds is not long end || end <= start)
        {
            EnhStatus.Text = "Press Start here and End here on the video first.";
            return;
        }

        if (_enhCancellation is not null || _picDarkIrCancellation is not null || EnhanceCopyService.IsBusy)
        {
            EnhStatus.Text = "Another copy is being made. One at a time keeps the graphics card free.";
            return;
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            EnhStatus.Text = "The video tools (ffmpeg) are not set up on this PC yet.";
            return;
        }

        bool exact = CutExactBox.IsChecked == true;
        using CancellationTokenSource cancellation = new();
        _cutCancellation = cancellation;
        CutGoButton.Content = "Cancel";
        EnhProgress.Visibility = Visibility.Visible;
        EnhStatus.Text = "Starting…";
        JobRow job = BeginJob("Cut this part", Path.GetFileName(media), () => cancellation.Cancel());
        try
        {
            string result = await Task.Run(() => EnhanceCopyService.CutAsync(
                media, start / 1000d, end / 1000d, exact, ffmpeg,
                text => Dispatcher.Invoke(() => { EnhStatus.Text = text; job.Status = text; }), cancellation.Token));
            EndJob(job, "done", "Done. Saved next to the original.", result);
            RememberCopy(result, "Cut this part");
            RefreshRecentCopies();
            EnhStatus.Text = $"Saved: {Path.GetFileName(result)}. Your original is untouched. Find it under Recent copies.";
        }
        catch (OperationCanceledException)
        {
            EnhStatus.Text = "Cancelled. Nothing changed.";
            EndJob(job, "stopped", "Cancelled. Nothing changed.");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or TimeoutException or
            System.ComponentModel.Win32Exception)
        {
            EnhStatus.Text = $"It could not finish: {exception.Message}";
            EndJob(job, "failed", $"Could not finish: {exception.Message}");
        }
        finally
        {
            _cutCancellation = null;
            CutGoButton.Content = "Cut this part";
            EnhProgress.Visibility = Visibility.Collapsed;
            RefreshCutUi();
        }
    }
}
