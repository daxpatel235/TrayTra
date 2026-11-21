namespace TrayTra.Core.Recording;

/// <summary>
/// Keeps a recorded track on the wall-clock timeline. Pure arithmetic, unit-tested.
/// <para>
/// WASAPI loopback delivers <b>no data at all</b> while nothing is playing, and a device switch or a
/// glitch can drop packets. Without correction the device track would "shrink" and, in Both mode,
/// drift away from the mic track. So whenever a track falls clearly behind the recording clock,
/// silence is inserted to catch up.
/// </para>
/// </summary>
public static class TrackTimeline
{
    /// <summary>Normal packet latency stays well below this; only a larger lag is a real gap.</summary>
    public static readonly TimeSpan MaxLag = TimeSpan.FromMilliseconds(300);

    /// <summary>After filling, stay this far behind the clock so in-flight packets still fit.</summary>
    public static readonly TimeSpan KeepLag = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Bytes of silence to append so a track that has <paramref name="bytesWritten"/> catches up with
    /// <paramref name="clock"/> (recording time, excluding pauses). Returns 0 when the track is on time.
    /// </summary>
    /// <param name="exact">True at pause/stop: fill all the way to the clock so every track ends together.</param>
    public static long SilenceToInsert(TimeSpan clock, long bytesWritten, int bytesPerSecond, int blockAlign, bool exact = false)
    {
        if (bytesPerSecond <= 0 || blockAlign <= 0 || clock <= TimeSpan.Zero)
            return 0;

        long expected = (long)(clock.TotalSeconds * bytesPerSecond);
        long lag = expected - bytesWritten;
        long threshold = exact ? 0 : (long)(MaxLag.TotalSeconds * bytesPerSecond);
        if (lag <= threshold)
            return 0;

        long target = exact ? expected : expected - (long)(KeepLag.TotalSeconds * bytesPerSecond);
        long insert = target - bytesWritten;
        insert -= insert % blockAlign; // whole sample frames only
        return Math.Max(0, insert);
    }
}

/// <summary>A stopwatch that only runs while recording (stopped while paused). Thread-safe reads.</summary>
public sealed class RecordingClock
{
    private readonly System.Diagnostics.Stopwatch _sw = new();
    private readonly object _sync = new();

    public TimeSpan Elapsed { get { lock (_sync) return _sw.Elapsed; } }
    public bool IsRunning { get { lock (_sync) return _sw.IsRunning; } }

    public void Start() { lock (_sync) _sw.Start(); }
    public void Stop() { lock (_sync) _sw.Stop(); }
}
