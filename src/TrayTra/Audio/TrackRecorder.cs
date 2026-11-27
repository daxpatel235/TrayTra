using NAudio.CoreAudioApi;
using NAudio.Wave;
using Serilog;
using TrayTra.Core.Recording;

namespace TrayTra.Audio;

internal enum CaptureKind
{
    /// <summary>A microphone (capture endpoint).</summary>
    Microphone,
    /// <summary>What an output device plays (WASAPI loopback of a render endpoint).</summary>
    Loopback,
}

/// <summary>
/// Records one audio source straight to a WAV file on disk with NAudio 3's <see cref="WasapiRecorder"/>.
/// <list type="bullet">
/// <item>Format: 16 kHz, mono, 16-bit — what the speech models use (≈ 115 MB per hour). Windows' audio
/// engine converts from the device format (shared-mode auto-convert); no resampling happens here.</item>
/// <item>Nothing accumulates in RAM, so any length works; the WAV header is refreshed every couple of
/// seconds so a crash still leaves a usable file.</item>
/// <item>Timeline: the track follows a shared <see cref="RecordingClock"/>. Gaps (loopback while nothing
/// plays, a device switch) are filled with silence (<see cref="TrackTimeline"/>), so in Both mode the
/// mic and device tracks stay aligned and timestamps stay right.</item>
/// <item>Windows default devices are followed: the mic via automatic stream routing, the output by
/// re-opening loopback on the new default when it changes (headphones plugged in, Bluetooth).</item>
/// <item>Privacy: a device is open only between <see cref="OpenAsync"/>/<see cref="ResumeAsync"/> and
/// <see cref="Pause"/>/<see cref="Stop"/>. Paused means the device is released.</item>
/// </list>
/// Lifecycle (driven by RecordingController): OpenAsync → Arm → [Pause → ResumeAsync → Arm]* → Stop.
/// </summary>
internal sealed class TrackRecorder : IDisposable
{
    public static readonly WaveFormat FileFormat = new(16000, 16, 1);

    /// <summary>RMS below this (≈ −45 dBFS) counts as silence for auto-stop.</summary>
    private const double SilenceRms = 0.0056;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TimerInterval = TimeSpan.FromMilliseconds(250);

    private readonly CaptureKind _kind;
    private readonly string? _deviceId;
    private readonly string _wavPath;
    private readonly RecordingClock _clock;
    private readonly object _sync = new();

    // Guarded by _sync.
    private WasapiRecorder? _recorder;
    private MMDevice? _device;
    private WaveFileWriter? _writer;
    private FileStream? _stream;
    private bool _armed;       // audio is being written (data before Arm / while paused is dropped)
    private bool _writeFailed; // a disk write failed: nothing more is written (see WriteFailedLocked)
    private bool _wantCapture;  // false while paused or stopped: a late device open is undone at once
    private long _bytesWritten;
    private DateTime _lastFlush;

    private readonly byte[] _zeros = new byte[6400];
    private MMDeviceEnumerator? _notifyEnumerator;
    private MMDeviceNotificationClient? _notify;
    private Timer? _timer;
    private volatile bool _closed;
    private int _switching;
    private long _lastSoundTicks;
    private bool _fallbackReported;

    public TrackRecorder(CaptureKind kind, string? deviceId, string wavPath, RecordingClock clock)
    {
        _kind = kind;
        _deviceId = deviceId;
        _wavPath = wavPath;
        _clock = clock;
    }

    /// <summary>The source stopped and could not be recovered (unplugged, disabled…). Any thread.</summary>
    public event Action<TrackRecorder, Exception>? Faulted;
    /// <summary>Loopback moved to a new default output (name). Any thread.</summary>
    public event Action<TrackRecorder, string>? DeviceSwitched;

    public CaptureKind Kind => _kind;
    public string DeviceName { get; private set; } = "";
    /// <summary>The chosen device was missing, so the Windows default is used.</summary>
    public bool UsedFallbackDevice { get; private set; }

    /// <summary>Length of the track so far (excludes paused time, includes inserted silence).</summary>
    public TimeSpan Recorded => TimeSpan.FromSeconds((double)Interlocked.Read(ref _bytesWritten) / FileFormat.AverageBytesPerSecond);

    /// <summary>Time since the source was last louder than silence.</summary>
    public TimeSpan SinceLastSound => DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastSoundTicks), DateTimeKind.Utc);

    /// <summary>Creates the WAV file and opens the device. Audio is not written until <see cref="Arm"/>.</summary>
    public async Task OpenAsync()
    {
        lock (_sync)
        {
            // Shared for reading: the worker follows this file while it is recorded (live transcription).
            // NAudio 3 does not own a stream passed in: Stop() disposes it after the writer.
            _stream = new FileStream(_wavPath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 16 * 1024);
            _writer = new WaveFileWriter(_stream, FileFormat);
            _writer.Flush(); // the header goes to disk now: a live job may open the file right away
            _lastFlush = DateTime.UtcNow;
            _wantCapture = true;
        }
        Interlocked.Exchange(ref _lastSoundTicks, DateTime.UtcNow.Ticks);

        await OpenCaptureAsync();

        if (_kind == CaptureKind.Loopback && _deviceId is null)
            SubscribeDefaultOutputChanges();
        _timer = new Timer(_ => OnTimer(), null, TimerInterval, TimerInterval);
    }

    /// <summary>Starts writing. Called for all tracks at the same moment, just before the clock starts.</summary>
    public void Arm()
    {
        lock (_sync)
            _armed = _writer is not null;
    }

    /// <summary>
    /// Pauses: fills the track up to the (already stopped) clock and releases the device.
    /// </summary>
    public void Pause()
    {
        lock (_sync)
        {
            if (_writer is null)
                return;
            if (_armed)
                FillGapLocked(exact: true);
            _armed = false;
            _wantCapture = false;
            _writer.Flush();
        }
        CloseCapture();
        Log.Information("{Kind} capture paused (device released)", _kind);
    }

    /// <summary>Re-opens the device after <see cref="Pause"/>; call <see cref="Arm"/> afterwards.</summary>
    public async Task ResumeAsync()
    {
        lock (_sync)
        {
            if (_writer is null || _closed)
                return;
            _wantCapture = true;
        }
        Interlocked.Exchange(ref _lastSoundTicks, DateTime.UtcNow.Ticks);
        await OpenCaptureAsync();
    }

    /// <summary>Releases the device and finalizes the WAV file. Safe to call twice.</summary>
    public void Stop()
    {
        _closed = true;
        lock (_sync)
            _wantCapture = false;

        _timer?.Dispose();
        _timer = null;
        _notify?.Dispose();
        _notify = null;
        _notifyEnumerator?.Dispose();
        _notifyEnumerator = null;

        CloseCapture();

        lock (_sync)
        {
            if (_writer is not null)
            {
                try
                {
                    if (_armed && !_writeFailed)
                        FillGapLocked(exact: true); // every track ends exactly on the clock
                }
                catch (Exception ex) when (IsWriteError(ex)) { Log.Warning(ex, "{Kind}: could not pad the end of the recording", _kind); }
                _armed = false;
                Log.Information("{Kind} capture closed; {Seconds:F1} s recorded", _kind, Recorded.TotalSeconds);
                try
                {
                    _writer.Dispose(); // writes the final header
                }
                catch (Exception ex) when (IsWriteError(ex)) { Log.Warning(ex, "{Kind}: could not finalize the WAV header", _kind); }
                finally
                {
                    _writer = null;
                    try { _stream?.Dispose(); } // flushes and closes the file
                    catch (Exception ex) when (IsWriteError(ex)) { Log.Warning(ex, "{Kind}: could not close the WAV file", _kind); }
                    _stream = null;
                }
            }
        }
    }

    private static bool IsWriteError(Exception ex) => ex is IOException or UnauthorizedAccessException or ObjectDisposedException;

    /// <summary>
    /// A disk write failed (disk full, file locked…): stop writing and report it once, so the recording
    /// stops cleanly with what is already on disk instead of crashing a timer or audio thread.
    /// Called inside the lock; returns the exception to raise outside it.
    /// </summary>
    private Exception? WriteFailedLocked(Exception ex)
    {
        if (_writeFailed)
            return null;
        _writeFailed = true;
        Log.Error(ex, "{Kind}: writing the recording failed", _kind);
        return new IOException($"TrayTra couldn't write the recording to disk ({ex.Message}).", ex);
    }

    public void Dispose() => Stop();

    // ───────────────────────────── device handling ─────────────────────────────

    private async Task OpenCaptureAsync()
    {
        var builder = new WasapiRecorderBuilder()
            .WithFormat(FileFormat)
            .WithBufferLength(100)
            .WithMmcssThreadPriority("Audio"); // avoids dropouts when the PC is busy (e.g. transcribing)

        MMDevice? device = _deviceId is null ? null : AudioDevices.TryGetActiveDevice(_deviceId);
        bool fallback = _deviceId is not null && device is null;
        WasapiRecorder recorder;
        string name;

        if (_kind == CaptureKind.Microphone)
        {
            if (device is not null)
            {
                name = device.FriendlyName;
                recorder = builder.WithDevice(device).Build();
            }
            else
            {
                name = AudioDevices.DefaultMicrophoneName()
                    ?? throw new InvalidOperationException("No microphone found. Connect one and try again.");
                recorder = await builder.WithDefaultDeviceStreamRouting().BuildAsync();
            }
        }
        else
        {
            device ??= AudioDevices.TryGetDefaultOutput()
                ?? throw new InvalidOperationException("No speakers or headphones found to record from.");
            name = device.FriendlyName;
            recorder = builder.WithLoopbackCapture().WithDevice(device).Build();
        }

        try
        {
            var fmt = recorder.WaveFormat;
            if (fmt.SampleRate != FileFormat.SampleRate || fmt.Channels != FileFormat.Channels || fmt.BitsPerSample != FileFormat.BitsPerSample)
                throw new NotSupportedException($"{name} can't deliver 16 kHz mono audio (got {fmt}).");

            recorder.DataAvailable += (ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long _, long _) =>
                OnDataAvailable(recorder, buffer, flags);
            recorder.RecordingStopped += (_, e) => OnRecordingStopped(recorder, e);
            recorder.StartRecording();
        }
        catch
        {
            recorder.Dispose();
            device?.Dispose();
            throw;
        }

        bool keep;
        lock (_sync)
        {
            // Paused/stopped meanwhile, or another open (device switch) got there first: undo.
            keep = _wantCapture && !_closed && _recorder is null;
            if (keep)
            {
                _recorder = recorder;
                _device = device;
            }
        }
        if (!keep)
        {
            DisposeCapture(recorder, device);
            return;
        }

        DeviceName = name;
        if (fallback && !_fallbackReported)
        {
            UsedFallbackDevice = true;
            _fallbackReported = true;
        }
        Log.Information("{Kind} capture on {Device} ({Routing}): {Format}", _kind, name,
            _deviceId is null ? "follows Windows default" : fallback ? "chosen device missing, using default" : "fixed device",
            recorder.WaveFormat);
    }

    private void CloseCapture()
    {
        WasapiRecorder? recorder;
        MMDevice? device;
        lock (_sync)
        {
            recorder = _recorder;
            device = _device;
            _recorder = null; // late callbacks from this recorder are ignored from now on
            _device = null;
        }
        if (recorder is not null)
            DisposeCapture(recorder, device);
    }

    private static void DisposeCapture(WasapiRecorder recorder, MMDevice? device)
    {
        try
        {
            if (recorder.CaptureState != CaptureState.Stopped)
                recorder.StopRecording();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error while stopping capture");
        }
        // Joins the capture thread. RecordingStopped is posted to the UI thread and NOT awaited here
        // (that would deadlock when called on the UI thread).
        try { recorder.Dispose(); }
        catch (Exception ex) { Log.Warning(ex, "Error while releasing capture"); }
        device?.Dispose();
    }

    private void SubscribeDefaultOutputChanges()
    {
        try
        {
            _notifyEnumerator = new MMDeviceEnumerator();
            // Not marshalled to a SynchronizationContext: handlers run on an audio-system thread and
            // must return quickly, so the actual switch runs on the thread pool.
            _notify = _notifyEnumerator.CreateNotificationClient(useSynchronizationContext: false);
            _notify.DefaultDeviceChanged += (_, e) =>
            {
                if (e.Flow == DataFlow.Render && e.Role == Role.Multimedia)
                    _ = Task.Run(() => SwitchToDefaultOutputAsync("default output changed"));
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not watch for default output changes");
        }
    }

    /// <summary>Moves loopback capture to the current default output, keeping the same WAV file.</summary>
    private async Task SwitchToDefaultOutputAsync(string why)
    {
        if (_closed || Interlocked.Exchange(ref _switching, 1) == 1)
            return;
        try
        {
            await Task.Delay(300); // let Windows finish switching
            lock (_sync)
            {
                if (_closed || !_wantCapture)
                    return; // paused: ResumeAsync opens the current default anyway
            }
            Log.Information("Loopback: {Why}; re-opening on the new default output", why);
            CloseCapture();
            await OpenCaptureAsync();
            if (!_closed)
                DeviceSwitched?.Invoke(this, DeviceName);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Loopback could not move to the new default output");
            if (!_closed)
                Faulted?.Invoke(this, ex);
        }
        finally
        {
            Interlocked.Exchange(ref _switching, 0);
        }
    }

    // ───────────────────────────── audio ─────────────────────────────

    private void OnDataAvailable(WasapiRecorder from, ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags)
    {
        Exception? failed = null;
        lock (_sync)
        {
            if (_writer is null || !_armed || _writeFailed || from != _recorder || buffer.IsEmpty)
                return;
            try
            {
                FillGapLocked(exact: false);

                if ((flags & AudioClientBufferFlags.Silent) != 0)
                {
                    // WASAPI says: treat this packet as silence whatever the bytes contain.
                    WriteSilenceLocked(buffer.Length);
                }
                else
                {
                    _writer.Write(buffer);
                    _bytesWritten += buffer.Length;
                    double rms = Rms16(buffer);
                    PublishLevel(rms);
                    if (rms > SilenceRms)
                        Interlocked.Exchange(ref _lastSoundTicks, DateTime.UtcNow.Ticks);
                }
                FlushIfDueLocked();
            }
            catch (Exception ex) when (IsWriteError(ex))
            {
                failed = WriteFailedLocked(ex);
            }
        }
        if (failed is not null && !_closed)
            Faulted?.Invoke(this, failed);
    }

    private void OnTimer()
    {
        Exception? failed = null;
        lock (_sync)
        {
            if (_writer is null || !_armed || _writeFailed)
                return;
            try
            {
                FillGapLocked(exact: false); // loopback while nothing plays delivers no packets at all
                FlushIfDueLocked();
            }
            catch (Exception ex) when (IsWriteError(ex))
            {
                failed = WriteFailedLocked(ex);
            }
        }
        if (failed is not null && !_closed)
            Faulted?.Invoke(this, failed);
    }

    private void FillGapLocked(bool exact)
    {
        long n = TrackTimeline.SilenceToInsert(_clock.Elapsed, _bytesWritten, FileFormat.AverageBytesPerSecond, FileFormat.BlockAlign, exact);
        if (n > 0)
            WriteSilenceLocked(n);
    }

    private void WriteSilenceLocked(long count)
    {
        while (count > 0)
        {
            int chunk = (int)Math.Min(count, _zeros.Length);
            _writer!.Write(_zeros, 0, chunk);
            _bytesWritten += chunk;
            count -= chunk;
        }
    }

    private void FlushIfDueLocked()
    {
        if (DateTime.UtcNow - _lastFlush >= FlushInterval)
        {
            _writer!.Flush(); // also rewrites the RIFF/data sizes in the header
            _lastFlush = DateTime.UtcNow;
        }
    }

    internal static double Rms16(ReadOnlySpan<byte> data) =>
        AudioLevel.Rms(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(data));

    // ───────────────────────────── level meter ─────────────────────────────

    private long _levelBits;      // the last packet's RMS (a double's bits), written by the audio thread
    private long _levelAtTicks;   // when it was written

    private void PublishLevel(double rms)
    {
        Interlocked.Exchange(ref _levelBits, BitConverter.DoubleToInt64Bits(rms));
        Interlocked.Exchange(ref _levelAtTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>
    /// How loud the source is right now, 0–1 (see <see cref="AudioLevel.ToMeter"/>). 0 while paused,
    /// and when no audio has arrived for a moment (loopback while nothing plays). Any thread.
    /// </summary>
    public double Level
    {
        get
        {
            long at = Interlocked.Read(ref _levelAtTicks);
            if (!_wantCapture || DateTime.UtcNow.Ticks - at > TimeSpan.TicksPerMillisecond * 300)
                return 0;
            return AudioLevel.ToMeter(BitConverter.Int64BitsToDouble(Interlocked.Read(ref _levelBits)));
        }
    }

    private void OnRecordingStopped(WasapiRecorder from, StoppedEventArgs e)
    {
        bool current;
        lock (_sync)
            current = from == _recorder;
        if (e.Exception is null || _closed || !current)
            return;

        Log.Warning(e.Exception, "{Kind} capture on {Device} stopped unexpectedly", _kind, DeviceName);
        if (_kind == CaptureKind.Loopback && _deviceId is null)
            _ = Task.Run(() => SwitchToDefaultOutputAsync("capture stopped"));
        else
            Faulted?.Invoke(this, e.Exception);
    }
}
