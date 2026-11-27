using System.Media;
using Serilog;

namespace TrayTra.Platform;

internal enum SoundCue { Start, Stop, Cancel }

/// <summary>
/// Short, soft recording sounds (Settings → Notifications &amp; Sounds). They are made in code: two
/// sine notes with a smooth rise and fall, rising for start, falling for stop, low for cancel. No
/// sound files to ship, and the volume is part of the samples, so it never changes the Windows volume.
/// <para>The start sound plays while the devices are opening, so most of it is over before audio is
/// written (and it is a short tone, not speech); the stop/cancel sounds play after the devices are closed.</para>
/// </summary>
internal static class Sounds
{
    private const int Rate = 44100;
    private static readonly Dictionary<(SoundCue, int), byte[]> Cache = new();
    private static SoundPlayer? _player; // kept alive while it plays

    /// <param name="volume">0–100.</param>
    public static void Play(SoundCue cue, int volume)
    {
        if (volume <= 0)
            return;
        try
        {
            if (!Cache.TryGetValue((cue, volume), out var wav))
                Cache[(cue, volume)] = wav = Build(cue, volume / 100.0);
            _player?.Dispose();
            _player = new SoundPlayer(new MemoryStream(wav, writable: false));
            _player.Play(); // asynchronous
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not play the {Cue} sound", cue);
        }
    }

    private static (double Hz, double Seconds)[] Notes(SoundCue cue) => cue switch
    {
        SoundCue.Start => new[] { (784.0, 0.065), (1175.0, 0.09) },  // G5 → D6, rising
        SoundCue.Stop => new[] { (1175.0, 0.065), (784.0, 0.09) },   // falling
        _ => new[] { (523.0, 0.07), (392.0, 0.11) },                 // C5 → G4, low
    };

    private static byte[] Build(SoundCue cue, double volume)
    {
        // Quieter at the top of the range than a linear scale would be: ears hear loudness logarithmically.
        double amplitude = 0.42 * volume * volume;
        var samples = new List<short>();
        foreach (var (hz, seconds) in Notes(cue))
        {
            int n = (int)(Rate * seconds);
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / Rate;
                double attack = Math.Min(1, t / 0.006);              // 6 ms rise: no click
                double release = Math.Pow(1 - (double)i / n, 1.6);    // smooth fall
                double tone = Math.Sin(2 * Math.PI * hz * t) + 0.18 * Math.Sin(4 * Math.PI * hz * t); // a little warmth
                samples.Add((short)(tone / 1.18 * attack * release * amplitude * short.MaxValue));
            }
        }
        samples.AddRange(new short[Rate / 50]); // 20 ms of silence so the device never cuts the end

        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            int dataBytes = samples.Count * 2;
            w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(dataBytes);
            foreach (short s in samples)
                w.Write(s);
        }
        return ms.ToArray();
    }
}
