using System.IO.Pipes;
using TrayTra.Core.Ipc;
using TrayTra.Core.Models;
using TrayTra.Core.Recording;
using TrayTra.Core.Settings;

namespace TrayTra.Tests;

public class IpcTests
{
    private static TranscriptionJob SampleJob() => new()
    {
        JobId = "20261120-214503-mic-ab12",
        Mode = RecordingMode.Mic,
        StartedAt = new DateTimeOffset(2026, 11, 20, 21, 45, 3, TimeSpan.FromHours(5.5)),
        Tracks = new[] { new AudioTrack("Me", @"C:\temp\mic.wav") },
        Language = TranscriptLanguage.English,
        Model = ModelCatalog.BuiltIn.Find("parakeet-v2-en")!.ToSpec(),
        ModelDir = @"C:\ProgramData\TrayTra\models\parakeet-v2-en",
        VadModelPath = @"C:\ProgramData\TrayTra\models\silero-vad\silero_vad.onnx",
        NumThreads = 6,
        Output = new OutputSpec { Folder = @"C:\Users\x\Documents\Transcripts", FileNamePattern = "transcript_{date}_{time}_{mode}", Timestamps = TimestampMode.EveryParagraph },
    };

    [Fact]
    public void Messages_serialize_to_a_single_line_with_type()
    {
        string line = MessageChannel.Serialize(new StartJobMessage(SampleJob()));
        Assert.DoesNotContain('\n', line);
        Assert.StartsWith("{\"type\":\"start-job\"", line);
    }

    [Fact]
    public void Start_job_round_trips()
    {
        var original = SampleJob();
        var back = Assert.IsType<StartJobMessage>(MessageChannel.Deserialize(MessageChannel.Serialize(new StartJobMessage(original))));
        Assert.Equal(original.JobId, back.Job.JobId);
        Assert.Equal(original.StartedAt, back.Job.StartedAt);
        Assert.Equal(original.Tracks.Single(), back.Job.Tracks.Single());
        Assert.Equal(original.Model, back.Job.Model);
        Assert.Equal(TimestampMode.EveryParagraph, back.Job.Output.Timestamps);
    }

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void Every_message_type_round_trips(PipeMessage message)
    {
        var back = MessageChannel.Deserialize(MessageChannel.Serialize(message));
        Assert.Equal(message.GetType(), back!.GetType());
        if (message is not StartJobMessage and not JobDoneMessage)
            Assert.Equal(message, back); // records with value semantics
    }

    public static TheoryData<PipeMessage> AllMessages() => new()
    {
        new HelloMessage(1234, "0.1.0"),
        new ProgressMessage("j1", 0.42, "Transcribing"),
        new JobDoneMessage("j1", new TranscriptionResult { OutputPath = @"C:\a.txt", Preview = "Hello", AudioSeconds = 3, SegmentCount = 1 }),
        new JobFailedMessage("j1", "boom"),
        new IdleMessage(),
        new ExitMessage(),
        new StartJobMessage(SampleJob()),
    };

    [Fact]
    public async Task Channel_exchanges_messages_over_a_real_named_pipe()
    {
        string name = "TrayTra.Tests." + Guid.NewGuid().ToString("N");
        // Same configuration as WorkerConnection (explicit 64 KB buffers).
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 64 * 1024, 64 * 1024);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var step = TimeSpan.FromSeconds(10);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync(5000)).WaitAsync(step);

        await using var tray = new MessageChannel(server);
        await using var worker = new MessageChannel(client);

        await worker.SendAsync(new HelloMessage(42, "1.0.0")).WaitAsync(step);
        Assert.Equal(new HelloMessage(42, "1.0.0"), await tray.ReceiveAsync().WaitAsync(step));

        await tray.SendAsync(new StartJobMessage(SampleJob())).WaitAsync(step);
        Assert.IsType<StartJobMessage>(await worker.ReceiveAsync().WaitAsync(step));

        // Concurrent sends from several threads must not interleave lines. Read while sending:
        // a pipe's buffer is small, so writers block until the reader drains it.
        var reading = Task.Run(async () =>
        {
            for (int i = 0; i < 50; i++)
                Assert.IsType<ProgressMessage>(await tray.ReceiveAsync());
        });
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() => worker.SendAsync(new ProgressMessage("j", i / 50.0, "x"))))).WaitAsync(step);
        await reading.WaitAsync(step);

        await worker.DisposeAsync().AsTask().WaitAsync(step);
        Assert.Null(await tray.ReceiveAsync().WaitAsync(step)); // EOF when the other side goes away
    }

    [Fact]
    public void Session_manifest_round_trips()
    {
        string dir = Path.Combine(Path.GetTempPath(), "TrayTraTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var started = DateTimeOffset.Now;
            var m = new SessionManifest
            {
                Id = SessionManifest.NewId(started, RecordingMode.Mic),
                Mode = RecordingMode.Mic,
                StartedAt = started,
                Tracks = { new SessionManifest.TrackInfo("Me", "mic.wav") },
            };
            m.Save(dir);
            m.State = SessionState.Queued;
            m.Save(dir); // overwrite

            var back = SessionManifest.TryLoad(dir)!;
            Assert.Equal(m.Id, back.Id);
            Assert.Equal(SessionState.Queued, back.State);
            Assert.Equal("mic.wav", back.Tracks.Single().FileName);
            Assert.Matches(@"^\d{8}-\d{6}-mic-[0-9a-f]{4}$", m.Id);
            Assert.Null(SessionManifest.TryLoad(Path.Combine(dir, "nope")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
