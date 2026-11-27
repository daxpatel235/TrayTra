namespace TrayTra.Core.Recording;

/// <summary>Turns audio loudness into the 0–1 value the level meters show.</summary>
public static class AudioLevel
{
    /// <summary>Quietest level shown; anything below reads as 0.</summary>
    public const double FloorDb = -60;

    /// <summary>RMS of 16-bit PCM samples, 0–1 (1 = full scale).</summary>
    public static double Rms(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty)
            return 0;
        double sum = 0;
        foreach (short v in samples)
        {
            double x = v / 32768.0;
            sum += x * x;
        }
        return Math.Sqrt(sum / samples.Length);
    }

    /// <summary>Decibels relative to full scale (−∞ for silence, clamped to <see cref="FloorDb"/>).</summary>
    public static double ToDb(double rms) => rms <= 0 ? FloorDb : Math.Max(FloorDb, 20 * Math.Log10(rms));

    /// <summary>
    /// 0–1 on a decibel scale from <see cref="FloorDb"/> to 0 dBFS, which is how loud it sounds: normal
    /// speech into a laptop mic (about −30 dBFS) shows half-way.
    /// </summary>
    public static double ToMeter(double rms) => (ToDb(rms) - FloorDb) / -FloorDb;
}
