using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Lowbeam.App;

/// <summary>Take a screenshot: saves the picture on screen as a PNG in the Lowbeam screenshots folder in Pictures.</summary>
public partial class MainWindow
{
    private void Screenshot_Click(object sender, RoutedEventArgs e) => TakeScreenshot();

    private void TakeScreenshot()
    {
        if (_engine is null || !_engine.HasMedia || _ownedMediaPath is not { } media || _lastReport?.Status != ProbeStatus.Ready)
        {
            ActionStatusText.Text = "Open a video first, then take a screenshot";
            return;
        }

        long at = _engine.Read()?.PositionMilliseconds ?? 0;
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures", "Lowbeam screenshots");
        string stem = string.Concat(Path.GetFileNameWithoutExtension(media).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, at));
        string stamp = t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}m{t.Seconds:00}s" : $"{t.Minutes}m{t.Seconds:00}s";
        try
        {
            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, $"{stem} {stamp}.png");
            for (int n = 2; File.Exists(target); n++)
            {
                target = Path.Combine(folder, $"{stem} {stamp} ({n}).png");
            }

            if (!_engine.TakeScreenshot(target))
            {
                ActionStatusText.Text = "This player could not take a screenshot";
                ShowToast("Screenshot failed. Try again in a moment.", null);
                return;
            }

            ActionStatusText.Text = "Screenshot saved in Pictures, Lowbeam screenshots";
            ShowToast("Screenshot saved to Pictures › Lowbeam screenshots", target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ActionStatusText.Text = "Could not save the screenshot";
            ShowToast("Could not save the screenshot", null);
        }
    }

    private DispatcherTimer? _toastTimer;
    private string? _toastPath;

    private void ShowToast(string text, string? path)
    {
        _toastPath = path;
        ToastText.Text = text;
        ToastActionButton.Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
        ToastCard.Visibility = Visibility.Visible;
        _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _toastTimer.Tick -= ToastTimer_Tick;
        _toastTimer.Tick += ToastTimer_Tick;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ToastTimer_Tick(object? sender, EventArgs e)
    {
        _toastTimer?.Stop();
        ToastCard.Visibility = Visibility.Collapsed;
    }

    private void ToastAction_Click(object sender, RoutedEventArgs e)
    {
        if (_toastPath is { } p && File.Exists(p))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{p}\"") { UseShellExecute = true });
        }
    }
}
