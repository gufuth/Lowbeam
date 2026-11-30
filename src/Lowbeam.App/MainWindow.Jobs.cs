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
        _ => "…",
    };

    public Brush StateBrush => State switch
    {
        "done" => new SolidColorBrush(Color.FromRgb(0x8f, 0xbf, 0x8f)),
        "failed" => new SolidColorBrush(Color.FromRgb(0xe0, 0x7a, 0x6a)),
        "stopped" => new SolidColorBrush(Color.FromRgb(0xb0, 0x9a, 0x82)),
        _ => new SolidColorBrush(Color.FromRgb(0x5f, 0xd0, 0xd6)),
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
                    row.ResultPath = item.ResultPath;
                    RefreshJobsTray();
                }
            });

        GpuJobCoordinator.Shared.BusyChanged += busy =>
            Dispatcher.BeginInvoke(() => HeavyJob(busy));
    }

    private void RefreshJobsTray()
    {
        int running = _jobs.Count(j => j.State is "working" or "queued");
        JobsTray.Visibility = _jobs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        JobsHeader.Text = running == 0 ? "Jobs · all finished" : $"Jobs · {running} active";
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
}
