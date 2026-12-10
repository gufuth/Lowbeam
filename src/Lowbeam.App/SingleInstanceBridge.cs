using System.IO;
using System.IO.Pipes;
using System.Text;

namespace Lowbeam.App;

internal sealed class SingleInstanceBridge : IDisposable
{
    internal const string DefaultMutexName = @"Local\Lowbeam.SingleInstance.Mutex";
    internal const string DefaultPipeName = "Lowbeam.SingleInstance.Pipe";

    private readonly string _mutexName;
    private readonly string _pipeName;
    private readonly object _batchLock = new();
    private readonly List<string> _pendingPaths = [];
    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _listenCts;
    private CancellationTokenSource? _debounceCts;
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

    internal void StartListening(Action<IReadOnlyList<string>> onBatch)
    {
        _onBatch = onBatch;
        _listenCts?.Cancel();
        _listenCts = new CancellationTokenSource();
        _ = Task.Run(() => ListenLoopAsync(_listenCts.Token));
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
                using StreamReader reader = new(server, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
                List<string> received = [];
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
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
                break;
            }
            catch
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    private void EnqueueAndScheduleFlush(IReadOnlyList<string> paths)
    {
        CancellationTokenSource debounce;
        lock (_batchLock)
        {
            _pendingPaths.AddRange(paths);
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            debounce = _debounceCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(220, debounce.Token).ConfigureAwait(false);
                List<string> batch;
                lock (_batchLock)
                {
                    batch = [.. _pendingPaths];
                    _pendingPaths.Clear();
                }
                _onBatch?.Invoke(batch);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public void Dispose()
    {
        _listenCts?.Cancel();
        _listenCts?.Dispose();
        _listenCts = null;
        lock (_batchLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }
        if (_ownsMutex && _mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
        }
        _mutex?.Dispose();
        _mutex = null;
    }
}
