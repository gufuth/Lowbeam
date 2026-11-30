using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Lowbeam.App;

/// <summary>"Make a better copy": one simple button per AI tool in the Brighter drawer. Saves a new
/// improved copy of the next N seconds beside the video; the original is never touched.</summary>
public partial class MainWindow
{
    private CancellationTokenSource? _enhCancellation;
    private string? _enhResult;
    private EnhanceTool? _enhActiveTool;

    private void EnhTab_Changed(object sender, RoutedEventArgs e)
    {
        if (EnhClipPanel is null || EnhFramePanel is null) return;
        bool clip = EnhTabClip.IsChecked == true;
        EnhClipPanel.Visibility = clip ? Visibility.Visible : Visibility.Collapsed;
        EnhFramePanel.Visibility = clip ? Visibility.Collapsed : Visibility.Visible;
    }

    private Button[] EnhButtons => [EnhSharperButton, EnhSmootherButton, EnhCartoonButton, EnhVoicesButton, EnhStemsButton, EnhCleanButton, EnhFacesButton, EnhColourButton, EnhCutoutButton];

    private EnhanceTool? ToolFor(Button button) =>
        EnhanceCopyService.Tools.FirstOrDefault(t => t.Id == (button.Tag as string));

    private void ResetEnhButtons()
    {
        foreach (Button b in EnhButtons)
        {
            EnhanceTool? tool = ToolFor(b);
            b.Content = tool?.Label ?? string.Empty;
            b.IsEnabled = tool is not null && EnhanceCopyService.WhyNot(tool) is null;
            if (tool is not null && EnhanceCopyService.WhyNot(tool) is { } why)
            {
                b.ToolTip = why;
            }
        }
    }

    private async void Enh_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ToolFor(button) is not { } tool)
        {
            return;
        }

        if (_enhCancellation is not null)
        {
            // While a job runs, the active tool's button becomes Cancel; other buttons do nothing.
            if (_enhActiveTool == tool)
            {
                _enhCancellation.Cancel();
            }

            return;
        }

        if (_enhResult is { } ready && _enhActiveTool == tool && File.Exists(ready))
        {
            string path = ready;
            _enhResult = null;
            _enhActiveTool = null;
            ResetEnhButtons();
            if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
            else
            {
                await LaunchMediaAsync(path, null, null);
            }

            return;
        }

        if (_ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready)
        {
            EnhStatus.Text = "Play a video first."; _musicOffAuto = false; ActionStatusText.Text = "Play a video first.";
            return;
        }

        if (_picDarkIrCancellation is not null)
        {
            EnhStatus.Text = "The low-light copy is still being made. One graphics-card job at a time."; _musicOffAuto = false; ActionStatusText.Text = "The low-light copy is still being made. One graphics-card job at a time.";
            return;
        }

        if (EnhanceCopyService.WhyNot(tool) is { } missing)
        {
            EnhStatus.Text = missing; _musicOffAuto = false; ActionStatusText.Text = missing;
            return;
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!ffmpeg.Ready)
        {
            EnhStatus.Text = "The video tools (ffmpeg) are not set up on this PC yet."; _musicOffAuto = false; ActionStatusText.Text = "The video tools (ffmpeg) are not set up on this PC yet.";
            return;
        }

        double start = (_engine?.Read()?.PositionMilliseconds ?? 0) / 1000d;
        using CancellationTokenSource cancellation = new();
        _enhCancellation = cancellation;
        _enhActiveTool = tool;
        _enhResult = null;
        foreach (Button b in EnhButtons)
        {
            b.IsEnabled = b == button;
        }

        button.Content = "Cancel";
        EnhProgress.Visibility = Visibility.Visible;
        EnhStatus.Text = "Starting…";
        HeavyJob(true);
        JobRow job = BeginJob(tool.Label, Path.GetFileName(media), () => cancellation.Cancel());
        try
        {
            // Run on a worker thread so folder cleanup and process waits never freeze the window.
            double darkIrSeconds = _darkIrSeconds;
            string result = await Task.Run(() => EnhanceCopyService.CreateAsync(
                tool, media, start, darkIrSeconds, ffmpeg,
                text => Dispatcher.Invoke(() => { EnhStatus.Text = text; job.Status = text; }), cancellation.Token));
            _enhResult = result;
            EndJob(job, "done", "Done. Saved next to the original.", result);
            RememberCopy(result, tool.Label);
            EnhStatus.Text = $"Ready: {Path.GetFileName(result)}. Your original is untouched.";
            _enhCancellation = null;
            ResetEnhButtons();
            if (tool.Id == "stems" && _musicOffAuto)
            {
                _musicOffAuto = false;
                _enhResult = null;
                _enhActiveTool = null;
                ResetEnhButtons();
                await LaunchMediaAsync(result, null, null);
                ActionStatusText.Text = "Music off: playing the voices-only copy";
                return;
            }

            button.Content = result.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "Open the new picture" : "Watch the new copy";
        }
        catch (OperationCanceledException)
        {
            EnhStatus.Text = "Cancelled. Nothing changed.";
            EndJob(job, "stopped", "Cancelled. Nothing changed.");
            _enhActiveTool = null;
            _enhCancellation = null;
            _musicOffAuto = false;
            ResetEnhButtons();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or TimeoutException or
            System.ComponentModel.Win32Exception)
        {
            EnhStatus.Text = $"It could not finish: {exception.Message}";
            EndJob(job, "failed", $"Could not finish: {exception.Message}");
            _enhActiveTool = null;
            _enhCancellation = null;
            ResetEnhButtons();
        }
        finally
        {
            HeavyJob(false);
            _enhCancellation = null;
            EnhProgress.Visibility = Visibility.Collapsed;
        }
    }
}
