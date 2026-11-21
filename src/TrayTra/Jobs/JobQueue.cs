using System.Windows.Threading;
using Serilog;
using TrayTra.Core.Ipc;

namespace TrayTra.Jobs;

/// <summary>
/// Transcribes recordings one after another in the transcription worker process. All state lives on the UI thread
/// (pipe events are marshalled there), so there are no locks and no races with the worker's
/// idle/exit handshake. New recordings can start while earlier ones are being transcribed.
/// </summary>
internal sealed class JobQueue : IAsyncDisposable
{
    private readonly Dispatcher _ui;
    private readonly Func<(WorkerLaunch Worker, int IdleSeconds, string LogLevel)> _workerOptions;
    private readonly Queue<TranscriptionJob> _pending = new();

    private WorkerConnection? _worker;
    private TranscriptionJob? _current;
    private TaskCompletionSource<PipeMessage>? _currentOutcome;
    private bool _disposed;

    public JobQueue(Dispatcher ui, Func<(WorkerLaunch, int, string)> workerOptions)
    {
        _ui = ui;
        _workerOptions = workerOptions;
    }

    public event Action<TranscriptionJob, double, string>? Progress;
    public event Action<TranscriptionJob, TranscriptionResult>? Completed;
    public event Action<TranscriptionJob, string>? Failed;
    /// <summary>Busy state or queue length changed.</summary>
    public event Action? Changed;

    public bool IsBusy => _current is not null;
    public int PendingCount => _pending.Count;
    public double CurrentProgress { get; private set; }

    public void Enqueue(TranscriptionJob job)
    {
        _ui.VerifyAccess();
        _pending.Enqueue(job);
        Log.Information("Queued job {JobId} ({Pending} pending)", job.JobId, _pending.Count);
        Changed?.Invoke();
        Pump();
    }

    private void Pump()
    {
        if (_disposed || _current is not null || _pending.Count == 0)
            return;
        _current = _pending.Dequeue();
        CurrentProgress = 0;
        Changed?.Invoke();
        _ = RunCurrentAsync(_current);
    }

    private async Task RunCurrentAsync(TranscriptionJob job)
    {
        try
        {
            PipeMessage outcome;
            try
            {
                outcome = await RunOnWorkerAsync(job);
            }
            catch (WorkerDiedException) when (!_disposed)
            {
                // One retry with a fresh worker covers rare one-off native crashes.
                Log.Warning("Worker died during job {JobId}; retrying once", job.JobId);
                outcome = await RunOnWorkerAsync(job);
            }

            switch (outcome)
            {
                case JobDoneMessage done:
                    Completed?.Invoke(job, done.Result);
                    break;
                case JobFailedMessage failed:
                    Failed?.Invoke(job, failed.Error);
                    break;
            }
        }
        catch (Exception) when (_disposed)
        {
            // App is quitting; the recording stays in recording-temp for recovery.
            Log.Information("Job {JobId} interrupted by shutdown", job.JobId);
        }
        catch (WorkerDiedException)
        {
            Failed?.Invoke(job, "The transcription engine stopped unexpectedly. Your audio was kept.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Job {JobId} could not run", job.JobId);
            Failed?.Invoke(job, ex.Message);
        }
        finally
        {
            _current = null;
            _currentOutcome = null;
            Changed?.Invoke();
            Pump();
        }
    }

    private async Task<PipeMessage> RunOnWorkerAsync(TranscriptionJob job)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_worker is null)
        {
            var (launch, idle, level) = _workerOptions();
            var w = await WorkerConnection.StartAsync(launch, idle, level);
            w.MessageReceived += m => _ui.BeginInvoke(() => OnWorkerMessage(w, m));
            w.Disconnected += () => _ui.BeginInvoke(() => OnWorkerDisconnected(w));
            _worker = w;
        }

        _currentOutcome = new TaskCompletionSource<PipeMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcome = _currentOutcome.Task;
        await _worker.SendAsync(new StartJobMessage(job));
        return await outcome;
    }

    private void OnWorkerMessage(WorkerConnection from, PipeMessage message)
    {
        if (from != _worker)
            return;

        switch (message)
        {
            case ProgressMessage p when _current?.JobId == p.JobId:
                CurrentProgress = p.Fraction;
                Progress?.Invoke(_current, p.Fraction, p.Stage);
                break;

            case JobDoneMessage or JobFailedMessage:
                _currentOutcome?.TrySetResult(message);
                break;

            case IdleMessage:
                // The worker has been idle for its timeout. Let it go unless work is waiting.
                if (_current is null && _pending.Count == 0)
                {
                    Log.Information("Worker idle; letting it exit (model unloaded)");
                    _worker = null;
                    _ = from.DisposeAsync().AsTask();
                }
                break;
        }
    }

    private void OnWorkerDisconnected(WorkerConnection from)
    {
        if (from != _worker)
            return;
        _worker = null;
        _currentOutcome?.TrySetException(new WorkerDiedException());
        _ = from.DisposeAsync().AsTask();
    }

    /// <summary>Synchronous shutdown path (Windows logoff): kill the worker without waiting.</summary>
    public void KillWorkerNow()
    {
        _disposed = true;
        var w = _worker;
        _worker = null;
        w?.Kill();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        var w = _worker;
        _worker = null;
        _currentOutcome?.TrySetException(new WorkerDiedException());
        if (w is not null)
            await w.DisposeAsync();
    }

    private sealed class WorkerDiedException : Exception;
}
