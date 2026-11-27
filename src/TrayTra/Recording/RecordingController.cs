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
    // The transcription job, built once when the recording starts (model resolved then). Stop reuses
    // it, so removing a model or a settings change mid-recording can't leave a live job unfinished.
    private TranscriptionJob? _job;

    // Opening devices is asynchronous (start and resume). A stop/discard that arrives meanwhile
    // (e.g. a very short push-to-talk press) is remembered and applied as soon as the devices are open.
    private bool _busy;
    private enum PendingAction { None, Stop, Discard }
    private PendingAction _pending;

    private readonly ModelStore _models;

    public RecordingController(Dispatcher ui, AppPaths paths, ModelStore models, Func<AppSettings> settings)
    {
        _ui = ui;
        _paths = paths;
        _models = models;
        _settings = settings;
        // Runs only while recording: checks auto-stop rules and refreshes the elapsed time.
        _tick = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => OnTick(), ui);
        _tick.Stop();
    }

    /// <summary>A recording started (devices open). Carries a live job for "transcribe while recording".</summary>
    public event Action<TranscriptionJob>? RecordingStarted;
    /// <summary>A finished recording is ready to transcribe.</summary>
    public event Action<TranscriptionJob>? RecordingFinished;
    /// <summary>A recording was discarded: (job id, session folder). The handler deletes the folder
    /// (after cancelling a live job that may still be reading it).</summary>
    public event Action<string, string>? RecordingDiscarded;
    /// <summary>Recording started/stopped/paused/resumed.</summary>
    public event Action? StateChanged;
    /// <summary>Once per second while recording.</summary>
    public event Action? Tick;
    /// <summary>A message for the user: (kind, title, text). Device changes, fallback device, device lost.</summary>
    public event Action<NotificationKind, string, string>? Notice;

    /// <summary>Why and after how long the last recording stopped (set before <see cref="RecordingFinished"/>).</summary>
    public (StopReason Reason, TimeSpan Length) LastStop { get; private set; }

    public RecordingMode? ActiveMode => _session?.Mode;
    /// <summary>True from the moment a recording starts opening until it is stopped.</summary>
    public bool IsRecording => _session is not null;
    public bool IsPaused { get; private set; }
    /// <summary>Recording time so far (excludes paused time).</summary>
    public TimeSpan Elapsed => _clock?.Elapsed ?? TimeSpan.Zero;
    /// <summary>Temp folder of the recording in progress (never delete it), or null.</summary>
    public string? ActiveSessionDir => _sessionDir;
    /// <summary>Job id of the recording in progress, or null.</summary>
    public string? ActiveJobId => _session?.Id;
    /// <summary>True while the devices are being opened (start or resume).</summary>
    public bool IsOpening => _busy;

    /// <summary>How loud the recording is right now, 0–1: the louder track (mic or device).</summary>
    public double Level => _tracks is { } tracks && !IsPaused ? tracks.Max(t => t.Level) : 0;

    public async Task StartAsync(RecordingMode mode)
    {
        _ui.VerifyAccess();
        if (IsRecording)
            return;

        var s = _settings();
        ResolveModel(s.Transcription.Language); // fails early, before any device opens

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
        var job = BuildJob(manifest, dir);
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
        _job = job;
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
            t.Faulted += (r, ex) => _ui.BeginInvoke(() => OnTrackFaulted(r, ex));
            t.DeviceSwitched += (r, name) => _ui.BeginInvoke(() =>
            {
                if (_tracks?.Contains(r) == true)
                    Notice?.Invoke(NotificationKind.AudioDeviceChanged, "Output changed", $"Now recording the sound of {name}.");
            });
        }
        _tick.Start();
        Log.Information("Recording {Mode} started → {Dir} ({Devices})", mode, dir, string.Join(" + ", tracks.Select(t => t.DeviceName)));

        if (s.Transcription.TranscribeWhileRecording)
            RecordingStarted?.Invoke(job with { Live = true });

        foreach (var t in tracks.Where(t => t.UsedFallbackDevice))
            Notice?.Invoke(NotificationKind.AudioDeviceChanged,
                t.Kind == CaptureKind.Microphone ? "Microphone not found" : "Output device not found",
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
                if (_pending == PendingAction.Discard)
                {
                    _pending = PendingAction.None;
                    Discard(); // the user already chose Cancel: never turn that into a saved transcript
                }
                else
                {
                    _lostDevice = ex.Message;
                    Stop(StopReason.DeviceLost);
                }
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
        var job = _job!;
        var elapsed = FinishTracks();

        session.State = SessionState.Queued;
        session.StoppedAt = DateTimeOffset.Now;
        try { session.Save(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only the recovery note; the audio is closed and the job below still runs.
            Log.Warning(ex, "Could not update session.json for {Id}", session.Id);
        }
        Log.Information("Recording {Id} stopped ({Reason}), {Seconds:F1} s", session.Id, reason, elapsed.TotalSeconds);
        LastStop = (reason, elapsed);

        // Silence and maximum length are reported by the tray with its "Recording stopped" notification.
        if (reason == StopReason.DeviceLost)
        {
            Notice?.Invoke(NotificationKind.Always, _lostDevice is null ? "Audio device disconnected" : "Audio device problem",
                (_lostDevice is null ? "" : _lostDevice + "\n") + "What was recorded is saved and being transcribed.");
        }

        StateChanged?.Invoke();
        RecordingFinished?.Invoke(job);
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
        if (_tracks is null || _sessionDir is null || _session is null)
            return;
        var dir = _sessionDir;
        var id = _session.Id;
        FinishTracks();
        Log.Information("Recording {Id} discarded", id);
        if (RecordingDiscarded is { } handler)
            handler(id, dir);
        else
            TryDelete(dir);
        StateChanged?.Invoke();
    }

    /// <summary>The installed model for a language (and the voice detector), or a clear error.</summary>
    private CatalogModel ResolveModel(TranscriptLanguage language)
    {
        if (!_models.IsVadInstalled)
            throw new InvalidOperationException("The voice detection model is missing. Download it in Settings → Models.");
        return _models.InstalledFor(language) ?? throw new InvalidOperationException(
            $"No {LanguageNames.Describe(language)} model is installed. Download one in Settings → Models, or choose another language.");
    }

    /// <summary>Builds the worker job from the current settings.</summary>
    public TranscriptionJob BuildJob(SessionManifest session, string dir, IReadOnlyList<SessionManifest.TrackInfo>? tracks = null)
    {
        var s = _settings();
        var model = ResolveModel(session.Language);
        return new TranscriptionJob
        {
            JobId = session.Id,
            Mode = session.Mode,
            StartedAt = session.StartedAt,
            Tracks = (tracks ?? session.Tracks).Select(t => new AudioTrack(t.Label, Path.Combine(dir, t.FileName), t.Source)).ToList(),
            Language = session.Language,
            Model = model.ToSpec(),
            ModelDir = _models.DirOf(model),
            VadModelPath = _models.VadPath,
            VadThreshold = s.Transcription.VadThreshold,
            NumThreads = s.Transcription.EffectiveCpuThreads,
            Corrections = Core.Text.CustomWords.Parse(s.Transcription.CustomWords),
            Output = new OutputSpec
            {
                Folder = s.Output.Folder,
                FileNamePattern = s.Output.FileNamePattern,
                IncludeHeader = s.Output.IncludeHeader,
                Timestamps = s.Output.Timestamps,
                Layout = s.Output.Layout,
                WriteSrt = s.Output.SaveSrt,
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
        {
            // Each track on its own: one failing (e.g. disk full) must not leave another device open.
            try { t.Dispose(); } // closes the device immediately and finalizes the WAV
            catch (Exception ex) { Log.Error(ex, "Could not close the {Kind} track cleanly", t.Kind); }
        }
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

    private void OnTrackFaulted(TrackRecorder track, Exception? error)
    {
        if (_tracks?.Contains(track) != true)
            return;
        _lostDevice = error is IOException
            ? error.Message // the recording couldn't be written to disk
            : track.Kind == CaptureKind.Microphone
                ? $"The microphone ({track.DeviceName}) was disconnected."
                : $"The output device ({track.DeviceName}) was disconnected.";
        if (_busy)
        {
            if (_pending != PendingAction.Discard) // a pending Cancel stays a Cancel
                _pending = PendingAction.Stop;
        }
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
        _job = null;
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
