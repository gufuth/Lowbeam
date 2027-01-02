using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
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
    internal string? EtaText { get; set; }
    internal string? ResultPath { get; set; }
    internal bool IsStalledWarning { get; set; }
    internal DateTime LastProgressUtc { get; set; } = DateTime.UtcNow;
    internal CancellationTokenSource LinkedCts { get; }

    internal void Cancel()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal void DisposeTokens()
    {
        try { LinkedCts.Dispose(); } catch (ObjectDisposedException) { }
        try { _cts.Dispose(); } catch (ObjectDisposedException) { }
    }
}

internal sealed class Win32JobObject : IDisposable
{
    private nint _handle;
    private int _disposed;

    internal Win32JobObject()
    {
        _handle = CreateJobObjectW(nint.Zero, null);
        if (_handle == nint.Zero)
        {
            return;
        }
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        int len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        nint ptr = Marshal.AllocHGlobal(len);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            _ = SetInformationJobObject(_handle, JobObjectExtendedLimitInformation, ptr, (uint)len);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    internal bool IsValid => _handle != nint.Zero && Volatile.Read(ref _disposed) == 0;

    internal bool Assign(Process process)
    {
        if (!IsValid) return false;
        try
        {
            return AssignProcessToJobObject(_handle, process.Handle);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    internal void TerminateAll()
    {
        if (!IsValid) return;
        try { _ = TerminateJobObject(_handle, 1); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _handle != nint.Zero)
        {
            _ = CloseHandle(_handle);
            _handle = nint.Zero;
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint hJob, int infoType, nint lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(nint hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}

internal sealed class GpuJobContext : IDisposable
{
    private readonly GpuJobItem _item;
    private readonly GpuJobCoordinator _owner;
    private readonly ConcurrentDictionary<int, byte> _pids = new();
    private readonly Win32JobObject _jobObject = new();
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly object _statusGate = new();
    private string _lastRawStatus = "Working…";
    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private DateTime _lastGpuProbeUtc = DateTime.MinValue;
    private bool _lastGpuActive = true;
    private int _loggedStall;
    private int _tickBusy;
    private volatile bool _completed;

    internal GpuJobContext(GpuJobCoordinator owner, GpuJobItem item)
    {
        _owner = owner;
        _item = item;
    }

    internal double ElapsedSeconds => _stopwatch.Elapsed.TotalSeconds;

    internal void MarkCompleted()
    {
        lock (_statusGate)
        {
            _completed = true;
        }
    }

    internal static string FormatDurationShort(double seconds)
    {
        if (seconds < 1) return "<1s";
        int s = (int)Math.Round(seconds);
        if (s < 60) return $"{s}s";
        int m = s / 60;
        int rem = s % 60;
        return m < 60 ? $"{m}m {rem:00}s" : $"{m / 60}h {m % 60:00}m";
    }

    internal void ReportProgress(double? percent, string status)
    {
        lock (_statusGate)
        {
            if (_completed) return;
            _lastActivityUtc = DateTime.UtcNow;
            _item.LastProgressUtc = _lastActivityUtc;
            _item.IsStalledWarning = false;
            _loggedStall = 0;
            _lastRawStatus = string.IsNullOrWhiteSpace(status) ? "Working…" : status.Trim();
            double elapsed = _stopwatch.Elapsed.TotalSeconds;
            if (percent is double p)
            {
                double clamped = Math.Clamp(p, 0, 100);
                _item.ProgressPercent = clamped;
                bool statusHasEta = _lastRawStatus.Contains(" left", StringComparison.OrdinalIgnoreCase);
                if (!statusHasEta && clamped >= 3.0 && clamped < 99.5 && elapsed >= 2.0)
                {
                    double remaining = elapsed * (100.0 - clamped) / clamped;
                    _item.EtaText = $"~{FormatDurationShort(remaining)} left";
                    _item.Status = $"{Math.Round(clamped):0}% · {_item.EtaText} · {_lastRawStatus}";
                }
                else
                {
                    _item.EtaText = null;
                    _item.Status = $"{Math.Round(clamped):0}% · {_lastRawStatus}";
                }
            }
            else
            {
                _item.ProgressPercent = null;
                _item.EtaText = elapsed >= 2.0 ? $"{FormatDurationShort(elapsed)} elapsed" : null;
                _item.Status = _item.EtaText is not null ? $"{_lastRawStatus} ({_item.EtaText})" : _lastRawStatus;
            }
        }
        _owner.NotifyUpdated(_item);
    }

    internal void TickHeartbeat()
    {
        if (_completed || Interlocked.CompareExchange(ref _tickBusy, 1, 0) != 0)
        {
            return;
        }
        try
        {
            DateTime now = DateTime.UtcNow;
            double silentSeconds;
            bool needGpuProbe;
            lock (_statusGate)
            {
                if (_completed || _item.State != "working")
                {
                    return;
                }
                silentSeconds = (now - _lastActivityUtc).TotalSeconds;
                if (silentSeconds < 12.0)
                {
                    return;
                }
                needGpuProbe = silentSeconds >= 45.0 && (now - _lastGpuProbeUtc).TotalSeconds >= 15.0;
            }

            bool? probedGpuActive = needGpuProbe ? ProbeGpuActiveQuick() : null;

            lock (_statusGate)
            {
                if (_completed || _item.State != "working")
                {
                    return;
                }
                if (probedGpuActive is bool active)
                {
                    _lastGpuProbeUtc = DateTime.UtcNow;
                    _lastGpuActive = active;
                }
                double elapsed = _stopwatch.Elapsed.TotalSeconds;
                silentSeconds = (DateTime.UtcNow - _lastActivityUtc).TotalSeconds;
                if (silentSeconds < 12.0)
                {
                    return;
                }
                string pctPrefix = _item.ProgressPercent is double p ? $"{Math.Round(p):0}% · " : string.Empty;
                if (silentSeconds >= 45.0)
                {
                    if (silentSeconds >= 120.0 && !_lastGpuActive)
                    {
                        _item.IsStalledWarning = true;
                        _item.Status = $"{pctPrefix}Possibly stalled ({FormatDurationShort(silentSeconds)} silent, GPU idle) — Cancel or Open Log";
                        if (Interlocked.Exchange(ref _loggedStall, 1) == 0)
                        {
                            LowbeamLog.Job("Watchdog", $"Job '{_item.Name}' ({_item.Detail}) silent for {Math.Round(silentSeconds)}s with GPU idle at {_item.ProgressPercent?.ToString("0") ?? "?"}% ({_lastRawStatus}).");
                        }
                    }
                    else
                    {
                        _item.IsStalledWarning = false;
                        string gpuState = _lastGpuActive ? "GPU active" : "CPU/disk busy";
                        _item.Status = $"{pctPrefix}Still working ({gpuState} · {FormatDurationShort(elapsed)}) · {_lastRawStatus}";
                    }
                }
                else
                {
                    _item.Status = $"{pctPrefix}{FormatDurationShort(elapsed)} · {_lastRawStatus}";
                }
            }
            _owner.NotifyUpdated(_item);
        }
        finally
        {
            Volatile.Write(ref _tickBusy, 0);
        }
    }

    private static bool ProbeGpuActiveQuick()
    {
        try
        {
            using Process proc = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "nvidia-smi",
                    Arguments = "--query-gpu=utilization.gpu --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            if (!proc.Start()) return true;
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(); } catch { }
                return true;
            }
            string raw = proc.StandardOutput.ReadToEnd().Trim();
            string first = raw.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            return int.TryParse(first.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int util) ? util >= 5 : true;
        }
        catch
        {
            return true;
        }
    }

    internal void TrackProcess(Process process)
    {
        try
        {
            _jobObject.Assign(process);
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
        _jobObject.TerminateAll();
        foreach (int pid in _pids.Keys.ToArray())
        {
            _pids.TryRemove(pid, out _);
            _owner.KillAndUnregister(pid);
        }
    }

    public void Dispose()
    {
        _jobObject.Dispose();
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
    private static readonly string LockHolderPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "gpu-lock-holder.json");

    internal static string FormatWaitingHolderStatus(string? holderPath = null)
    {
        string path = holderPath ?? LockHolderPath;
        try
        {
            if (File.Exists(path))
            {
                using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                System.Text.Json.JsonElement root = doc.RootElement;
                int pid = root.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int p) ? p : 0;
                string job = root.TryGetProperty("job", out var jobEl) ? jobEl.GetString() ?? "" : "";
                string media = root.TryGetProperty("media", out var mediaEl) ? mediaEl.GetString() ?? "" : "";
                if (pid > 0 && pid != Environment.ProcessId && !string.IsNullOrWhiteSpace(job) && IsProcessAlive(pid))
                {
                    string label = string.IsNullOrWhiteSpace(media) ? job : $"{job} · {media}";
                    return $"Waiting for another Lowbeam window ({label})…";
                }
            }
        }
        catch { }
        return "Waiting for another Lowbeam window's GPU job…";
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteLockHolder(string job, string media)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LockHolderPath)!);
            string json = System.Text.Json.JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId,
                job,
                media,
                startedUtc = DateTimeOffset.UtcNow
            });
            DurableFile.WriteAllText(LockHolderPath, json);
        }
        catch { }
    }

    private static void ClearLockHolder()
    {
        try
        {
            if (!File.Exists(LockHolderPath)) return;
            using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(LockHolderPath));
            if (doc.RootElement.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int p) && p == Environment.ProcessId)
            {
                File.Delete(LockHolderPath);
            }
        }
        catch { }
    }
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

    private static readonly AsyncLocal<bool> _inGpuJobScope = new();
    private readonly SemaphoreSlim _cloudGate = new(2, 2);

    internal bool IsCurrentFlowHoldingGate => _inGpuJobScope.Value;

    internal bool IsBusy => Volatile.Read(ref _activeCount) > 0;

    /// <summary>
    /// Tracks a Cloud GPU (Google Colab) job in the same Jobs card (with live %, elapsed timer, Cancel,
    /// and Win32JobObject/RegisterProcess child cleanup for local rclone/ffmpeg helpers) WITHOUT acquiring
    /// the local GPU lock (_inProcessGate / CrossProcessMutex) so local RTX 4070 SUPER stays 100% free.
    /// </summary>
    internal async Task<T> EnqueueCloudAsync<T>(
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

        bool cloudAcquired = false;
        GpuJobContext context = new(this, item);
        try
        {
            await _cloudGate.WaitAsync(item.LinkedCts.Token).ConfigureAwait(false);
            cloudAcquired = true;

            item.State = "working";
            item.Status = "Starting cloud job…";
            item.IsStalledWarning = false;
            item.LastProgressUtc = DateTime.UtcNow;
            NotifyUpdated(item);
            LowbeamLog.Job("CloudJobStart", $"{name} | {detail}");

            T result = await work(context, item.LinkedCts.Token).ConfigureAwait(false);
            context.MarkCompleted();
            item.State = "done";
            item.IsStalledWarning = false;
            item.ProgressPercent = 100;
            item.ResultPath = resultPathSelector?.Invoke(result);
            item.Status = $"100% · Done ({GpuJobContext.FormatDurationShort(context.ElapsedSeconds)}, 0 MB local VRAM)";
            NotifyUpdated(item);
            LowbeamLog.Job("CloudJobDone", $"{name} | {detail} | elapsed={context.ElapsedSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s | out={item.ResultPath ?? "(in-memory)"}");
            return result;
        }
        catch (OperationCanceledException)
        {
            context.MarkCompleted();
            context.KillOwnedProcesses();
            item.State = "stopped";
            item.IsStalledWarning = false;
            item.Status = "Cancelled";
            NotifyUpdated(item);
            LowbeamLog.Job("CloudJobCancelled", $"{name} | {detail} | elapsed={context.ElapsedSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s");
            throw;
        }
        catch (Exception ex)
        {
            context.MarkCompleted();
            context.KillOwnedProcesses();
            item.State = "failed";
            item.IsStalledWarning = false;
            item.Status = $"Failed: {ex.Message}";
            NotifyUpdated(item);
            LowbeamLog.JobFailure("CloudJobFailed", $"{name} | {detail} | elapsed={context.ElapsedSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s", ex: ex);
            throw;
        }
        finally
        {
            context.KillOwnedProcesses();
            context.Dispose();
            if (cloudAcquired)
            {
                _cloudGate.Release();
            }
            item.DisposeTokens();
        }
    }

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
        bool prevInScope = _inGpuJobScope.Value;
        CrossProcessMutexLease? mutexLease = null;
        bool activeIncremented = false;
        GpuJobContext context = new(this, item);

        try
        {
            await _inProcessGate.WaitAsync(item.LinkedCts.Token).ConfigureAwait(false);
            gateAcquired = true;
            _inGpuJobScope.Value = true;

            mutexLease = await CrossProcessMutexLease.AcquireAsync(
                CrossProcessMutexName,
                item.LinkedCts.Token,
                onWaiting: () =>
                {
                    string waitStatus = FormatWaitingHolderStatus();
                    if (!string.Equals(item.Status, waitStatus, StringComparison.Ordinal))
                    {
                        item.Status = waitStatus;
                        NotifyUpdated(item);
                    }
                }).ConfigureAwait(false);

            WriteLockHolder(name, detail);
            item.State = "working";
            item.Status = "Starting…";
            item.IsStalledWarning = false;
            item.LastProgressUtc = DateTime.UtcNow;
            NotifyUpdated(item);
            LowbeamLog.Job("JobStart", $"{name} | {detail}");

            if (Interlocked.Increment(ref _activeCount) == 1)
            {
                BusyChanged?.Invoke(true);
            }
            activeIncremented = true;

            using Timer heartbeat = new(_ => context.TickHeartbeat(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            T result = await work(context, item.LinkedCts.Token).ConfigureAwait(false);
            context.MarkCompleted();
            item.State = "done";
            item.IsStalledWarning = false;
            item.ProgressPercent = 100;
            item.ResultPath = resultPathSelector?.Invoke(result);
            item.Status = $"100% · Done ({GpuJobContext.FormatDurationShort(context.ElapsedSeconds)})";
            NotifyUpdated(item);
            LowbeamLog.Job("JobDone", $"{name} | {detail} | elapsed={context.ElapsedSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}s | out={item.ResultPath ?? "(in-memory)"}");
            return result;
        }
        catch (OperationCanceledException)
        {
            context.MarkCompleted();
            context.KillOwnedProcesses();
            item.State = "stopped";
            item.IsStalledWarning = false;
            item.Status = "Cancelled";
            NotifyUpdated(item);
            LowbeamLog.Job("JobCancelled", $"{name} | {detail} | elapsed={context.ElapsedSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}s");
            throw;
        }
        catch (Exception ex)
        {
            context.MarkCompleted();
            context.KillOwnedProcesses();
            item.State = "failed";
            item.IsStalledWarning = false;
            item.Status = $"Failed: {ex.Message}";
            NotifyUpdated(item);
            LowbeamLog.JobFailure("JobFailed", $"{name} | {detail} | elapsed={context.ElapsedSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}s", ex: ex);
            throw;
        }
        finally
        {
            context.KillOwnedProcesses();
            context.Dispose();
            if (activeIncremented && Interlocked.Decrement(ref _activeCount) == 0)
            {
                BusyChanged?.Invoke(false);
            }

            ClearLockHolder();
            mutexLease?.Dispose();
            if (gateAcquired)
            {
                _inGpuJobScope.Value = prevInScope;
                _inProcessGate.Release();
            }
            item.DisposeTokens();
        }
    }

    private sealed class CrossProcessMutexLease : IDisposable
    {
        private readonly ManualResetEventSlim _releaseSignal = new(false);
        private int _disposed;

        private CrossProcessMutexLease()
        {
        }

        internal static Task<CrossProcessMutexLease> AcquireAsync(
            string mutexName, CancellationToken cancellationToken, Action? onWaiting = null)
        {
            TaskCompletionSource<CrossProcessMutexLease> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CrossProcessMutexLease lease = new();
            Thread owner = new(() =>
            {
                Mutex? mutex = null;
                bool acquired = false;
                int waitLoops = 0;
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
                        if (!acquired)
                        {
                            waitLoops++;
                            if (waitLoops == 2 || waitLoops % 10 == 0)
                            {
                                try { onWaiting?.Invoke(); } catch { }
                            }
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
        Queue<string> errTail = new(24);
        Task drainErr = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false)) is not null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (errTail.Count >= 24) errTail.Dequeue();
                    errTail.Enqueue(line.Trim());
                }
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
            if (process.ExitCode != 0)
            {
                LowbeamLog.JobFailure("FFmpeg", $"{statusLabel} exited with code {process.ExitCode}", string.Join(" | ", errTail.TakeLast(8)));
            }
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
