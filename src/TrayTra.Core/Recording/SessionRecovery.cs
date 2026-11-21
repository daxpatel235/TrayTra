namespace TrayTra.Core.Recording;

/// <summary>An unfinished recording found in recording-temp (after a crash, a quit mid-recording or a failed job).</summary>
/// <param name="UsableTracks">Tracks whose WAV file holds audio (header + at least some data).</param>
public sealed record UnfinishedRecording(string Dir, SessionManifest Manifest, IReadOnlyList<SessionManifest.TrackInfo> UsableTracks)
{
    public bool HasAudio => UsableTracks.Count > 0;
}

/// <summary>
/// Finds unfinished recordings for crash recovery (SPEC §3). The worker reads WAV files with stale
/// headers (a crash leaves the RIFF sizes un-updated), so any file with data is usable.
/// </summary>
public static class SessionRecovery
{
    /// <summary>A WAV header is 44 bytes; anything shorter has no audio.</summary>
    public const long MinUsableBytes = 44 + 3200; // header + 0.1 s of 16 kHz mono 16-bit

    /// <param name="exclude">Folders to skip (the recording in progress, jobs already queued).</param>
    public static IReadOnlyList<UnfinishedRecording> Find(string recordingTempDir, ISet<string>? exclude = null)
    {
        var result = new List<UnfinishedRecording>();
        if (!Directory.Exists(recordingTempDir))
            return result;

        foreach (string dir in Directory.GetDirectories(recordingTempDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            if (exclude is not null && exclude.Contains(Path.GetFullPath(dir)))
                continue;
            if (SessionManifest.TryLoad(dir) is not { } manifest)
                continue; // not ours / unreadable: leave it alone
            var usable = manifest.Tracks.Where(t => IsUsable(Path.Combine(dir, t.FileName))).ToList();
            result.Add(new UnfinishedRecording(dir, manifest, usable));
        }
        return result;
    }

    public static bool IsUsable(string wavPath)
    {
        try
        {
            var info = new FileInfo(wavPath);
            return info.Exists && info.Length >= MinUsableBytes;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
