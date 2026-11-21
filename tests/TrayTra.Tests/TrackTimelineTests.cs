using TrayTra.Core.Recording;

namespace TrayTra.Tests;

public class TrackTimelineTests
{
    private const int Bps = 32000; // 16 kHz, 16-bit, mono
    private const int Align = 2;

    [Fact]
    public void A_track_within_normal_latency_gets_no_silence()
    {
        // 10 s on the clock, 9.8 s written: 200 ms behind is ordinary packet latency.
        Assert.Equal(0, TrackTimeline.SilenceToInsert(TimeSpan.FromSeconds(10), (long)(9.8 * Bps), Bps, Align));
    }

    [Fact]
    public void Loopback_with_nothing_playing_is_filled_up_to_just_behind_the_clock()
    {
        // 5 s on the clock, nothing written (no audio was playing).
        long insert = TrackTimeline.SilenceToInsert(TimeSpan.FromSeconds(5), 0, Bps, Align);
        Assert.Equal((long)(4.9 * Bps), insert);
    }

    [Fact]
    public void Exact_fill_at_stop_ends_the_track_on_the_clock()
    {
        long written = (long)(9.95 * Bps);
        long insert = TrackTimeline.SilenceToInsert(TimeSpan.FromSeconds(10), written, Bps, Align, exact: true);
        Assert.Equal(10L * Bps, written + insert);
    }

    [Fact]
    public void Silence_is_whole_frames_only()
    {
        long insert = TrackTimeline.SilenceToInsert(TimeSpan.FromSeconds(3.33333), 1, Bps, Align);
        Assert.Equal(0, insert % Align);
        Assert.Equal(1, (1 + insert) % Align); // keeps whatever alignment the writer has
    }

    [Fact]
    public void A_track_ahead_of_the_clock_is_left_alone()
    {
        Assert.Equal(0, TrackTimeline.SilenceToInsert(TimeSpan.FromSeconds(1), 2L * Bps, Bps, Align, exact: true));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(Bps, 0)]
    public void Invalid_formats_insert_nothing(int bps, int align)
    {
        Assert.Equal(0, TrackTimeline.SilenceToInsert(TimeSpan.FromSeconds(10), 0, bps, align));
    }

    [Fact]
    public void Clock_stops_while_paused()
    {
        var clock = new RecordingClock();
        clock.Start();
        Thread.Sleep(30);
        clock.Stop();
        var atPause = clock.Elapsed;
        Thread.Sleep(50);
        Assert.Equal(atPause, clock.Elapsed);
        Assert.False(clock.IsRunning);
    }
}
