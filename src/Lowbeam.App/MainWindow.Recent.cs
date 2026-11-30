using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Lowbeam.App;

/// <summary>Recent copies list in the Brighter drawer: watch it, show it in its folder, or save a copy elsewhere.</summary>
public partial class MainWindow
{
    private int _heavyJobs;

    /// <summary>Light playback while a copy job is hogging the graphics card; back to full quality when the last one ends.</summary>
    private void HeavyJob(bool starting)
    {
        _heavyJobs = Math.Max(0, _heavyJobs + (starting ? 1 : -1));
        if (_engine is MpvEngine mpv && (starting ? _heavyJobs == 1 : _heavyJobs == 0))
        {
            mpv.SetLightMode(starting);
        }
    }

    private void RememberCopy(string path, string kind)
    {
        RecentCopies.Add(path, kind);
        RefreshRecentCopies();
    }

    private void RefreshRecentCopies()
    {
        string? keep = (RecentList.SelectedItem as ListBoxItem)?.Tag as string;
        RecentList.Items.Clear();
        foreach (RecentCopies.Entry entry in RecentCopies.Load())
        {
            StackPanel row = new();
            row.Children.Add(new TextBlock { Text = Path.GetFileName(entry.Path), FontSize = 11, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (System.Windows.Media.Brush)FindResource("TextBrush") });
            row.Children.Add(new TextBlock { Text = $"{entry.Kind}, {entry.Made:d MMM HH:mm}", FontSize = 9, Foreground = (System.Windows.Media.Brush)FindResource("DimTextBrush") });
            ListBoxItem item = new() { Content = row, Tag = entry.Path, ToolTip = entry.Path };
            RecentList.Items.Add(item);
            if (string.Equals(entry.Path, keep, StringComparison.OrdinalIgnoreCase))
            {
                item.IsSelected = true;
            }
        }

        bool any = RecentList.Items.Count > 0;
        RecentEmptyText.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        RecentWatchButton.IsEnabled = RecentFolderButton.IsEnabled = RecentSaveButton.IsEnabled = any;
    }

    private string? SelectedRecent()
    {
        string? path = (RecentList.SelectedItem as ListBoxItem)?.Tag as string
            ?? (RecentList.Items.Count > 0 ? (RecentList.Items[0] as ListBoxItem)?.Tag as string : null);
        if (path is null || !File.Exists(path))
        {
            EnhStatus.Text = "That copy is no longer on this PC.";
            RefreshRecentCopies();
            return null;
        }

        return path;
    }

    private async void RecentWatch_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRecent() is not { } path)
        {
            return;
        }

        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        else
        {
            await LaunchMediaAsync(path, null, null);
        }
    }

    private void RecentFolder_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRecent() is { } path)
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path } });
        }
    }

    private void RecentSave_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRecent() is not { } path)
        {
            return;
        }

        string extension = Path.GetExtension(path);
        Microsoft.Win32.SaveFileDialog dialog = new()
        {
            Title = "Save a copy",
            FileName = Path.GetFileName(path),
            DefaultExt = extension,
            Filter = $"{extension.TrimStart('.').ToUpperInvariant()} file|*{extension}|All files|*.*",
            OverwritePrompt = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            if (!string.Equals(Path.GetFullPath(dialog.FileName), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(path, dialog.FileName, overwrite: true);
            }

            EnhStatus.Text = $"Saved a copy: {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            EnhStatus.Text = $"Could not save the copy: {exception.Message}";
        }
    }
}
