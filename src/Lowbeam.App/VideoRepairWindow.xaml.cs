using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Lowbeam.App;

public partial class VideoRepairWindow : Window
{
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _diagCts;
    private VideoDiagnosis? _lastDiagnosis;
    private string? _lastDiagnosisPath;
    internal string? RepairedOutputPath { get; private set; }

    public VideoRepairWindow(string? initialMediaPath = null)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => UseDarkTitleBar();
        if (!string.IsNullOrWhiteSpace(initialMediaPath) && File.Exists(initialMediaPath))
        {
            CorruptPathBox.Text = initialMediaPath;
            Loaded += (_, _) => _ = RunDiagnosisAsync(initialMediaPath);
        }
        UpdateOptionPanels();
    }

    private void RepairMode_Changed(object sender, RoutedEventArgs e) => UpdateOptionPanels();

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Matches the title bar to the dark app (Windows 10 20H1+ / Windows 11); harmless elsewhere.</summary>
    private void UseDarkTitleBar()
    {
        try
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int on = 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));
        }
        catch
        {
        }
    }

    private void UpdateOptionPanels()
    {
        if (ReferencePanel is null || SpeedPanel is null || BoostQuietAudioCheck is null)
        {
            return;
        }
        bool syncOrSpeed = ModeRepaceRadio.IsChecked == true || ModeSpeedRadio.IsChecked == true;
        BoostQuietAudioCheck.Visibility = syncOrSpeed ? Visibility.Visible : Visibility.Collapsed;
        SpeedPanel.Visibility = ModeSpeedRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ReferencePanel.Visibility = ModeUntruncRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CorruptPathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!string.Equals(CorruptPathBox.Text.Trim(), _lastDiagnosisPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastDiagnosis = null;
            _lastDiagnosisPath = null;
        }
    }

    private async Task RunDiagnosisAsync(string path)
    {
        _diagCts?.Cancel();
        using CancellationTokenSource diagCts = new();
        _diagCts = diagCts;

        DiagnosisTitleText.Text = $"Checking {Path.GetFileName(path)}…";
        DiagnosisDetailText.Text = "Inspecting video streams, timestamps, and audio level…";
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate(), diagCts.Token);
            if (!ffmpeg.Ready)
            {
                DiagnosisTitleText.Text = "FFmpeg is not ready on this PC.";
                return;
            }
            VideoDiagnosis diag = await VideoRepairService.DiagnoseAsync(ffmpeg.FfmpegPath, path, diagCts.Token);
            if (diagCts.IsCancellationRequested || !ReferenceEquals(_diagCts, diagCts))
            {
                return;
            }
            _lastDiagnosis = diag;
            _lastDiagnosisPath = path;
            DiagnosisTitleText.Text = $"Quick check: {diag.Summary}";
            DiagnosisDetailText.Text = diag.RecommendationReason;
            if (_cts is not null)
            {
                return; // a repair is already running; never flip the chosen mode underneath it
            }

            switch (diag.RecommendedMode)
            {
                case VideoRepairMode.UntruncRescue:
                    ModeUntruncRadio.IsChecked = true;
                    break;
                case VideoRepairMode.FixSpeed:
                    ModeSpeedRadio.IsChecked = true;
                    SpeedFactorCombo.SelectedIndex = 3; // Match video to audio length (Auto)
                    break;
                case VideoRepairMode.RebuildSyncAndAudio:
                    ModeRepaceRadio.IsChecked = true;
                    break;
                default:
                    ModeRemuxRadio.IsChecked = true;
                    break;
            }
            if (diag.MeanVolumeDb is double db && db < -30.0)
            {
                BoostQuietAudioCheck.IsChecked = true;
            }
            UpdateOptionPanels();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (ReferenceEquals(_diagCts, diagCts) && !diagCts.IsCancellationRequested)
            {
                DiagnosisTitleText.Text = "Quick check unavailable.";
            }
        }
        finally
        {
            if (ReferenceEquals(_diagCts, diagCts))
            {
                _diagCts = null;
            }
        }
    }

    private void BrowseCorrupt_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new() { Title = "Select corrupted video", Filter = "Video files|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.ts;*.m4v|All files|*.*" };
        if (dlg.ShowDialog(this) == true)
        {
            CorruptPathBox.Text = dlg.FileName;
            _ = RunDiagnosisAsync(dlg.FileName);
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
        _diagCts?.Cancel();
        _cts?.Cancel();
        base.OnClosing(e);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _diagCts?.Cancel();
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
            RepairStatusText.Text = "Select an existing video file first.";
            return;
        }

        bool useUntrunc = ModeUntruncRadio.IsChecked == true;
        bool fixSync = ModeRepaceRadio.IsChecked == true;
        bool fixSpeed = ModeSpeedRadio.IsChecked == true;
        bool boostQuiet = (fixSync || fixSpeed) && BoostQuietAudioCheck.IsChecked == true;
        string refPath = ReferencePathBox.Text.Trim();

        double speedFactor = 1.0;
        bool isAutoSpeed = false;
        if (fixSpeed)
        {
            string? tag = (SpeedFactorCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            if (string.Equals(tag, "auto", StringComparison.OrdinalIgnoreCase))
            {
                isAutoSpeed = true;
                speedFactor = string.Equals(_lastDiagnosisPath, corruptPath, StringComparison.OrdinalIgnoreCase) && _lastDiagnosis is not null
                    ? _lastDiagnosis.SuggestedSpeedFactor
                    : 1.0;
            }
            else if (double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedSpeed))
            {
                speedFactor = parsedSpeed;
            }
        }

        if (useUntrunc && (string.IsNullOrWhiteSpace(refPath) || !File.Exists(refPath)))
        {
            RepairStatusText.Text = "Select a healthy reference MP4/MOV file for untrunc recovery.";
            return;
        }

        _diagCts?.Cancel();
        _cts = new CancellationTokenSource();
        RunRepairBtn.Content = "Cancel";
        RepairProgress.Visibility = Visibility.Visible;
        try
        {
            FfmpegRuntimeValidation ffmpeg = await Task.Run(() => FfmpegRuntimeValidator.Validate(), _cts.Token);
            if (!useUntrunc && !ffmpeg.Ready)
            {
                RepairStatusText.Text = "FFmpeg is not ready on this PC.";
                return;
            }

            if (isAutoSpeed && (!string.Equals(_lastDiagnosisPath, corruptPath, StringComparison.OrdinalIgnoreCase) || _lastDiagnosis is null))
            {
                RepairStatusText.Text = "Measuring video vs audio length…";
                VideoDiagnosis freshDiag = await VideoRepairService.DiagnoseAsync(ffmpeg.FfmpegPath, corruptPath, _cts.Token);
                _lastDiagnosis = freshDiag;
                _lastDiagnosisPath = corruptPath;
                speedFactor = freshDiag.SuggestedSpeedFactor;
            }

            if (isAutoSpeed && Math.Abs(speedFactor - 1.0) <= 0.02)
            {
                RepairStatusText.Text = "Video and audio are already the same length, so there is no speed problem to fix.";
                return;
            }

            string outPath = useUntrunc
                ? await Task.Run(() => VideoRepairService.RepairTruncatedWithUntruncAsync(
                    corruptPath, refPath, msg => Dispatcher.BeginInvoke(() => RepairStatusText.Text = msg), _cts.Token))
                : await Task.Run(() => VideoRepairService.RepairTimestampsAndSyncAsync(
                    ffmpeg.FfmpegPath, corruptPath, fixSpeedAndAudio: fixSync || fixSpeed,
                    msg => Dispatcher.BeginInvoke(() => RepairStatusText.Text = msg), _cts.Token,
                    speedFactor: speedFactor, boostQuietAudio: boostQuiet, adjustAudioSpeed: !isAutoSpeed));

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
