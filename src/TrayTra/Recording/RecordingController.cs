using System.Windows.Threading;
using Serilog;
using TrayTra.Audio;
using TrayTra.Core;
using TrayTra.Core.Ipc;
using TrayTra.Core.Models;
using TrayTra.Core.Recording;
using TrayTra.Core.Settings;

namespace TrayTra.Recording;

/// <summary>Why a recording ended.</summary>
internal enum StopReason { User, Silence, MaxLength, DeviceLost }

/// <summary>
/// Starts/stops/pauses recordings (one at a time) and turns finished ones into transcription jobs.
/// UI-thread only. Each recording gets its own folder in %LocalAppData%\TrayTra\recording-temp\
/// holding the WAV file(s) and session.json:
/// <list type="bullet">
/// <item>Mic → mic.wav · Device → device.wav (loopback) · Both → both, as two separate tracks that
/// share one start moment and one <see cref="RecordingClock"/>.</item>
/// <item>Pause releases the devices; Resume re-opens them. Paused time is not part of the recording.</item>
/// </list>
/// </summary>
internal sealed class RecordingController : IDisposable
{
    private readonly Dispatcher _ui;
    private readonly AppPaths _paths;
    private readonly Func<AppSettings> _settings;
    private readonly DispatcherTimer _tick;

    private List<TrackRecorder>? _tracks;
    private RecordingClock? _clock;
    private SessionManifest? _session;
    private string? _sessionDir;
    private string? _lostDevice;

    // Opening devices is asynchronous (start and resume). A stop/discard that arrives meanwhile
    // (e.g. a very short push-to-talk press) is remembered and applied as soon as the devices are open.
    private bool _busy;
    private enum PendingAction { None, Stop, Discard }
    private PendingAction _pending;

    public RecordingController(Dispatcher ui, AppPaths paths, Func<AppSettings> settings)
    {
        _ui = ui;
        _paths = paths;
        _settings = settings;
        // Runs only while recording: checks auto-stop rules and refreshes the elapsed time.
        _tick = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => OnTick(), ui);
        _tick.Stop();
    }

    /// <summary>A finished recording is ready to transcribe.</summary>
    public event Action<TranscriptionJob>? RecordingFinished;
    /// <summary>Recording started/stopped/paused/resumed.</summary>
    public event Action? StateChanged;
    /// <summary>Once per second while recording.</summary>
    public event Action? Tick;
    /// <summary>A message for the user (auto-stop, device lost, fallback device…).</summary>
    public event Action<string, string>? Notice;

    public RecordingMode? ActiveMode => _session?.Mode;
    /// <summary>True from the moment a recording starts opening until it is stopped.</summary>
    public bool IsRecording => _session is not null;
    public bool IsPaused { get; private set; }
    /// <summary>Recording time so far (excludes paused time).</summary>
    public TimeSpan Elapsed => _clock?.Elapsed ?? TimeSpan.Zero;
    /// <summary>Temp folder of the recording in progress (never delete it), or null.</summary>
    public string? ActiveSessionDir => _sessionDir;

    public async Task StartAsync(RecordingMode mode)
    {
        _ui.VerifyAccess();
        if (IsRecording)
            return;

        var s = _settings();
        var model = BuiltInModels.ParakeetV2English;
        if (!BuiltInModels.IsInstalled(_paths.ModelsRoot, model) || !File.Exists(BuiltInModels.VadPath(_paths.ModelsRoot)))
            throw new InvalidOperationException("The English model isn't installed. Run tools\\get-models.ps1, then try again.");

        var started = DateTimeOffset.Now;
        var manifest = new SessionManifest
        {
            Id = SessionManifest.NewId(started, mode),
            Mode = mode,
            StartedAt = started,
            Language = s.Transcription.Language,
            Tracks = SessionManifest.TracksFor(mode, s.Transcription.MicLabel, s.Transcription.DeviceLabel),
        };
        string dir = Path.Combine(_paths.RecordingTempDir, manifest.Id);
        Directory.CreateDirectory(dir);
        manifest.Save(dir);

        var clock = new RecordingClock();
        var tracks = manifest.Tracks.Select(t => t.Source == RecordingMode.Device
                ? new TrackRecorder(CaptureKind.Loopback, s.Audio.OutputDeviceId, Path.Combine(dir, t.FileName), clock)
                : new TrackRecorder(CaptureKind.Microphone, s.Audio.MicrophoneDeviceId, Path.Combine(dir, t.FileName), clock))
            .ToList();

        _tracks = tracks;
        _clock = clock;
        _session = manifest;
        _sessionDir = dir;
        _lostDevice = null;
        IsPaused = false;
        _busy = true;
        _pending = PendingAction.None;
        StateChanged?.Invoke();

        try
        {
            // Open all devices in parallel, then arm them together: the tracks share one start moment.
            await Task.WhenAll(tracks.Select(t => t.OpenAsync()));
        }
        catch
        {
            _busy = false;
            foreach (var t in tracks)
                t.Dispose();
            Detach();
            TryDelete(dir);
            StateChanged?.Invoke();
            throw;
        }

        foreach (var t in tracks)
            t.Arm();
        clock.Start();
        _busy = false;

        foreach (var t in tracks)
        {
            t.Faulted += (r, _) => _ui.BeginInvoke(() => OnTrackFaulted(r));
            t.DeviceSwitched += (r, name) => _ui.BeginInvoke(() =>
            {
                if (_tracks?.Contains(r) == true)
                    Notice?.Invoke("Output changed", $"Now recording the sound of {name}.");
            });
        }
        _tick.Start();
        Log.Information("Recording {Mode} started → {Dir} ({Devices})", mode, dir, string.Join(" + ", tracks.Select(t => t.DeviceName)));

        foreach (var t in tracks.Where(t => t.UsedFallbackDevice))
            Notice?.Invoke(t.Kind == CaptureKind.Microphone ? "Microphone not found" : "Output device not found",
                $"Recording from the Windows default instead: {t.DeviceName}");

        ApplyPending();
    }

    /// <summary>Pause ↔ resume the current recording.</summary>
    public async Task TogglePauseAsync()
    {
        _ui.VerifyAccess();
        if (_tracks is null || _clock is null || _busy)
            return;

        if (!IsPaused)
        {
            _clock.Stop();
            foreach (var t in _tracks)
                t.Pause(); // devices released
            IsPaused = true;
            Log.Information("Recording paused at {Elapsed}", _clock.Elapsed);
            StateChanged?.Invoke();
            return;
        }

        var tracks = _tracks;
        var clock = _clock;
        _busy = true;
        _pending = PendingAction.None;
        StateChanged?.Invoke();
        try
        {
            await Task.WhenAll(tracks.Select(t => t.ResumeAsync()));
        }
        catch (Exception ex)
        {
            _busy = false;
            Log.Warning(ex, "Could not resume recording");
            if (_tracks == tracks)
            {
                _lostDevice = ex.Message;
                Stop(StopReason.DeviceLost);
            }
            return;
        }
        _busy = false;
        if (_tracks != tracks)
            return; // stopped meanwhile

        foreach (var t in tracks)
            t.Arm();
        clock.Start();
        IsPaused = false;
        Log.Information("Recording resumed");
        StateChanged?.Invoke();
        ApplyPending();
    }

    /// <summary>Stops and queues the recording for transcription.</summary>
    public void Stop(StopReason reason = StopReason.User)
    {
        _ui.VerifyAccess();
        if (_busy)
        {
            _pending = PendingAction.Stop;
            return;
        }
        if (_tracks is null || _session is null || _sessionDir is null)
            return;

        var session = _session;
        var dir = _sessionDir;
        var elapsed = FinishTracks();

        session.State = SessionState.Queued;
        session.StoppedAt = DateTimeOffset.Now;
        session.Save(dir);
        Log.Information("Recording {Id} stopped ({Reason}), {Seconds:F1} s", session.Id, reason, elapsed.TotalSeconds);

        switch (reason)
        {
            case StopReason.Silence:
                Notice?.Invoke("Recording stopped", $"No sound for {_settings().Audio.AutoStopSilenceMinutes} min. Transcribing what was recorded.");
                break;
            case StopReason.MaxLength:
                Notice?.Invoke("Recording stopped", "Maximum recording length reached. Transcribing what was recorded.");
                break;
            case StopReason.DeviceLost:
                Notice?.Invoke(_lostDevice is null ? "Audio device disconnected" : "Audio device problem",
                    (_lostDevice is null ? "" : _lostDevice + "\n") + "What was recorded is saved and being transcribed.");
                break;
        }

        StateChanged?.Invoke();
        RecordingFinished?.Invoke(BuildJob(session, dir));
    }

    /// <summary>Stops and deletes the recording (cancel, or a too-short push-to-talk press).</summary>
    public void Discard()
    {
        _ui.VerifyAccess();
        if (_busy)
        {
            _pending = PendingAction.Discard;
            return;
        }
        if (_tracks is null || _sessionDir is null)
            return;
        var dir = _sessionDir;
        FinishTracks();
        TryDelete(dir);
        Log.Information("Recording discarded");
        StateChanged?.Invoke();
    }

    /// <summary>Builds the worker job from the current settings.</summary>
    public TranscriptionJob BuildJob(SessionManifest session, string dir, IReadOnlyList<SessionManifest.TrackInfo>? tracks = null)
    {
        var s = _settings();
        var model = BuiltInModels.ParakeetV2English;
        return new TranscriptionJob
        {
            JobId = session.Id,
            Mode = session.Mode,
            StartedAt = session.StartedAt,
            Tracks = (tracks ?? session.Tracks).Select(t => new AudioTrack(t.Label, Path.Combine(dir, t.FileName), t.Source)).ToList(),
            Language = session.Language,
            Model = model,
            ModelDir = BuiltInModels.ModelDir(_paths.ModelsRoot, model),
            VadModelPath = BuiltInModels.VadPath(_paths.ModelsRoot),
            VadThreshold = s.Transcription.VadThreshold,
            NumThreads = s.Transcription.EffectiveCpuThreads,
            Output = new OutputSpec
            {
                Folder = s.Output.Folder,
                FileNamePattern = s.Output.FileNamePattern,
                IncludeHeader = s.Output.IncludeHeader,
                Timestamps = s.Output.Timestamps,
                Layout = s.Output.Layout,
            },
        };
    }

    // ───────────────────────────── crash recovery ─────────────────────────────

    /// <summary>Unfinished recordings in recording-temp, excluding the active one and <paramref name="queuedDirs"/>.</summary>
    public IReadOnlyList<UnfinishedRecording> FindUnfinished(IEnumerable<string> queuedDirs)
    {
        var exclude = new HashSet<string>(queuedDirs.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        if (_sessionDir is not null)
            exclude.Add(Path.GetFullPath(_sessionDir));
        try
        {
            return SessionRecovery.Find(_paths.RecordingTempDir, exclude);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not scan recording-temp");
            return Array.Empty<UnfinishedRecording>();
        }
    }

    /// <summary>Re-queues an unfinished recording. Folders without audio are deleted. Returns the job, or null.</summary>
    public TranscriptionJob? Recover(UnfinishedRecording rec)
    {
        if (!rec.HasAudio)
        {
            Log.Information("Unfinished recording {Dir} has no audio; deleting it", rec.Dir);
            TryDelete(rec.Dir);
            return null;
        }
        var m = rec.Manifest;
        if (m.State == SessionState.Recording)
        {
            // The app stopped while this was recording (crash or power loss).
            m.State = SessionState.Queued;
            m.StoppedAt ??= DateTimeOffset.Now;
            try { m.Save(rec.Dir); } catch (IOException ex) { Log.Warning(ex, "Could not update {Dir}", rec.Dir); }
        }
        Log.Information("Recovering recording {Id} ({Tracks} track(s))", m.Id, rec.UsableTracks.Count);
        return BuildJob(m, rec.Dir, rec.UsableTracks);
    }

    // ───────────────────────────── shutdown ─────────────────────────────

    /// <summary>Called on quit: finalize the audio so nothing is lost; recovery picks it up next start.</summary>
    public void StopForShutdown()
    {
        if (_tracks is null || _session is null || _sessionDir is null)
            return;
        var session = _session;
        var dir = _sessionDir;
        FinishTracks();
        session.State = SessionState.Queued;
        session.StoppedAt = DateTimeOffset.Now;
        try { session.Save(dir); } catch (IOException ex) { Log.Warning(ex, "Could not save session"); }
        Log.Information("Recording {Id} saved for recovery at shutdown", session.Id);
    }

    /// <summary>Emergency path from the crash handler: just close the WAV files properly.</summary>
    public void EmergencyFinalize()
    {
        try
        {
            _clock?.Stop();
            foreach (var t in _tracks ?? new List<TrackRecorder>())
                t.Stop();
        }
        catch { /* we're already crashing */ }
    }

    // ───────────────────────────── internals ─────────────────────────────

    /// <summary>Stops the clock, closes all devices and WAV files, clears state. Returns the length.</summary>
    private TimeSpan FinishTracks()
    {
        var tracks = _tracks!;
        _clock?.Stop();
        var elapsed = _clock?.Elapsed ?? TimeSpan.Zero;
        Detach();
        foreach (var t in tracks)
            t.Dispose(); // closes the device immediately and finalizes the WAV
        return elapsed;
    }

    private void ApplyPending()
    {
        var pending = _pending;
        _pending = PendingAction.None;
        switch (pending)
        {
            case PendingAction.Stop: Stop(); break;
            case PendingAction.Discard: Discard(); break;
            default: StateChanged?.Invoke(); break;
        }
    }

    private void OnTick()
    {
        if (_tracks is null || _clock is null)
            return;
        var a = _settings().Audio;
        if (!IsPaused && !_busy)
        {
            if (a.MaxLengthMinutes > 0 && _clock.Elapsed >= TimeSpan.FromMinutes(a.MaxLengthMinutes))
            {
                Stop(StopReason.MaxLength);
                return;
            }
            var quiet = _tracks.Min(t => t.SinceLastSound); // any track with sound counts
            if (a.AutoStopSilenceMinutes > 0 && quiet >= TimeSpan.FromMinutes(a.AutoStopSilenceMinutes))
            {
                Stop(StopReason.Silence);
                return;
            }
        }
        Tick?.Invoke();
    }

    private void OnTrackFaulted(TrackRecorder track)
    {
        if (_tracks?.Contains(track) != true)
            return;
        _lostDevice = track.Kind == CaptureKind.Microphone
            ? $"The microphone ({track.DeviceName}) was disconnected."
            : $"The output device ({track.DeviceName}) was disconnected.";
        if (_busy)
            _pending = PendingAction.Stop;
        else
            Stop(StopReason.DeviceLost);
    }

    private void Detach()
    {
        _tick.Stop();
        _tracks = null;
        _clock = null;
        _session = null;
        _sessionDir = null;
        IsPaused = false;
    }

    internal static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (IOException ex) { Log.Warning(ex, "Could not delete {Dir}", dir); }
        catch (UnauthorizedAccessException ex) { Log.Warning(ex, "Could not delete {Dir}", dir); }
    }

    public void Dispose()
    {
        StopForShutdown();
        _tick.Stop();
    }
}
