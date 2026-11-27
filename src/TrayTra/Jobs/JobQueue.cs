using System.Windows.Threading;
using Serilog;
using TrayTra.Core.Ipc;

namespace TrayTra.Jobs;

/// <summary>
/// Transcribes recordings one after another in the worker process. All state lives on the UI thread
/// (pipe events are marshalled there), so there are no locks and no races with the worker's
/// idle/exit handshake. New recordings can start while earlier ones are being transcribed.
/// <para>
/// Live jobs ("transcribe while recording") are queued when a recording starts. <see cref="Finish"/>
/// tells the worker the recording stopped; <see cref="Cancel"/> that it was discarded. Either may
/// arrive before the job has reached the worker — it is then applied when the job is sent.
/// </para>
/// </summary>
internal sealed class JobQueue : IAsyncDisposable
{
    private readonly Dispatcher _ui;
    private readonly Func<(WorkerLaunch Worker, int IdleSeconds, string LogLevel)> _workerOptions;
    private readonly List<TranscriptionJob> _pending = new();
    private readonly HashSet<string> _finished = new();   // live jobs whose recording has stopped
    private readonly HashSet<string> _cancelled = new();  // jobs whose recording was discarded

    private WorkerConnection? _worker;
    private TranscriptionJob? _current;
    private Task? _currentStartSent;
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
    /// <summary>The job's recording was discarded; its files are no longer in use.</summary>
    public event Action<TranscriptionJob>? Cancelled;
    /// <summary>Busy state or queue length changed.</summary>
    public event Action? Changed;

    public bool IsBusy => _current is not null;
    /// <summary>The running job follows a recording that is still going on.</summary>
    public bool IsLiveInProgress => _current is { Live: true } c && !_finished.Contains(c.JobId);
    public int PendingCount => _pending.Count;
    public double CurrentProgress { get; private set; }
    /// <summary>Id of the job the worker is on now, or null.</summary>
    public string? CurrentJobId => _current?.JobId;

    public void Enqueue(TranscriptionJob job)
    {
        _ui.VerifyAccess();
        _pending.Add(job);
        Log.Information("Queued job {JobId}{Live} ({Pending} pending)", job.JobId, job.Live ? " (live)" : "", _pending.Count);
        Changed?.Invoke();
        Pump();
    }

    /// <summary>
    /// The recording of a live job stopped. <paramref name="finalJob"/> (built after the stop)
    /// replaces it if it hasn't started yet.
    /// </summary>
    public void Finish(TranscriptionJob finalJob)
    {
        _ui.VerifyAccess();
        string id = finalJob.JobId;
        _finished.Add(id);
        int i = _pending.FindIndex(j => j.JobId == id);
        if (i >= 0)
        {
            _pending[i] = finalJob with { Live = false };
        }
        else if (_current?.JobId == id)
        {
            _ = SignalAsync(new FinishJobMessage(id));
            CurrentProgress = 0;
        }
        Changed?.Invoke();
    }

    /// <summary>The recording was discarded: stop (or never start) its job.</summary>
    public void Cancel(string jobId)
    {
        _ui.VerifyAccess();
        _cancelled.Add(jobId);
        int i = _pending.FindIndex(j => j.JobId == jobId);
        if (i >= 0)
        {
            var job = _pending[i];
            _pending.RemoveAt(i);
            Forget(jobId);
            Cancelled?.Invoke(job);
            Changed?.Invoke();
        }
        else if (_current?.JobId == jobId)
        {
            _ = SignalAsync(new CancelJobMessage(jobId));
        }
    }

    public bool Contains(string jobId) => _current?.JobId == jobId || _pending.Exists(j => j.JobId == jobId);

    private async Task SignalAsync(PipeMessage message)
    {
        try
        {
            // The start-job must be on the wire first (the pipe keeps order from there on). If the
            // job hasn't been sent yet, the flag is applied when it is.
            if (_currentStartSent is not { } sent || _worker is not { } worker)
                return;
            await sent;
            await worker.SendAsync(message);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not send {Message} to the worker", message.GetType().Name);
        }
    }

    private void Pump()
    {
        if (_disposed || _current is not null || _pending.Count == 0)
            return;
        _current = _pending[0];
        _pending.RemoveAt(0);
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
            catch (WorkerDiedException) when (!_disposed && !_cancelled.Contains(job.JobId))
            {
                // One retry with a fresh worker covers rare one-off native crashes. A live job is
                // resent live only if its recording is still going on.
                Log.Warning("Worker died during job {JobId}; retrying once", job.JobId);
                outcome = await RunOnWorkerAsync(job);
            }

            // The outcome is final here: a handler that throws (e.g. the clipboard is busy) must not
            // turn a finished job into a "failed" one after its audio was already cleaned up.
            switch (outcome)
            {
                case JobDoneMessage done:
                    Raise(() => Completed?.Invoke(job, done.Result));
                    break;
                case JobFailedMessage failed:
                    Raise(() => Failed?.Invoke(job, failed.Error));
                    break;
                case JobCancelledMessage:
                    Log.Information("Job {JobId} cancelled", job.JobId);
                    Raise(() => Cancelled?.Invoke(job));
                    break;
            }
        }
        catch (Exception) when (_disposed)
        {
            // App is quitting; the recording stays in recording-temp for recovery.
            Log.Information("Job {JobId} interrupted by shutdown", job.JobId);
        }
        catch (WorkerDiedException) when (_cancelled.Contains(job.JobId))
        {
            Cancelled?.Invoke(job);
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
            Forget(job.JobId);
            _current = null;
            _currentStartSent = null;
            _currentOutcome = null;
            Changed?.Invoke();
            Pump();
        }
    }

    private static void Raise(Action handler)
    {
        try { handler(); }
        catch (Exception ex) { Log.Error(ex, "A job event handler failed"); }
    }

    private async Task<PipeMessage> RunOnWorkerAsync(TranscriptionJob job)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _currentStartSent = null;
        if (_worker is null)
        {
            var (launch, idle, level) = _workerOptions();
            var w = await WorkerConnection.StartAsync(launch, idle, level);
            w.MessageReceived += m => _ui.BeginInvoke(() => OnWorkerMessage(w, m));
            w.Disconnected += () => _ui.BeginInvoke(() => OnWorkerDisconnected(w));
            _worker = w;
        }

        // Discarded while the worker was starting: nothing to do.
        if (_cancelled.Contains(job.JobId))
            return new JobCancelledMessage(job.JobId);

        _currentOutcome = new TaskCompletionSource<PipeMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcome = _currentOutcome.Task;
        // Computed and sent without an await in between, so Finish/Cancel on the UI thread either
        // changes this message or comes after it on the wire.
        var toSend = job with { Live = job.Live && !_finished.Contains(job.JobId) };
        _currentStartSent = _worker.SendAsync(new StartJobMessage(toSend));
        await _currentStartSent;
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

            // Only the running job's own result ends it (a late reply about another job is ignored).
            case JobDoneMessage m when m.JobId == _current?.JobId:
                _currentOutcome?.TrySetResult(message);
                break;
            case JobFailedMessage m when m.JobId == _current?.JobId:
                _currentOutcome?.TrySetResult(message);
                break;
            case JobCancelledMessage m when m.JobId == _current?.JobId:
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

    private void Forget(string jobId)
    {
        _finished.Remove(jobId);
        _cancelled.Remove(jobId);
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
