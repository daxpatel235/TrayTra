using NAudio.CoreAudioApi;
using Serilog;

namespace TrayTra.Audio;

internal sealed record AudioDeviceInfo(string Id, string Name);

/// <summary>
/// Looks up audio endpoints for menus and recorders. Enumerating does NOT open a device or capture
/// audio — devices are only opened by a recorder while recording.
/// </summary>
internal static class AudioDevices
{
    public static IReadOnlyList<AudioDeviceInfo> ListMicrophones() => List(DataFlow.Capture);

    /// <summary>Speakers / headphones (render endpoints) that Device mode can record from.</summary>
    public static IReadOnlyList<AudioDeviceInfo> ListOutputs() => List(DataFlow.Render);

    public static IReadOnlyList<AudioDeviceInfo> List(DataFlow flow)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var result = new List<AudioDeviceInfo>();
            foreach (var d in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                using (d)
                    result.Add(new AudioDeviceInfo(d.ID, d.FriendlyName));
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not list {Flow} devices", flow);
            return Array.Empty<AudioDeviceInfo>();
        }
    }

    /// <summary>The chosen device if it exists and is active (plugged in, enabled); otherwise null.
    /// The caller disposes the returned device.</summary>
    public static MMDevice? TryGetActiveDevice(string id)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var d = enumerator.GetDevice(id);
            if (d.State == DeviceState.Active)
                return d;
            d.Dispose();
        }
        catch (Exception ex)
        {
            Log.Information(ex, "Microphone {Id} unavailable", id);
        }
        return null;
    }

    /// <summary>Name of the current Windows default microphone, or null when there is none.</summary>
    public static string? DefaultMicrophoneName() => DefaultName(DataFlow.Capture);

    /// <summary>Name of the current Windows default output, or null when there is none.</summary>
    public static string? DefaultOutputName() => DefaultName(DataFlow.Render);

    /// <summary>The current default output device (caller disposes), or null.</summary>
    public static MMDevice? TryGetDefaultOutput()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not query the default output");
            return null;
        }
    }

    private static string? DefaultName(DataFlow flow)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var role = flow == DataFlow.Render ? Role.Multimedia : Role.Console;
            if (!enumerator.HasDefaultAudioEndpoint(flow, role))
                return null;
            using var d = enumerator.GetDefaultAudioEndpoint(flow, role);
            return d.FriendlyName;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not query the default {Flow} device", flow);
            return null;
        }
    }
}
