using System.IO;
using System.IO.Pipes;
using System.Text;

namespace Lowbeam.App;

internal sealed class SingleInstanceBridge : IDisposable
{
    internal const string DefaultMutexName = @"Local\Lowbeam.ExplorerBurst.Mutex";
    internal const string DefaultPipeName = "Lowbeam.ExplorerBurst.Pipe";

    private readonly string _mutexName;
    private readonly string _pipeName;
    private readonly object _batchLock = new();
    private readonly List<string> _pendingPaths = [];
    private readonly Queue<IReadOnlyList<string>> _readyBatches = new();
    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _listenCts;
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _burstWindowCts;
    private int _burstWindowMs;
    private Action<IReadOnlyList<string>>? _onBatch;

    internal SingleInstanceBridge(string mutexName = DefaultMutexName, string pipeName = DefaultPipeName)
    {
        _mutexName = mutexName;
        _pipeName = pipeName;
    }

    internal bool TryAcquirePrimary()
    {
        _mutex = new Mutex(initiallyOwned: true, _mutexName, out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            _mutex.Dispose();
            _mutex = null;
        }
        return createdNew;
    }

    internal void StartListening(Action<IReadOnlyList<string>>? onBatch = null, int burstWindowMs = 650)
    {
        CancellationToken listenCt;
        lock (_batchLock)
        {
            _onBatch = onBatch;
            _burstWindowMs = burstWindowMs;
            _listenCts?.Cancel();
            _listenCts?.Dispose();
            _listenCts = new CancellationTokenSource();
            listenCt = _listenCts.Token;
        }
        _ = Task.Run(() => ListenLoopAsync(listenCt));
        if (burstWindowMs > 0)
        {
            ScheduleBurstWindowClose(burstWindowMs);
        }
    }

    internal void AttachBatchHandler(Action<IReadOnlyList<string>> onBatch)
    {
        List<IReadOnlyList<string>> queued = [];
        lock (_batchLock)
        {
            _onBatch = onBatch;
            while (_readyBatches.Count > 0)
            {
                queued.Add(_readyBatches.Dequeue());
            }
        }
        foreach (IReadOnlyList<string> batch in queued)
        {
            onBatch(batch);
        }
    }

    private void ScheduleBurstWindowClose(int delayMs)
    {
        CancellationToken burstCt;
        lock (_batchLock)
        {
            _burstWindowCts?.Cancel();
            _burstWindowCts?.Dispose();
            _burstWindowCts = new CancellationTokenSource();
            burstCt = _burstWindowCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, burstCt).ConfigureAwait(false);
                ReleaseBurstWindow();
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    internal void ReleaseBurstWindow()
    {
        List<string>? remaining = null;
        lock (_batchLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
            _burstWindowCts?.Cancel();
            _burstWindowCts?.Dispose();
            _burstWindowCts = null;

            if (_pendingPaths.Count > 0)
            {
                remaining = [.. _pendingPaths];
                _pendingPaths.Clear();
            }

            _listenCts?.Cancel();
            _listenCts?.Dispose();
            _listenCts = null;

            _ownsMutex = false;
            _mutex?.Dispose();
            _mutex = null;
        }

        if (remaining is { Count: > 0 })
        {
            DispatchOrQueueBatch(remaining);
        }
    }

    private void DispatchOrQueueBatch(IReadOnlyList<string> batch)
    {
        Action<IReadOnlyList<string>>? handler;
        lock (_batchLock)
        {
            handler = _onBatch;
            if (handler is null)
            {
                _readyBatches.Enqueue(batch);
                return;
            }
        }
        handler(batch);
    }

    internal static bool SendPaths(IEnumerable<string> paths, string pipeName = DefaultPipeName, int timeoutMs = 2000)
    {
        try
        {
            using NamedPipeClientStream client = new(".", pipeName, PipeDirection.Out);
            client.Connect(timeoutMs);
            using StreamWriter writer = new(client, new UTF8Encoding(false), leaveOpen: false);
            bool wroteAny = false;
            foreach (string path in paths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    writer.WriteLine(path);
                    wroteAny = true;
                }
            }
            if (!wroteAny)
            {
                writer.WriteLine(string.Empty);
            }
            writer.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using NamedPipeServerStream server = new(
                    _pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using CancellationTokenSource readCts = new(TimeSpan.FromSeconds(2));
                using StreamReader reader = new(server, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
                List<string> received = [];
                while (await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false) is { } line)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        received.Add(line);
                    }
                }
                EnqueueAndScheduleFlush(received);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
            }
            catch
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                try
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private void EnqueueAndScheduleFlush(IReadOnlyList<string> paths)
    {
        CancellationToken debounceCt;
        int burstExtendMs;
        lock (_batchLock)
        {
            _pendingPaths.AddRange(paths);
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            debounceCt = _debounceCts.Token;
            burstExtendMs = _burstWindowMs > 0 ? Math.Max(300, _burstWindowMs / 2) : 0;
        }

        if (burstExtendMs > 0)
        {
            ScheduleBurstWindowClose(burstExtendMs);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(220, debounceCt).ConfigureAwait(false);
                List<string> batch;
                lock (_batchLock)
                {
                    batch = [.. _pendingPaths];
                    _pendingPaths.Clear();
                }
                if (batch.Count > 0)
                {
                    DispatchOrQueueBatch(batch);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public void Dispose()
    {
        ReleaseBurstWindow();
    }
}
