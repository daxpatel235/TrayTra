using System.Text.Json;
using System.Text.Json.Nodes;
using TrayTra.Core.Ipc;
using TrayTra.Core.Models;
using TrayTra.Core.Settings;

namespace TrayTra.Tests;

/// <summary>
/// The tray (C#) and the worker (Python) must agree on the pipe JSON. tests/protocol/start-job.json is
/// the shared contract: this test checks the C# side writes exactly it, and
/// src/TrayTra.Worker/tests/test_protocol_contract.py checks Python parses it. The worker→tray lines
/// below are copied from what the Python worker writes.
/// </summary>
public class ProtocolContractTests
{
    private static string GoldenPath([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "..", "protocol", "start-job.json");

    [Fact]
    public void Start_job_is_written_exactly_as_the_shared_contract()
    {
        var job = new TranscriptionJob
        {
            JobId = "20261120-214503-both-ab12",
            Mode = RecordingMode.Both,
            StartedAt = new DateTimeOffset(2026, 11, 20, 21, 45, 3, TimeSpan.FromHours(5.5)),
            Tracks = new[]
            {
                new AudioTrack("Me", @"C:\r\mic.wav", RecordingMode.Mic),
                new AudioTrack("Device", @"C:\r\device.wav", RecordingMode.Device),
            },
            Language = TranscriptLanguage.English,
            Model = ModelCatalog.BuiltIn.Find("parakeet-v2-en")!.ToSpec(),
            ModelDir = @"C:\m\parakeet-v2-en",
            VadModelPath = @"C:\m\silero-vad\silero_vad.onnx",
            VadThreshold = 0.4,
            NumThreads = 6,
            Corrections = TrayTra.Core.Text.CustomWords.Parse(new[] { "TrayTra", "tray tra => TrayTra" }),
            Output = new OutputSpec
            {
                Folder = @"C:\out",
                FileNamePattern = "x_{mode}",
                IncludeHeader = true,
                Timestamps = TimestampMode.EveryLine,
                Layout = TextLayout.Paragraphs,
                WriteSrt = true,
            },
        };

        string line = JsonSerializer.Serialize<PipeMessage>(new StartJobMessage(job), MessageChannel.WireOptions);
        Assert.StartsWith("{\"type\":\"start-job\"", line);
        var actual = JsonNode.Parse(line);
        var expected = JsonNode.Parse(File.ReadAllText(GoldenPath()));
        Assert.True(JsonNode.DeepEquals(expected, actual), $"C# wrote:\n{line}");
    }

    [Theory]
    [InlineData("{\"type\":\"hello\",\"ProcessId\":4242,\"Version\":\"0.2.0\"}", typeof(HelloMessage))]
    [InlineData("{\"type\":\"progress\",\"JobId\":\"j1\",\"Fraction\":0.42,\"Stage\":\"Transcribing\"}", typeof(ProgressMessage))]
    [InlineData("{\"type\":\"job-failed\",\"JobId\":\"j1\",\"Error\":\"Model file missing\"}", typeof(JobFailedMessage))]
    [InlineData("{\"type\":\"idle\"}", typeof(IdleMessage))]
    [InlineData("{\"type\":\"job-cancelled\",\"JobId\":\"j1\"}", typeof(JobCancelledMessage))]
    public void Python_worker_messages_are_understood(string line, Type expectedType)
    {
        var msg = JsonSerializer.Deserialize<PipeMessage>(line, MessageChannel.WireOptions);
        Assert.IsType(expectedType, msg);
    }

    [Fact]
    public void Live_job_signals_are_written_as_the_worker_expects()
    {
        // src/TrayTra.Worker/traytra_worker/messages.py parses exactly these shapes.
        Assert.Equal("{\"type\":\"finish-job\",\"JobId\":\"j1\"}",
            JsonSerializer.Serialize<PipeMessage>(new FinishJobMessage("j1"), MessageChannel.WireOptions));
        Assert.Equal("{\"type\":\"cancel-job\",\"JobId\":\"j1\"}",
            JsonSerializer.Serialize<PipeMessage>(new CancelJobMessage("j1"), MessageChannel.WireOptions));
    }

    [Fact]
    public void Python_job_done_with_unicode_preview_and_no_output_is_understood()
    {
        const string withFile = "{\"type\":\"job-done\",\"JobId\":\"j1\",\"Result\":{\"OutputPath\":\"C:\\\\T\\\\a.txt\",\"SrtPath\":\"C:\\\\T\\\\a.srt\",\"Text\":\"मेरा favourite\\n\\nline\",\"Preview\":\"मेरा favourite…\",\"AudioSeconds\":20.0,\"ElapsedSeconds\":4.4,\"SegmentCount\":2}}";
        var done = Assert.IsType<JobDoneMessage>(JsonSerializer.Deserialize<PipeMessage>(withFile, MessageChannel.WireOptions));
        Assert.Equal(@"C:\T\a.txt", done.Result.OutputPath);
        Assert.Equal(@"C:\T\a.srt", done.Result.SrtPath);
        Assert.Equal("मेरा favourite\n\nline", done.Result.Text);
        Assert.Equal("मेरा favourite…", done.Result.Preview);
        Assert.Equal(2, done.Result.SegmentCount);

        const string noSpeech = "{\"type\":\"job-done\",\"JobId\":\"j1\",\"Result\":{\"OutputPath\":null,\"Preview\":\"\",\"AudioSeconds\":3.0,\"ElapsedSeconds\":0.2,\"SegmentCount\":0}}";
        var none = Assert.IsType<JobDoneMessage>(JsonSerializer.Deserialize<PipeMessage>(noSpeech, MessageChannel.WireOptions));
        Assert.Null(none.Result.OutputPath);
    }
}
