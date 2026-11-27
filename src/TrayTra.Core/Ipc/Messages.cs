using System.Text.Json.Serialization;
using TrayTra.Core.Settings;

namespace TrayTra.Core.Ipc;

// Messages exchanged between TrayTra.exe (pipe server) and the Python transcription worker (pipe client, src/TrayTra.Worker/traytra_worker/messages.py).
// Wire format: one JSON object per line (UTF-8), discriminated by "type".
//
//   tray → worker : start-job, finish-job, cancel-job, exit
//   worker → tray : hello, progress, job-done, job-failed, job-cancelled, idle
//
// Live jobs ("transcribe while recording"): start-job is sent with Live=true when a recording starts;
// the worker follows the growing WAV files. finish-job = the recording stopped (files complete),
// cancel-job = it was discarded (the worker closes the files and answers job-cancelled).
//
// Idle protocol: when the worker has been idle for its timeout it sends "idle" and keeps waiting.
// The tray answers with "exit" (nothing queued) or "start-job" (a job arrived meanwhile).
// The worker never exits on its own while connected, so no job can be lost in a race.

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(StartJobMessage), "start-job")]
[JsonDerivedType(typeof(FinishJobMessage), "finish-job")]
[JsonDerivedType(typeof(CancelJobMessage), "cancel-job")]
[JsonDerivedType(typeof(ExitMessage), "exit")]
[JsonDerivedType(typeof(HelloMessage), "hello")]
[JsonDerivedType(typeof(ProgressMessage), "progress")]
[JsonDerivedType(typeof(JobDoneMessage), "job-done")]
[JsonDerivedType(typeof(JobFailedMessage), "job-failed")]
[JsonDerivedType(typeof(JobCancelledMessage), "job-cancelled")]
[JsonDerivedType(typeof(IdleMessage), "idle")]
public abstract record PipeMessage;

public sealed record StartJobMessage(TranscriptionJob Job) : PipeMessage;
public sealed record FinishJobMessage(string JobId) : PipeMessage;
public sealed record CancelJobMessage(string JobId) : PipeMessage;
public sealed record ExitMessage : PipeMessage;

public sealed record HelloMessage(int ProcessId, string Version) : PipeMessage;
/// <param name="Fraction">0..1 overall progress of the job.</param>
public sealed record ProgressMessage(string JobId, double Fraction, string Stage) : PipeMessage;
public sealed record JobDoneMessage(string JobId, TranscriptionResult Result) : PipeMessage;
public sealed record JobFailedMessage(string JobId, string Error) : PipeMessage;
public sealed record JobCancelledMessage(string JobId) : PipeMessage;
public sealed record IdleMessage : PipeMessage;

/// <summary>Everything the worker needs to transcribe one recording. The worker never reads settings.json.</summary>
public sealed record TranscriptionJob
{
    public required string JobId { get; init; }
    public required RecordingMode Mode { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required IReadOnlyList<AudioTrack> Tracks { get; init; }
    public required TranscriptLanguage Language { get; init; }
    public required Models.ModelSpecInfo Model { get; init; }
    /// <summary>Folder containing the model files named in <see cref="Model"/>.</summary>
    public required string ModelDir { get; init; }
    public required string VadModelPath { get; init; }
    public double VadThreshold { get; init; } = 0.5;
    public int NumThreads { get; init; } = 4;
    /// <summary>The recording is still running: follow the WAV files until finish-job.</summary>
    public bool Live { get; init; }
    /// <summary>Custom words: fixes applied to the recognized text (see <see cref="Text.CustomWords"/>).</summary>
    public IReadOnlyList<Text.TextRule> Corrections { get; init; } = Array.Empty<Text.TextRule>();
    public required OutputSpec Output { get; init; }
}

/// <param name="Label">Speaker label used in merged output, e.g. "Me" or "Device".</param>
/// <param name="Source">What was captured: <see cref="RecordingMode.Mic"/> or <see cref="RecordingMode.Device"/>.</param>
public sealed record AudioTrack(string Label, string WavPath, RecordingMode Source = RecordingMode.Mic);

public sealed record OutputSpec
{
    public required string Folder { get; init; }
    public required string FileNamePattern { get; init; }
    public bool IncludeHeader { get; init; }
    public TimestampMode Timestamps { get; init; }
    public TextLayout Layout { get; init; }
    /// <summary>Also write subtitles (.srt) with the same name as the .txt.</summary>
    public bool WriteSrt { get; init; }
}

public sealed record TranscriptionResult
{
    /// <summary>Path of the saved .txt, or null when no speech was found (nothing is written).</summary>
    public string? OutputPath { get; init; }
    /// <summary>Path of the subtitles, when they were asked for and written.</summary>
    public string? SrtPath { get; init; }
    /// <summary>The words only (no header or timestamps), for pasting into another app.</summary>
    public string Text { get; init; } = "";
    public string Preview { get; init; } = "";
    public double AudioSeconds { get; init; }
    public double ElapsedSeconds { get; init; }
    public int SegmentCount { get; init; }
}
