using NAudio.CoreAudioApi;
using NAudio.Wave;
using Serilog;
using TrayTra.Core.Recording;

namespace TrayTra.Audio;

/// <summary>
/// "Test microphone" in Settings → Audio: opens a microphone only to measure how loud it is. Nothing
/// is written or kept; the device is released on <see cref="Dispose"/>, which the Settings window
/// calls after a few seconds, when the page changes and when it closes.
/// </summary>
internal sealed class MicTester : IDisposable
{
    private WasapiRecorder? _recorder;
    private MMDevice? _device;
    private long _rmsBits, _peakBits, _atTicks;

    public string DeviceName { get; private set; } = "";

    /// <param name="deviceId">The microphone, or null for the Windows default.</param>
    public static async Task<MicTester> StartAsync(string? deviceId)
    {
        var tester = new MicTester();
        try
        {
            var builder = new WasapiRecorderBuilder().WithFormat(TrackRecorder.FileFormat).WithBufferLength(50);
            var device = deviceId is null ? null : AudioDevices.TryGetActiveDevice(deviceId);
            if (device is not null)
            {
                tester._device = device;
                tester.DeviceName = device.FriendlyName;
                tester._recorder = builder.WithDevice(device).Build();
            }
            else
            {
                tester.DeviceName = AudioDevices.DefaultMicrophoneName()
                    ?? throw new InvalidOperationException("No microphone found. Connect one and try again.");
                tester._recorder = await builder.WithDefaultDeviceStreamRouting().BuildAsync();
            }
            tester._recorder.DataAvailable += (ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long _, long _) =>
                tester.OnData(buffer, flags);
            tester._recorder.StartRecording();
            Log.Information("Microphone test on {Device}", tester.DeviceName);
            return tester;
        }
        catch
        {
            tester.Dispose();
            throw;
        }
    }

    private void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags)
    {
        double rms = (flags & AudioClientBufferFlags.Silent) != 0 ? 0 : TrackRecorder.Rms16(buffer);
        Interlocked.Exchange(ref _rmsBits, BitConverter.DoubleToInt64Bits(rms));
        double peak = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _peakBits));
        if (rms > peak)
            Interlocked.Exchange(ref _peakBits, BitConverter.DoubleToInt64Bits(rms));
        Interlocked.Exchange(ref _atTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>Loudness now, 0–1.</summary>
    public double Level =>
        DateTime.UtcNow.Ticks - Interlocked.Read(ref _atTicks) > TimeSpan.TicksPerMillisecond * 300
            ? 0
            : AudioLevel.ToMeter(BitConverter.Int64BitsToDouble(Interlocked.Read(ref _rmsBits)));

    /// <summary>The loudest moment so far, in dBFS.</summary>
    public double PeakDb => AudioLevel.ToDb(BitConverter.Int64BitsToDouble(Interlocked.Read(ref _peakBits)));

    public void Dispose()
    {
        var recorder = Interlocked.Exchange(ref _recorder, null);
        if (recorder is not null)
        {
            try
            {
                if (recorder.CaptureState != CaptureState.Stopped)
                    recorder.StopRecording();
            }
            catch (Exception ex) { Log.Debug(ex, "Stopping the microphone test"); }
            try { recorder.Dispose(); }
            catch (Exception ex) { Log.Debug(ex, "Releasing the microphone test"); }
        }
        Interlocked.Exchange(ref _device, null)?.Dispose();
    }
}
