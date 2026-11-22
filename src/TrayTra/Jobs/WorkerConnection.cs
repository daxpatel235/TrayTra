using System.Diagnostics;
using System.IO.Pipes;
using Serilog;
using TrayTra.Core.Ipc;

namespace TrayTra.Jobs;

/// <summary>
/// One running transcription worker (Python, see <see cref="WorkerLocator"/>) and the named pipe to it.
/// The tray is the pipe server; the pipe is restricted to the current user. Messages and disconnects
/// are reported on a thread-pool thread.
/// </summary>
internal sealed class WorkerConnection : IAsyncDisposable
{
    private readonly Process _launched;
    // The process that actually runs the worker. Usually the same as _launched; with a venv,
    // python.exe is a small launcher that starts the real interpreter as a child, so we track the
    // pid the worker reports in its hello message.
    private readonly Process _worker;
    private readonly MessageChannel _channel;
    private int _disconnected;

    private WorkerConnection(Process launched, Process worker, MessageChannel channel)
    {
        _launched = launched;
        _worker = worker;
        _channel = channel;
    }

    public event Action<PipeMessage>? MessageReceived;
    public event Action? Disconnected;

    public int ProcessId => _worker.Id;

    public static async Task<WorkerConnection> StartAsync(WorkerLaunch launch, int idleTimeoutSeconds, string logLevel)
    {
        if (!File.Exists(launch.FileName))
            throw new FileNotFoundException("The transcription worker is missing. Reinstall TrayTra.", launch.FileName);

        string pipeName = $"TrayTra.Worker.{Environment.ProcessId}.{Guid.NewGuid():N}";
        // Explicit buffers: with the default size (0) a write blocks until the other side reads.
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, inBufferSize: 64 * 1024, outBufferSize: 64 * 1024);

        var psi = new ProcessStartInfo(launch.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = launch.WorkingDirectory,
        };
        foreach (var a in launch.PrefixArgs)
            psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(pipeName);
        psi.ArgumentList.Add("--idle-timeout");
        psi.ArgumentList.Add(idleTimeoutSeconds.ToString());
        psi.ArgumentList.Add("--log-level");
        psi.ArgumentList.Add(logLevel);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        if (launch.FromSource)
            psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the transcription worker.");
        Log.Information("Started worker pid {Pid} ({Exe}{Source})", process.Id, launch.FileName, launch.FromSource ? ", from source" : "");

        try
        {
            // Python start-up plus importing the speech libraries can take a while on a cold disk.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var connect = server.WaitForConnectionAsync(timeout.Token);
            var exited = process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(connect, exited) != connect)
                throw new InvalidOperationException($"The transcription worker exited during startup (code {SafeExitCode(process)}). See the worker log.");
            await connect;

            var channel = new MessageChannel(server);
            if (await channel.ReceiveAsync(timeout.Token) is not HelloMessage hello)
                throw new InvalidOperationException("The transcription worker did not say hello.");

            Process worker = process;
            if (hello.ProcessId != process.Id)
            {
                try { worker = Process.GetProcessById(hello.ProcessId); }
                catch (ArgumentException) { /* already gone; the read loop will report it */ }
            }
            Log.Information("Worker pid {Pid} ready (v{Version})", worker.Id, hello.Version);

            var conn = new WorkerConnection(process, worker, channel);
            _ = conn.ReadLoopAsync();
            return conn;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await server.DisposeAsync();
            throw;
        }
    }

    public Task SendAsync(PipeMessage message) => _channel.SendAsync(message);

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _channel.ReceiveAsync().ConfigureAwait(false) is { } msg)
                MessageReceived?.Invoke(msg);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or System.Text.Json.JsonException)
        {
            Log.Debug(ex, "Worker pipe closed");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Worker pipe reader failed");
        }
        finally
        {
            RaiseDisconnected(); // always: otherwise the current job would wait for an answer forever
        }
    }

    private void RaiseDisconnected()
    {
        if (Interlocked.Exchange(ref _disconnected, 1) == 0)
        {
            Log.Information("Worker pid {Pid} disconnected (exit code {Code})", _worker.Id, SafeExitCode(_worker));
            Disconnected?.Invoke();
        }
    }

    private static string SafeExitCode(Process p)
    {
        try { return p.HasExited ? p.ExitCode.ToString() : "running"; }
        catch (InvalidOperationException) { return "?"; }
        catch (System.ComponentModel.Win32Exception) { return "?"; }
    }

    public void Kill()
    {
        Interlocked.Exchange(ref _disconnected, 1);
        KillProcesses();
    }

    private void KillProcesses()
    {
        foreach (var p in new[] { _worker, _launched })
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    /// <summary>Asks the worker to exit; kills it if it doesn't within a few seconds.</summary>
    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disconnected, 1); // we're closing on purpose; don't report a crash
        try { await _channel.SendAsync(new ExitMessage()).WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException) { }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _worker.WaitForExitAsync(cts.Token);
            await _launched.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Log.Warning("Worker pid {Pid} did not exit; killing it", _worker.Id);
            KillProcesses();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }

        await _channel.DisposeAsync();
        if (!ReferenceEquals(_worker, _launched))
            _worker.Dispose();
        _launched.Dispose();
    }
}
