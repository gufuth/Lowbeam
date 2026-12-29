using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace Lowbeam.App;

/// <summary>One line in the Jobs tray: a slow tool that is working, finished, stopped or failed.</summary>
public sealed class JobRow : INotifyPropertyChanged
{
    private string _status = "Starting…";
    private string _state = "working";
    private string? _resultPath;
    private bool _stalledWarning;

    public JobRow(string name, string detail, Action? cancel)
    {
        Name = name;
        Detail = detail;
        Cancel = cancel;
    }

    public string Name { get; }
    public string Detail { get; }
    public Action? Cancel { get; }

    public string Status { get => _status; set { _status = value; Raise(nameof(Status)); } }

    public bool StalledWarning
    {
        get => _stalledWarning;
        set
        {
            if (_stalledWarning != value)
            {
                _stalledWarning = value;
                Raise(nameof(StalledWarning));
                Raise(nameof(StateBrush));
                Raise(nameof(Icon));
            }
        }
    }

    /// <summary>working, done, stopped or failed.</summary>
    public string State
    {
        get => _state;
        set
        {
            _state = value;
            Raise(nameof(State));
            Raise(nameof(StateBrush));
            Raise(nameof(Icon));
            Raise(nameof(CanCancel));
            Raise(nameof(CanShow));
        }
    }

    public string? ResultPath { get => _resultPath; set { _resultPath = value; Raise(nameof(ResultPath)); Raise(nameof(CanShow)); } }

    public bool CanCancel => State is "working" or "queued" && Cancel is not null;
    public bool CanShow => State == "done" && ResultPath is { } p && File.Exists(p);

    public string Icon => State switch
    {
        "done" => "✓",
        "failed" => "!",
        "stopped" => "–",
        _ => StalledWarning ? "⚠" : "…",
    };

    public Brush StateBrush => State switch
    {
        "done" => new SolidColorBrush(Color.FromRgb(0x52, 0xC4, 0x8A)),
        "failed" => new SolidColorBrush(Color.FromRgb(0xE0, 0x6B, 0x58)),
        "stopped" => new SolidColorBrush(Color.FromRgb(0xA8, 0x99, 0x8B)),
        _ => StalledWarning
            ? new SolidColorBrush(Color.FromRgb(0xE6, 0xA8, 0x45))
            : new SolidColorBrush(Color.FromRgb(0x5E, 0xA8, 0xDC)),
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>The Jobs tray: a small card in the corner that lists slow jobs, newest first, so a tool never
/// feels frozen. Finished lines can be dismissed. Only the five newest are kept.</summary>
public partial class MainWindow
{
    private readonly ObservableCollection<JobRow> _jobs = new();
    private readonly Dictionary<Guid, JobRow> _coordinatorRows = new();

    private void InitJobsTray()
    {
        JobsList.ItemsSource = _jobs;
        _jobs.CollectionChanged += (_, _) => RefreshJobsTray();

        GpuJobCoordinator.Shared.JobAdded += item =>
            Dispatcher.BeginInvoke(() =>
            {
                JobRow row = BeginJob(item.Name, item.Detail, item.Cancel);
                row.State = item.State;
                row.Status = item.Status;
                row.ResultPath = item.ResultPath;
                _coordinatorRows[item.Id] = row;
            });

        GpuJobCoordinator.Shared.JobUpdated += item =>
            Dispatcher.BeginInvoke(() =>
            {
                if (_coordinatorRows.TryGetValue(item.Id, out JobRow? row))
                {
                    row.State = item.State;
                    row.Status = item.Status;
                    row.StalledWarning = item.IsStalledWarning;
                    row.ResultPath = item.ResultPath;
                    SyncActiveInlineProgress(item);
                    RefreshJobsTray();
                }
            });

        GpuJobCoordinator.Shared.BusyChanged += busy =>
            Dispatcher.BeginInvoke(() => HeavyJob(busy));
    }

    private void SyncActiveInlineProgress(GpuJobItem item)
    {
        if (item.State is not ("working" or "queued"))
        {
            return;
        }
        bool hasPct = item.ProgressPercent is >= 1 and <= 100;
        double pct = item.ProgressPercent ?? 0;
        string line = item.Status;

        if (EnhProgress is not null && EnhProgress.Visibility == Visibility.Visible)
        {
            EnhProgress.IsIndeterminate = !hasPct;
            if (hasPct) EnhProgress.Value = pct;
            if (EnhStatus is not null && !string.IsNullOrWhiteSpace(line))
            {
                EnhStatus.Text = line;
            }
        }
        if (AudioEnhProgress is not null && AudioEnhProgress.Visibility == Visibility.Visible)
        {
            AudioEnhProgress.IsIndeterminate = !hasPct;
            if (hasPct) AudioEnhProgress.Value = pct;
            if (AudioEnhStatus is not null && !string.IsNullOrWhiteSpace(line)) AudioEnhStatus.Text = line;
        }
        if (PictureAiProgressPanel is not null && PictureAiProgressPanel.Visibility == Visibility.Visible)
        {
            if (PictureAiProgressBar is not null)
            {
                PictureAiProgressBar.IsIndeterminate = !hasPct;
                if (hasPct) PictureAiProgressBar.Value = pct;
            }
            if (PictureAiProgressText is not null && !string.IsNullOrWhiteSpace(line)) PictureAiProgressText.Text = line;
        }
        if (SoundEnhanceProgressPanel is not null && SoundEnhanceProgressPanel.Visibility == Visibility.Visible)
        {
            if (SoundEnhanceProgressBar is not null)
            {
                SoundEnhanceProgressBar.IsIndeterminate = !hasPct;
                if (hasPct) SoundEnhanceProgressBar.Value = pct;
            }
            if (SoundEnhanceProgressText is not null && !string.IsNullOrWhiteSpace(line)) SoundEnhanceProgressText.Text = line;
        }
    }

    private void RefreshJobsTray()
    {
        int running = _jobs.Count(j => j.State is "working" or "queued");
        JobsHeader.Text = running == 0 ? "Jobs · all finished" : $"Jobs · {running} active";
        if (running > 0 && _jobs.FirstOrDefault(j => j.State is "working" or "queued") is { } active)
        {
            GpuStatusDot.Fill = active.StalledWarning
                ? new SolidColorBrush(Color.FromRgb(0xE6, 0xA8, 0x45))
                : new SolidColorBrush(Color.FromRgb(0x5E, 0xA8, 0xDC));
            GpuStatusText.Text = active.StalledWarning
                ? $"⚠ Check job · {active.Name}"
                : $"Working · {active.Name}";
        }
        else
        {
            GpuStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x52, 0xC4, 0x8A));
            GpuStatusText.Text = "GPU Ready · 0 active";
        }
        string arrow = JobsDrawer.Visibility == Visibility.Visible ? "▾" : "▴";
        GpuJobsCountText.Text = $"Jobs ({_jobs.Count}) {arrow}";
    }

    private void GpuStatusBar_Click(object sender, RoutedEventArgs e)
    {
        JobsDrawer.Visibility = JobsDrawer.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        RefreshJobsTray();
    }

    /// <summary>Adds a working line at the top. Call from the UI thread.</summary>
    private JobRow BeginJob(string name, string file, Action? cancel)
    {
        JobRow row = new(name, file, cancel);
        _jobs.Insert(0, row);
        while (_jobs.Count > 5)
        {
            JobRow? old = _jobs.LastOrDefault(j => j.State != "working");
            if (old is null)
            {
                break;
            }

            _jobs.Remove(old);
        }

        RefreshJobsTray();
        return row;
    }

    private void EndJob(JobRow row, string state, string status, string? resultPath = null)
    {
        row.State = state;
        row.Status = status;
        row.ResultPath = resultPath;
        RefreshJobsTray();
    }

    private void JobCancel_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is JobRow row)
        {
            row.Cancel?.Invoke();
        }
    }

    private void JobShow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is JobRow { ResultPath: { } p } && File.Exists(p))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{p}\"") { UseShellExecute = true });
        }
    }

    private void JobDismiss_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is JobRow row && row.State is not ("working" or "queued"))
        {
            _jobs.Remove(row);
        }
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!LowbeamLog.OpenLogsFolder())
        {
            ShowToast($"Logs folder: {LowbeamLog.LogsDirectory}", null);
        }
    }
}
