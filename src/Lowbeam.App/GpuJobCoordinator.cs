using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Lowbeam.App;

internal sealed class GpuJobItem
{
    private readonly CancellationTokenSource _cts = new();

    internal GpuJobItem(string name, string detail, CancellationToken externalCancel)
    {
        Id = Guid.NewGuid();
        Name = name;
        Detail = detail;
        LinkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, externalCancel);
    }

    internal Guid Id { get; }
    internal string Name { get; }
    internal string Detail { get; }
    internal string State { get; set; } = "queued";
    internal string Status { get; set; } = "Queued…";
    internal double? ProgressPercent { get; set; }
    internal string? ResultPath { get; set; }
    internal CancellationTokenSource LinkedCts { get; }

    internal void Cancel()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }
}

internal sealed class GpuJobContext
{
    private readonly GpuJobItem _item;
    private readonly GpuJobCoordinator _owner;
    private readonly ConcurrentDictionary<int, byte> _pids = new();

    internal GpuJobContext(GpuJobCoordinator owner, GpuJobItem item)
    {
        _owner = owner;
        _item = item;
    }

    internal void ReportProgress(double? percent, string status)
    {
        if (percent is double p)
        {
            _item.ProgressPercent = Math.Clamp(p, 0, 100);
            _item.Status = $"{Math.Round(_item.ProgressPercent.Value):0}% · {status}";
        }
        else
        {
            _item.ProgressPercent = null;
            _item.Status = status;
        }
        _owner.NotifyUpdated(_item);
    }

    internal void TrackProcess(Process process)
    {
        try
        {
            int pid = process.Id;
            _pids.TryAdd(pid, 0);
            _owner.RegisterProcess(pid);
        }
        catch (InvalidOperationException)
        {
        }
    }

    internal void UntrackProcess(Process process)
    {
        try
        {
            int pid = process.Id;
            _pids.TryRemove(pid, out _);
            _owner.UnregisterProcess(pid);
        }
        catch (InvalidOperationException)
        {
        }
    }

    internal void KillOwnedProcesses()
    {
        foreach (int pid in _pids.Keys.ToArray())
        {
            _pids.TryRemove(pid, out _);
            _owner.KillAndUnregister(pid);
        }
    }
}

/// <summary>
/// Single unified GPU & heavy-FFmpeg job queue across all Lowbeam instances.
/// Enforces 1 active heavy job at a time (in-process SemaphoreSlim + cross-process named Mutex),
/// reports live % progress, and kills entire worker process trees on cancel or app exit.
/// </summary>
internal sealed partial class GpuJobCoordinator
{
    internal static GpuJobCoordinator Shared { get; } = new();

    private const string CrossProcessMutexName = @"Local\LowbeamGpuJobQueue";
    private readonly SemaphoreSlim _inProcessGate = new(1, 1);
    private readonly ConcurrentDictionary<int, byte> _livePids = new();
    private readonly object _jobsGate = new();
    private readonly List<GpuJobItem> _jobs = [];
    private int _activeCount;

    internal event Action<GpuJobItem>? JobAdded;
    internal event Action<GpuJobItem>? JobUpdated;
    internal event Action<bool>? BusyChanged;

    private GpuJobCoordinator()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAllTrackedProcesses();
    }

    internal int ActiveOrQueuedCount
    {
        get
        {
            lock (_jobsGate)
            {
                return _jobs.Count(j => j.State is "queued" or "working");
            }
        }
    }

    internal bool IsBusy => Volatile.Read(ref _activeCount) > 0;

    internal async Task<T> EnqueueAsync<T>(
        string name,
        string detail,
        Func<GpuJobContext, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken = default,
        Func<T, string?>? resultPathSelector = null)
    {
        GpuJobItem item = new(name, detail, cancellationToken);
        lock (_jobsGate)
        {
            _jobs.Insert(0, item);
            while (_jobs.Count > 20)
            {
                GpuJobItem? old = _jobs.LastOrDefault(j => j.State is not ("queued" or "working"));
                if (old is null) break;
                _jobs.Remove(old);
            }
        }
        JobAdded?.Invoke(item);

        bool gateAcquired = false;
        CrossProcessMutexLease? mutexLease = null;
        bool activeIncremented = false;
        GpuJobContext context = new(this, item);

        try
        {
            await _inProcessGate.WaitAsync(item.LinkedCts.Token).ConfigureAwait(false);
            gateAcquired = true;

            mutexLease = await CrossProcessMutexLease.AcquireAsync(CrossProcessMutexName, item.LinkedCts.Token).ConfigureAwait(false);

            item.State = "working";
            item.Status = "Starting…";
            NotifyUpdated(item);

            if (Interlocked.Increment(ref _activeCount) == 1)
            {
                BusyChanged?.Invoke(true);
            }
            activeIncremented = true;

            T result = await work(context, item.LinkedCts.Token).ConfigureAwait(false);
            item.State = "done";
            item.ProgressPercent = 100;
            item.ResultPath = resultPathSelector?.Invoke(result);
            item.Status = "100% · Done";
            NotifyUpdated(item);
            return result;
        }
        catch (OperationCanceledException)
        {
            context.KillOwnedProcesses();
            item.State = "stopped";
            item.Status = "Cancelled";
            NotifyUpdated(item);
            throw;
        }
        catch (Exception ex)
        {
            context.KillOwnedProcesses();
            item.State = "failed";
            item.Status = $"Failed: {ex.Message}";
            NotifyUpdated(item);
            throw;
        }
        finally
        {
            context.KillOwnedProcesses();
            if (activeIncremented && Interlocked.Decrement(ref _activeCount) == 0)
            {
                BusyChanged?.Invoke(false);
            }

            mutexLease?.Dispose();
            if (gateAcquired)
            {
                _inProcessGate.Release();
            }
            item.LinkedCts.Dispose();
        }
    }

    private sealed class CrossProcessMutexLease : IDisposable
    {
        private readonly ManualResetEventSlim _releaseSignal = new(false);
        private int _disposed;

        private CrossProcessMutexLease()
        {
        }

        internal static Task<CrossProcessMutexLease> AcquireAsync(string mutexName, CancellationToken cancellationToken)
        {
            TaskCompletionSource<CrossProcessMutexLease> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CrossProcessMutexLease lease = new();
            Thread owner = new(() =>
            {
                Mutex? mutex = null;
                bool acquired = false;
                try
                {
                    mutex = new Mutex(false, mutexName);
                    while (!acquired)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            tcs.TrySetCanceled(cancellationToken);
                            return;
                        }
                        try
                        {
                            acquired = mutex.WaitOne(200);
                        }
                        catch (AbandonedMutexException)
                        {
                            acquired = true;
                        }
                    }

                    tcs.TrySetResult(lease);
                    lease._releaseSignal.Wait();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    if (acquired && mutex is not null)
                    {
                        try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
                    }
                    mutex?.Dispose();
                    lease._releaseSignal.Dispose();
                }
            })
            {
                IsBackground = true,
                Name = "LowbeamGpuMutexOwner"
            };
            owner.Start();
            return tcs.Task;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { _releaseSignal.Set(); } catch (ObjectDisposedException) { }
            }
        }
    }

    internal async Task<int> RunFfmpegWithProgressAsync(
        GpuJobContext ctx,
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        double totalDurationSeconds,
        string statusLabel,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo info = new()
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string arg in arguments)
        {
            info.ArgumentList.Add(arg);
        }

        using Process process = new() { StartInfo = info };
        process.Start();
        ctx.TrackProcess(process);

        Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task drainErr = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false)) is not null)
            {
                Match m = FfmpegTimeRegex().Match(line);
                if (m.Success && totalDurationSeconds > 0.1 && TimeSpan.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out TimeSpan ts))
                {
                    double pct = Math.Clamp(ts.TotalSeconds / totalDurationSeconds * 100.0, 0, 99.5);
                    ctx.ReportProgress(pct, statusLabel);
                }
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(stdOutTask, drainErr).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            ctx.KillOwnedProcesses();
            throw;
        }
        finally
        {
            ctx.UntrackProcess(process);
        }
    }

    internal void NotifyUpdated(GpuJobItem item) => JobUpdated?.Invoke(item);

    internal void RegisterProcess(int pid) => _livePids.TryAdd(pid, 0);

    internal void UnregisterProcess(int pid) => _livePids.TryRemove(pid, out _);

    internal void KillAndUnregister(int pid)
    {
        _livePids.TryRemove(pid, out _);
        try
        {
            using Process p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    internal void KillAllTrackedProcesses()
    {
        foreach (int pid in _livePids.Keys.ToArray())
        {
            KillAndUnregister(pid);
        }
    }

    [GeneratedRegex(@"time=(\d{2}:\d{2}:\d{2}\.\d+)", RegexOptions.Compiled)]
    private static partial Regex FfmpegTimeRegex();
}
