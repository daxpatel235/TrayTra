using TrayTra.Core.Hotkeys;
using TrayTra.Core.Settings;

namespace TrayTra.Tests;

public class RecordingTriggerTests
{
    private static readonly DateTime T0 = new(2026, 11, 20, 21, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Min = TimeSpan.FromSeconds(0.5);
    private const RecorderStatus Idle = RecorderStatus.Idle;
    private const RecorderStatus Rec = RecorderStatus.RecordingThisMode;

    private static DateTime At(double seconds) => T0.AddSeconds(seconds);

    [Fact]
    public void Toggle_press_starts_and_next_press_stops()
    {
        var t = new RecordingTrigger(TriggerBehavior.Toggle, Min);
        Assert.Equal(TriggerAction.Start, t.OnPress(At(0), Idle));
        Assert.Equal(TriggerAction.None, t.OnRelease(At(0.1), Rec));
        Assert.Equal(TriggerAction.Stop, t.OnPress(At(5), Rec));
        Assert.Equal(TriggerAction.None, t.OnRelease(At(5.1), Idle));
    }

    [Fact]
    public void PushToTalk_records_while_held()
    {
        var t = new RecordingTrigger(TriggerBehavior.PushToTalk, Min);
        Assert.Equal(TriggerAction.Start, t.OnPress(At(0), Idle));
        Assert.Equal(TriggerAction.Stop, t.OnRelease(At(3), Rec));
    }

    [Fact]
    public void PushToTalk_press_shorter_than_minimum_is_discarded()
    {
        var t = new RecordingTrigger(TriggerBehavior.PushToTalk, Min);
        Assert.Equal(TriggerAction.Start, t.OnPress(At(0), Idle));
        Assert.Equal(TriggerAction.Discard, t.OnRelease(At(0.3), Rec));
    }

    [Fact]
    public void PushToTalk_exactly_minimum_is_kept()
    {
        var t = new RecordingTrigger(TriggerBehavior.PushToTalk, Min);
        t.OnPress(At(0), Idle);
        Assert.Equal(TriggerAction.Stop, t.OnRelease(At(0.5), Rec));
    }

    [Fact]
    public void Smart_tap_keeps_recording_then_next_press_stops()
    {
        var t = new RecordingTrigger(TriggerBehavior.Smart, Min);
        Assert.Equal(TriggerAction.Start, t.OnPress(At(0), Idle));
        Assert.Equal(TriggerAction.None, t.OnRelease(At(0.2), Rec)); // tap → toggle mode
        Assert.Equal(TriggerAction.Stop, t.OnPress(At(10), Rec));
        Assert.Equal(TriggerAction.None, t.OnRelease(At(10.1), Idle));
    }

    [Fact]
    public void Smart_hold_acts_like_push_to_talk()
    {
        var t = new RecordingTrigger(TriggerBehavior.Smart, Min);
        t.OnPress(At(0), Idle);
        Assert.Equal(TriggerAction.Stop, t.OnRelease(At(2), Rec));
    }

    [Fact]
    public void Press_while_another_mode_records_is_busy()
    {
        var t = new RecordingTrigger(TriggerBehavior.PushToTalk, Min);
        Assert.Equal(TriggerAction.Busy, t.OnPress(At(0), RecorderStatus.RecordingOtherMode));
        Assert.Equal(TriggerAction.None, t.OnRelease(At(2), RecorderStatus.RecordingOtherMode));
    }

    [Fact]
    public void Key_auto_repeat_is_ignored()
    {
        var t = new RecordingTrigger(TriggerBehavior.Toggle, Min);
        Assert.Equal(TriggerAction.Start, t.OnPress(At(0), Idle));
        Assert.Equal(TriggerAction.None, t.OnPress(At(0.5), Rec));
        Assert.Equal(TriggerAction.None, t.OnPress(At(1.0), Rec));
    }

    [Fact]
    public void PushToTalk_press_stops_a_recording_started_from_the_menu()
    {
        var t = new RecordingTrigger(TriggerBehavior.PushToTalk, Min);
        Assert.Equal(TriggerAction.Stop, t.OnPress(At(0), Rec));
        Assert.Equal(TriggerAction.None, t.OnRelease(At(1), Idle)); // release must not start/stop anything
    }

    [Fact]
    public void Release_after_recording_already_stopped_does_nothing()
    {
        // e.g. auto-stop on max length fired while the key was still held
        var t = new RecordingTrigger(TriggerBehavior.PushToTalk, Min);
        t.OnPress(At(0), Idle);
        Assert.Equal(TriggerAction.None, t.OnRelease(At(60), Idle));
    }

    [Fact]
    public void Reset_forgets_a_held_key()
    {
        var t = new RecordingTrigger(TriggerBehavior.PushToTalk, Min);
        t.OnPress(At(0), Idle);
        t.Reset();
        Assert.Equal(TriggerAction.None, t.OnRelease(At(2), Rec));
        Assert.Equal(TriggerAction.Start, t.OnPress(At(3), Idle));
    }
}
