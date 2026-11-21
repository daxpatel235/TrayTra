using TrayTra.Core.Settings;

namespace TrayTra.Core.Hotkeys;

public enum TriggerAction
{
    None,
    /// <summary>Start recording in this trigger's mode.</summary>
    Start,
    /// <summary>Stop and transcribe.</summary>
    Stop,
    /// <summary>Stop and throw the audio away (push-to-talk press was too short).</summary>
    Discard,
    /// <summary>Another mode is already recording; the press is ignored (caller shows a notice).</summary>
    Busy,
}

/// <summary>What the recorder is doing, as seen by one trigger.</summary>
public enum RecorderStatus { Idle, RecordingThisMode, RecordingOtherMode }

/// <summary>
/// Turns shortcut presses/releases for ONE recording mode into start/stop decisions according to
/// <see cref="TriggerBehavior"/>. Pure logic with an injected clock value, so it is unit-tested.
/// </summary>
public sealed class RecordingTrigger
{
    private bool _pressed;
    private DateTime _pressedAt;
    private bool _startedByThisPress;

    public RecordingTrigger(TriggerBehavior behavior, TimeSpan minHold)
    {
        Behavior = behavior;
        MinHold = minHold;
    }

    public TriggerBehavior Behavior { get; set; }

    /// <summary>Push-to-talk: shorter holds are discarded. Smart: shorter holds count as a tap (toggle).</summary>
    public TimeSpan MinHold { get; set; }

    public TriggerAction OnPress(DateTime now, RecorderStatus status)
    {
        if (_pressed)
            return TriggerAction.None; // key auto-repeat
        _pressed = true;
        _pressedAt = now;
        _startedByThisPress = false;

        switch (status)
        {
            case RecorderStatus.RecordingOtherMode:
                return TriggerAction.Busy;
            case RecorderStatus.RecordingThisMode:
                // In every behavior a press while recording ends the recording
                // (e.g. a push-to-talk mode that was started from the tray menu).
                return TriggerAction.Stop;
            default:
                _startedByThisPress = true;
                return TriggerAction.Start;
        }
    }

    public TriggerAction OnRelease(DateTime now, RecorderStatus status)
    {
        if (!_pressed)
            return TriggerAction.None;
        _pressed = false;

        if (!_startedByThisPress || status != RecorderStatus.RecordingThisMode)
            return TriggerAction.None;
        _startedByThisPress = false;

        bool shortPress = now - _pressedAt < MinHold;
        return Behavior switch
        {
            TriggerBehavior.Toggle => TriggerAction.None,
            TriggerBehavior.PushToTalk => shortPress ? TriggerAction.Discard : TriggerAction.Stop,
            TriggerBehavior.Smart => shortPress ? TriggerAction.None : TriggerAction.Stop, // tap keeps recording
            _ => TriggerAction.None,
        };
    }

    /// <summary>Forget a half-finished press (e.g. shortcuts were paused while a key was held).</summary>
    public void Reset() => _pressed = _startedByThisPress = false;
}
