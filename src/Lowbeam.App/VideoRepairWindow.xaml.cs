using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Lowbeam.App;

public partial class VideoRepairWindow : Window
{
    private CancellationTokenSource? _cts;
    internal string? RepairedOutputPath { get; private set; }

    public VideoRepairWindow(string? initialMediaPath = null)
    {
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(initialMediaPath) && File.Exists(initialMediaPath))
        {
            CorruptPathBox.Text = initialMediaPath;
        }
    }

    private void RepairMode_Changed(object sender, RoutedEventArgs e)
    {
        if (ReferencePanel is not null && ModeUntruncRadio is not null)
        {
            ReferencePanel.Visibility = ModeUntruncRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void BrowseCorrupt_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new() { Title = "Select corrupted video", Filter = "Video files|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.ts;*.m4v|All files|*.*" };
        if (dlg.ShowDialog(this) == true)
        {
            CorruptPathBox.Text = dlg.FileName;
        }
    }

    private void BrowseReference_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new() { Title = "Select healthy reference video (same camera/format)", Filter = "MP4/MOV files|*.mp4;*.mov;*.m4v|All files|*.*" };
        if (dlg.ShowDialog(this) == true)
        {
            ReferencePathBox.Text = dlg.FileName;
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _cts?.Cancel();
        base.OnClosing(e);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        Close();
    }

    private async void RunRepair_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            return;
        }

        string corruptPath = CorruptPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(corruptPath) || !File.Exists(corruptPath))
        {
            RepairStatusText.Text = "Select an existing corrupted video file first.";
            return;
        }

        bool useUntrunc = ModeUntruncRadio.IsChecked == true;
        string refPath = ReferencePathBox.Text.Trim();
        if (useUntrunc && (string.IsNullOrWhiteSpace(refPath) || !File.Exists(refPath)))
        {
            RepairStatusText.Text = "Select a healthy reference MP4/MOV file for untrunc recovery.";
            return;
        }

        FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate());
        if (!useUntrunc && !ffmpeg.Ready)
        {
            RepairStatusText.Text = "FFmpeg is not ready on this PC.";
            return;
        }

        _cts = new CancellationTokenSource();
        RunRepairBtn.Content = "Cancel";
        RepairProgress.Visibility = Visibility.Visible;
        try
        {
            string outPath = useUntrunc
                ? await Task.Run(() => VideoRepairService.RepairTruncatedWithUntruncAsync(
                    corruptPath, refPath, msg => Dispatcher.BeginInvoke(() => RepairStatusText.Text = msg), _cts.Token))
                : await Task.Run(() => VideoRepairService.RepairTimestampsAndSyncAsync(
                    ffmpeg.FfmpegPath, corruptPath, fixSpeedAndAudio: ModeRepaceRadio.IsChecked == true,
                    msg => Dispatcher.BeginInvoke(() => RepairStatusText.Text = msg), _cts.Token));

            RepairedOutputPath = outPath;
            RepairStatusText.Text = $"Saved repaired copy: {Path.GetFileName(outPath)}";
            if (IsLoaded && IsVisible)
            {
                DialogResult = true;
                Close();
            }
        }
        catch (OperationCanceledException)
        {
            RepairStatusText.Text = "Repair cancelled.";
        }
        catch (Exception ex)
        {
            RepairStatusText.Text = $"Repair failed: {ex.Message}";
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            RunRepairBtn.Content = "Repair Video";
            RepairProgress.Visibility = Visibility.Collapsed;
        }
    }
}
