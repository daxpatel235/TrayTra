using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Serilog;
using TrayTra.Audio;
using TrayTra.Core;
using TrayTra.Core.Hotkeys;
using TrayTra.Core.Ipc;
using TrayTra.Core.Models;
using TrayTra.Core.Recording;
using TrayTra.Core.Settings;
using TrayTra.Hotkeys;
using TrayTra.Jobs;
using TrayTra.Platform;
using TrayTra.Recording;
using TriggerAction = TrayTra.Core.Hotkeys.TriggerAction;

namespace TrayTra.Tray;

/// <summary>
/// The app's "main window" is the tray icon: this class owns it and its menu (SPEC §6) and wires
/// shortcuts → recording → transcription jobs → notifications. UI-thread only.
/// </summary>
internal sealed class TrayController : IAsyncDisposable, Settings.ISettingsHost
{
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private readonly AppPaths _paths;
    private readonly SettingsStore _store;
    private readonly Dispatcher _ui;
    private readonly Notifier _notifier;
    private readonly HotkeyManager _hotkeys;
    private readonly RecordingController _recording;
    private readonly JobQueue _jobs;
    private readonly ModelManager _models;
    private readonly Dictionary<RecordingMode, RecordingTrigger> _triggers = new();
    private readonly DispatcherTimer _settingsReloadDebounce;
    private readonly FileSystemWatcher? _settingsWatcher;

    private AppSettings _settings;
    private AppState _state;
    private string? _lastSavedSettingsJson;
    private TaskbarIcon _icon = null!;
    private ContextMenu _menu = null!;

    // Menu items that change at runtime.
    private MenuItem _status = null!, _mic = null!, _device = null!, _both = null!, _pause = null!, _cancel = null!;
    private MenuItem _micList = null!, _captureFrom = null!, _language = null!, _quick = null!, _recent = null!, _pauseAll = null!;
    private MenuItem _unfinished = null!;
    private Separator _recordingSeparator = null!;

    // Session folders of jobs queued or running in this session (not "unfinished").
    private readonly HashSet<string> _queuedDirs = new(StringComparer.OrdinalIgnoreCase);
    // Jobs transcribing a recording that is still going on ("transcribe while recording").
    private readonly HashSet<string> _liveJobs = new();
    // The app that was in front when each recording started (paste into the active window).
    private readonly Dictionary<string, IntPtr> _pasteTargets = new();

    // The floating recording bar, and the stopped recording it follows until its transcript is saved.
    private RecordingPill? _pill;
    private string? _pillJobId;
    private bool _pillJobLive;
    private double _pillProgress;

    public TrayController(AppPaths paths, SettingsStore store, AppSettings settings, Dispatcher ui)
    {
        _paths = paths;
        _store = store;
        _settings = settings;
        _ui = ui;
        _state = AppState.Load(paths.StateFile);

        _notifier = new Notifier(
            path => _ui.BeginInvoke(() => Shell.Open(path)),
            command => _ui.BeginInvoke(() => OnToastCommand(command)));

        _jobs = new JobQueue(ui, () => (
            WorkerLocator.Resolve(AppContext.BaseDirectory),
            _settings.Transcription.WorkerIdleTimeoutSeconds,
            _settings.Advanced.LogLevel));
        _jobs.Changed += RefreshVisuals;
        _jobs.Progress += (job, fraction, _) =>
        {
            if (job.JobId == _pillJobId)
                _pillProgress = fraction;
            RefreshStatus();
        };
        _jobs.Completed += OnJobCompleted;
        _jobs.Failed += OnJobFailed;
        _jobs.Cancelled += OnJobCancelled;

        string version = typeof(TrayController).Assembly.GetName().Version?.ToString(3) ?? "0";
        _models = new ModelManager(new ModelStore(paths.ModelsRoot, ModelCatalog.BuiltIn),
            new ModelDownloader(ModelDownloader.CreateHttpClient(version)));
        _models.DownloadFinished += (m, error) => _ui.BeginInvoke(() => OnModelDownloadFinished(m, error));

        _recording = new RecordingController(ui, paths, _models.Store, () => _settings);
        _recording.StateChanged += RefreshVisuals;
        _recording.Tick += RefreshStatus;
        _recording.Notice += (kind, title, text) => Notify(kind, title, text);
        _recording.RecordingStarted += OnRecordingStarted;
        _recording.RecordingFinished += OnRecordingFinished;
        _recording.RecordingDiscarded += OnRecordingDiscarded;

        _hotkeys = new HotkeyManager(ui);
        _hotkeys.ActionChanged += OnHotkey;

        // Until the Settings window exists (Phase 3), "Settings…" opens settings.json; edits are
        // picked up automatically.
        _settingsReloadDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) => ReloadSettingsFromDisk(), ui);
        _settingsReloadDebounce.Stop();
        try
        {
            Directory.CreateDirectory(paths.RoamingRoot);
            _settingsWatcher = new FileSystemWatcher(paths.RoamingRoot, Path.GetFileName(store.FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            };
            _settingsWatcher.Changed += (_, _) => _ui.BeginInvoke(() => { _settingsReloadDebounce.Stop(); _settingsReloadDebounce.Start(); });
            _settingsWatcher.Renamed += (_, _) => _ui.BeginInvoke(() => { _settingsReloadDebounce.Stop(); _settingsReloadDebounce.Start(); });
            _settingsWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Settings file watcher unavailable");
        }
    }

    public RecordingController Recording => _recording;

    public void Start()
    {
        SaveSettings(); // writes defaults on first run so the file exists to edit
        BuildTrayIcon();
        ApplySettings(showProblems: true);
        RefreshVisuals();
        RunStartupChecks();
    }

    // ───────────────────────────── Tray icon & menu ─────────────────────────────

    private void BuildTrayIcon()
    {
        _menu = new ContextMenu { UseLayoutRounding = true };
        // Menus and submenus are transparent popups (rounded corners, shadow), where Windows can't
        // use ClearType, so the default "Ideal" text looks thin and grey. Display mode snaps glyphs
        // to whole pixels, which makes small text as crisp as native menus. The setting inherits
        // into every submenu popup.
        TextOptions.SetTextFormattingMode(_menu, TextFormattingMode.Display);
        TextOptions.SetTextHintingMode(_menu, TextHintingMode.Fixed);
        _menu.Opened += (_, _) =>
        {
            RefreshMenuOnOpen();
            HoverLift.ApplyToMenuItems(_menu); // items are rebuilt on open
        };
        // After RefreshMenuOnOpen, so the submenus it rebuilds get styled too.
        Glass.AttachToMenu(_menu, () => (_settings.General.GlassEffect, Glass.IsDark(_settings.General.Theme)));

        _status = new MenuItem { StaysOpenOnClick = true, Focusable = false, FontWeight = FontWeights.SemiBold };
        _menu.Items.Add(_status);
        _menu.Items.Add(new Separator());

        _mic = Item("Start Mic", "", () => ToggleFromMenu(RecordingMode.Mic));
        _device = Item("Start Device", "", () => ToggleFromMenu(RecordingMode.Device));
        _both = Item("Start Both", "", () => ToggleFromMenu(RecordingMode.Both));
        _pause = Item("Pause", "", TogglePause);
        _cancel = Item("Cancel && Discard", "", CancelRecording);
        _recordingSeparator = new Separator();
        foreach (var i in new object[] { _mic, _device, _both, _pause, _cancel, _recordingSeparator })
            _menu.Items.Add(i);

        _micList = Item("Microphone", "", null);
        _captureFrom = Item("Capture From", "", null);
        _language = Item("Models", "", null);
        _quick = Item("Quick Toggles", "", null);
        foreach (var i in new[] { _micList, _captureFrom, _language, _quick })
            _menu.Items.Add(i);
        _menu.Items.Add(new Separator());

        _recent = Item("Recent Transcripts", "", null);
        _menu.Items.Add(_recent);
        _unfinished = Item("Unfinished Recordings", "", null);
        _unfinished.Visibility = Visibility.Collapsed;
        _menu.Items.Add(_unfinished);
        _menu.Items.Add(Item("Open Transcripts Folder", "", () => Shell.OpenFolder(_settings.Output.Folder)));
        _menu.Items.Add(new Separator());

        _pauseAll = Item("Pause All Shortcuts", "", () => SetShortcutsPaused(!_hotkeys.Paused));
        _menu.Items.Add(_pauseAll);
        _menu.Items.Add(Item("Settings…", "", () => OpenSettings()));
        var updates = Item("Check for Updates  (Phase 6)", "", () => { });
        updates.IsEnabled = false;
        _menu.Items.Add(updates);
        _menu.Items.Add(Item("About", "", () => OpenSettings("About")));
        _menu.Items.Add(Item("Uninstall TrayTra…", "\uE74D", StartUninstall));
        _menu.Items.Add(Item("Quit", "", () => _ = QuitAsync()));

        _icon = new TaskbarIcon
        {
            ToolTipText = "TrayTra",
            ContextMenu = _menu,
        };
        _icon.TrayLeftMouseUp += (_, _) => RunClickAction(_settings.General.LeftClick, isDoubleClick: false);
        _icon.TrayMouseDoubleClick += (_, _) => RunClickAction(_settings.General.DoubleClick, isDoubleClick: true);
        // Efficiency mode (EcoQoS) is left off: it lowers scheduling priority, which could cause
        // audio dropouts while recording.
        _icon.ForceCreate(enablesEfficiencyMode: false);
    }

    private static MenuItem Item(string header, string glyph, Action? onClick, string? gesture = null)
    {
        var item = new MenuItem
        {
            Header = header,
            InputGestureText = gesture ?? "",
            Icon = new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
        };
        if (onClick is not null)
            item.Click += (_, _) => SafeRun(onClick);
        return item;
    }

    private static MenuItem Disabled(string header) => new() { Header = header, IsEnabled = false };

    private void RunClickAction(TrayClickAction action, bool isDoubleClick)
    {
        switch (action)
        {
            case TrayClickAction.ShowMenu when !isDoubleClick:
                break; // handled by MenuActivation
            case TrayClickAction.OpenTranscriptsFolder:
                Shell.OpenFolder(_settings.Output.Folder);
                break;
            case TrayClickAction.OpenLastTranscript:
                OpenLastTranscript();
                break;
            case TrayClickAction.ToggleMic:
                ToggleFromMenu(RecordingMode.Mic);
                break;
        }
    }

    /// <summary>Rebuilds the parts of the menu that depend on devices, files or settings.</summary>
    private void RefreshMenuOnOpen()
    {
        RefreshStatus();

        // Microphones (listing does not open any device).
        _micList.Items.Clear();
        string? selected = _settings.Audio.MicrophoneDeviceId;
        AddCheck(_micList, "Windows default", selected is null, () => SetMicrophone(null));
        _micList.Items.Add(new Separator());
        var mics = AudioDevices.ListMicrophones();
        foreach (var d in mics)
            AddCheck(_micList, d.Name, d.Id == selected, () => SetMicrophone(d.Id));
        if (mics.Count == 0)
            _micList.Items.Add(Disabled("No microphones found"));

        // Outputs whose sound Device mode records (listing does not open any device).
        _captureFrom.Items.Clear();
        string? output = _settings.Audio.OutputDeviceId;
        AddCheck(_captureFrom, "All system audio (Windows default output)", output is null, () => SetOutputDevice(null));
        _captureFrom.Items.Add(new Separator());
        var outputs = AudioDevices.ListOutputs();
        foreach (var d in outputs)
            AddCheck(_captureFrom, d.Name, d.Id == output, () => SetOutputDevice(d.Id));
        if (outputs.Count == 0)
            _captureFrom.Items.Add(Disabled("No speakers or headphones found"));
        _captureFrom.Items.Add(new Separator());
        _captureFrom.Items.Add(Disabled("Only one app…  (Phase 5)"));

        // Unfinished recordings (crash, quit while recording, failed transcription).
        RefreshUnfinishedMenu();

        // Models, one per language: "Parakeet (English)" … and plain "Auto-detect". Usable when installed;
        // otherwise the item leads to Settings → Models.
        _language.Items.Clear();
        foreach (var lang in new[] { TranscriptLanguage.Auto, TranscriptLanguage.English, TranscriptLanguage.Hindi, TranscriptLanguage.Hinglish })
        {
            var installed = _models.Store.InstalledFor(lang);
            var listed = installed ?? _models.Store.Catalog.ForLanguage(lang).FirstOrDefault();
            string name = LanguageNames.ModelChoice(lang, listed);
            if (installed is not null)
            {
                AddCheck(_language, name, _settings.Transcription.Language == lang, () =>
                {
                    _settings.Transcription.Language = lang;
                    SaveSettings();
                    RefreshStatus();
                });
            }
            else if (_models.Store.Catalog.ForLanguage(lang).Any(m => m.IsAvailable))
            {
                _language.Items.Add(Item($"{name}  ·  download…", "", () => OpenSettings("Models")));
            }
            else
            {
                _language.Items.Add(Disabled($"{name}  ·  coming soon"));
            }
        }

        // Quick toggles.
        _quick.Items.Clear();
        _quick.Items.Add(Disabled("Save audio  (Phase 5)"));
        _quick.Items.Add(Disabled("Speaker labels  (Phase 5)"));
        AddCheck(_quick, "Timestamps", _settings.Output.Timestamps != TimestampMode.Off, () =>
        {
            _settings.Output.Timestamps = _settings.Output.Timestamps == TimestampMode.Off ? TimestampMode.EveryParagraph : TimestampMode.Off;
            SaveSettings();
        });
        AddCheck(_quick, "Copy to clipboard", _settings.Output.CopyToClipboard, () =>
        {
            _settings.Output.CopyToClipboard = !_settings.Output.CopyToClipboard;
            SaveSettings();
        });
        AddCheck(_quick, "Type into the active app", _settings.Output.PasteIntoActiveWindow, () =>
        {
            _settings.Output.PasteIntoActiveWindow = !_settings.Output.PasteIntoActiveWindow;
            SaveSettings();
        });
        AddCheck(_quick, "Subtitles (.srt)", _settings.Output.SaveSrt, () =>
        {
            _settings.Output.SaveSrt = !_settings.Output.SaveSrt;
            SaveSettings();
        });
        AddCheck(_quick, "Recording bar", _settings.General.ShowRecordingPill, () =>
        {
            _settings.General.ShowRecordingPill = !_settings.General.ShowRecordingPill;
            SaveSettings();
            UpdatePill();
        });
        AddCheck(_quick, "Sounds", _settings.Sounds.Enabled, () =>
        {
            _settings.Sounds.Enabled = !_settings.Sounds.Enabled;
            SaveSettings();
        });

        // Recent transcripts.
        _recent.Items.Clear();
        _state.PruneMissing(File.Exists);
        foreach (var path in _state.RecentTranscripts)
        {
            var p = path;
            var item = new MenuItem { Header = Path.GetFileName(p), ToolTip = p };
            item.Click += (_, _) => Shell.Open(p);
            _recent.Items.Add(item);
        }
        if (_state.RecentTranscripts.Count == 0)
            _recent.Items.Add(Disabled("No transcripts yet"));
    }

    private static MenuItem AddCheck(MenuItem parent, string header, bool isChecked, Action onClick)
    {
        var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = isChecked };
        item.Click += (_, _) => SafeRun(onClick);
        parent.Items.Add(item);
        return item;
    }

    /// <summary>Icon, tooltip, status line and which menu items are visible.</summary>
    private void RefreshVisuals()
    {
        bool recording = _recording.IsRecording;
        var mode = _recording.ActiveMode;

        _mic.Header = mode == RecordingMode.Mic ? "Stop Mic" : "Start Mic";
        _device.Header = mode == RecordingMode.Device ? "Stop Device" : "Start Device";
        _both.Header = mode == RecordingMode.Both ? "Stop Both" : "Start Both";
        _mic.IsEnabled = !recording || mode == RecordingMode.Mic;
        _device.IsEnabled = !recording || mode == RecordingMode.Device;
        _both.IsEnabled = !recording || mode == RecordingMode.Both;
        _pause.Header = _recording.IsPaused ? "Resume" : "Pause";
        _pause.Visibility = _cancel.Visibility = _recordingSeparator.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;

        _mic.InputGestureText = _hotkeys.GestureText(HotkeyAction.Mic);
        _device.InputGestureText = _hotkeys.GestureText(HotkeyAction.Device);
        _both.InputGestureText = _hotkeys.GestureText(HotkeyAction.Both);
        _pause.InputGestureText = _hotkeys.GestureText(HotkeyAction.PauseResume);
        _cancel.InputGestureText = _hotkeys.GestureText(HotkeyAction.Cancel);
        _pauseAll.InputGestureText = _hotkeys.GestureText(HotkeyAction.PauseAllShortcuts);
        _pauseAll.IsCheckable = true;
        _pauseAll.IsChecked = _hotkeys.Paused;

        var visual = mode switch
        {
            RecordingMode.Mic => TrayVisual.Mic,
            RecordingMode.Device => TrayVisual.Device,
            RecordingMode.Both => TrayVisual.Both,
            _ => _jobs.IsBusy ? TrayVisual.Transcribing : TrayVisual.Idle,
        };
        _icon.Icon = TrayIconRenderer.Get(visual, UseDarkTaskbarIcons());
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        string text;
        if (_recording.IsRecording)
        {
            string what = _recording.ActiveMode switch
            {
                RecordingMode.Device => "device audio",
                RecordingMode.Both => "mic + device",
                _ => "mic",
            };
            text = _recording.IsOpening && !_recording.IsPaused
                ? $"● Starting {what}…"
                : _recording.IsPaused
                    ? $"❚❚ Paused {what} · {FormatElapsed(_recording.Elapsed)}"
                    : $"● Recording {what} · {FormatElapsed(_recording.Elapsed)}";
            var lang = _settings.Transcription.Language;
            if (_models.Store.InstalledFor(lang) is { } recModel)
                text += $" · {LanguageNames.ModelChoice(lang, recModel)}";
            if (_jobs.IsLiveInProgress)
                text += " · transcribing live";
            else if (_jobs.IsBusy)
                text += $" · transcribing {_jobs.CurrentProgress:P0}";
        }
        else if (_jobs.IsBusy)
        {
            text = _jobs.CurrentProgress >= 0.99 ? "● Saving transcript…" : $"● Transcribing {_jobs.CurrentProgress:P0}";
            if (_jobs.PendingCount > 0)
                text += $" · {_jobs.PendingCount} queued";
        }
        else
        {
            var lang = _settings.Transcription.Language;
            text = _models.Store.InstalledFor(lang) is { } model
                ? $"● Idle · {LanguageNames.ModelChoice(lang, model)} · CPU"
                : $"● Idle · no {LanguageNames.Describe(lang)} model installed";
        }
        if (_hotkeys.Paused)
            text += " · shortcuts paused";

        _status.Header = text;
        _icon.ToolTipText = "TrayTra — " + text.TrimStart('●', '❚', ' ');
        UpdatePill();
    }

    // ───────────────────────────── Recording bar ─────────────────────────────

    private RecordingPill Pill()
    {
        if (_pill is not null)
            return _pill;
        _pill = new RecordingPill(PillGlass) { LevelSource = () => _recording.Level };
        _pill.PauseClicked += () => SafeRun(TogglePause);
        _pill.StopClicked += () => SafeRun(() => _recording.Stop());
        _pill.CancelClicked += () => SafeRun(CancelRecording);
        _pill.OpenClicked += () =>
        {
            _state.PruneMissing(File.Exists);
            if (_state.RecentTranscripts.FirstOrDefault() is { } last)
                Shell.Open(last);
            _pill?.HidePill();
        };
        ApplyPillLook();
        return _pill;
    }

    private bool PillGlass => _settings.General.GlassEffect && Glass.IsSupported;

    private void ApplyPillLook()
    {
        if (_pill is { } pill && pill.IsGlass != PillGlass)
        {
            // Glass and the see-through bar are different kinds of window: make a new one.
            _pill = null;
            pill.Close();
            UpdatePill(); // shows the new one if a recording is going on
            return;
        }
        _pill?.ApplyLook(Glass.IsDark(_settings.General.Theme), PillGlass, _settings.General.PillPosition);
    }

    /// <summary>Shows the bar for the recording in progress, or for the stopped one being transcribed.</summary>
    private void UpdatePill()
    {
        if (!_settings.General.ShowRecordingPill)
        {
            _pill?.HidePill();
            return;
        }
        if (_recording.ActiveMode is { } mode)
        {
            Pill().ShowRecording(mode, _recording.Elapsed, _recording.IsPaused, _recording.IsOpening,
                Keys(HotkeyAction.PauseResume), Keys(ActionFor(mode)), Keys(HotkeyAction.Cancel));
            return;
        }
        if (_pillJobId is { } id && _jobs.Contains(id))
        {
            if (_pillJobLive)
                Pill().ShowBusy("Finishing…", null);
            else if (_jobs.CurrentJobId == id)
                Pill().ShowBusy("Transcribing…", _pillProgress);
            else
                Pill().ShowBusy("Queued…", null);
            return;
        }
        if (_pillJobId is not null)
            return; // finished, and its final message (PillDone) is on the way, e.g. after typing the text
        // Nothing left to follow. A final "Saved" message hides itself.
        if (_pill is { Showing: RecordingPill.Look.Recording or RecordingPill.Look.Busy })
            _pill.HidePill();

        string Keys(HotkeyAction a) => _hotkeys.GestureText(a) is { Length: > 0 } k ? $"  ({k})" : "";
    }

    /// <summary>The bar's last word on a recording: saved, nothing found, failed, discarded.</summary>
    private void PillDone(string jobId, string title, string detail, bool success, string? tip = null)
    {
        if (jobId != _pillJobId)
            return;
        _pillJobId = null;
        if (_recording.IsRecording || !_settings.General.ShowRecordingPill)
            return; // a new recording owns the bar now
        Pill().ShowDone(title, detail, success, TimeSpan.FromSeconds(success ? 3 : 2.5), tip);
    }

    private void PlaySound(SoundCue cue)
    {
        if (_settings.Sounds.Enabled)
            Sounds.Play(cue, _settings.Sounds.Volume);
    }

    private static string FormatElapsed(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");

    private bool UseDarkTaskbarIcons() => _settings.General.Theme switch
    {
        ThemePreference.Dark => true,
        ThemePreference.Light => false,
        _ => TrayIconRenderer.IsTaskbarDark(),
    };

    /// <summary>Windows theme or wallpaper changed: redraw the icon variant and the glass tint.</summary>
    public void OnSystemThemeChanged() => _ui.BeginInvoke(() =>
    {
        RefreshVisuals();
        _settingsWindow?.RefreshAppearance(_settings.General);
        ApplyPillLook();
    });

    // ───────────────────────────── Shortcuts & recording ─────────────────────────────

    private void OnHotkey(HotkeyAction action, bool down, DateTime at)
    {
        switch (action)
        {
            case HotkeyAction.Mic:
                HandleTrigger(RecordingMode.Mic, down, at);
                break;
            case HotkeyAction.Device:
                HandleTrigger(RecordingMode.Device, down, at);
                break;
            case HotkeyAction.Both:
                HandleTrigger(RecordingMode.Both, down, at);
                break;
            case HotkeyAction.PauseResume when down:
                TogglePause();
                break;
            case HotkeyAction.Cancel when down:
                CancelRecording();
                break;
            case HotkeyAction.OpenLastTranscript when down:
                OpenLastTranscript();
                break;
            case HotkeyAction.PauseAllShortcuts when down:
                SetShortcutsPaused(!_hotkeys.Paused);
                break;
        }
    }

    private void HandleTrigger(RecordingMode mode, bool down, DateTime at)
    {
        var trigger = _triggers[mode];
        var status = _recording.ActiveMode is not { } active ? RecorderStatus.Idle
            : active == mode ? RecorderStatus.RecordingThisMode : RecorderStatus.RecordingOtherMode;

        var decision = down ? trigger.OnPress(at, status) : trigger.OnRelease(at, status);
        switch (decision)
        {
            case TriggerAction.Start:
                TryStart(mode, fromShortcut: true);
                break;
            case TriggerAction.Stop:
                _recording.Stop();
                break;
            case TriggerAction.Discard:
                Log.Information("Push-to-talk press shorter than {Min}s ignored", trigger.MinHold.TotalSeconds);
                _recording.Discard();
                Notify(NotificationKind.RecordingDiscarded, "Too short, nothing recorded",
                    $"Hold {_hotkeys.GestureText(ActionFor(mode))} for at least {trigger.MinHold.TotalSeconds:0.#} s while you speak.");
                break;
            case TriggerAction.Busy:
                Notify(NotificationKind.Always, "Already recording", $"Stop the {_recording.ActiveMode} recording first.");
                break;
        }
    }

    private void ToggleFromMenu(RecordingMode mode)
    {
        if (_recording.ActiveMode == mode)
            _recording.Stop();
        else if (_recording.IsRecording)
            Notify(NotificationKind.Always, "Already recording", $"Stop the {_recording.ActiveMode} recording first.");
        else
            TryStart(mode, fromShortcut: false);
    }

    private async void TryStart(RecordingMode mode, bool fromShortcut)
    {
        // async void is deliberate: this is a fire-and-forget UI action and every exception is handled here.
        // The app in front now is where "paste into the active window" types the text later.
        var pasteTarget = Paste.CaptureTarget();
        try
        {
            if (!_recording.IsRecording)
                PlaySound(SoundCue.Start); // while the devices open, so it is over before audio is written
            await _recording.StartAsync(mode);
            if (_recording.ActiveJobId is { } id)
                _pasteTargets[id] = pasteTarget;
            NotifyRecordingStarted(mode, fromShortcut);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not start {Mode} recording", mode);
            Notify(NotificationKind.Always, "Couldn't start recording", ex.Message);
            foreach (var t in _triggers.Values)
                t.Reset();
        }
    }

    private async void TogglePause()
    {
        // async void: fire-and-forget UI action; every exception is handled here.
        if (!_recording.IsRecording)
            return;
        try
        {
            await _recording.TogglePauseAsync();
            if (!_recording.IsRecording)
                return;
            string keys = _hotkeys.GestureText(HotkeyAction.PauseResume);
            string again = keys.Length > 0 ? $"Press {keys} again" : "Use the tray menu";
            if (_recording.IsPaused)
                Notify(NotificationKind.RecordingPaused, "Recording paused",
                    $"The microphone and output are released. {again} to resume.");
            else
                Notify(NotificationKind.RecordingPaused, "Recording resumed", $"{again} to pause.");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Pause/resume failed");
            Notify(NotificationKind.Always, "Couldn't pause or resume", ex.Message);
        }
    }

    private void CancelRecording()
    {
        if (!_recording.IsRecording)
            return;
        _recording.Discard();
        Notify(NotificationKind.RecordingDiscarded, "Recording discarded", "Nothing was saved.");
    }

    private void SetShortcutsPaused(bool paused)
    {
        _hotkeys.SetPaused(paused);
        foreach (var t in _triggers.Values)
            t.Reset();
        _settings.Shortcuts.AllPaused = paused;
        SaveSettings();
        RefreshVisuals();
        Notify(NotificationKind.ShortcutsPaused, paused ? "Shortcuts paused" : "Shortcuts active",
            paused ? $"Press {_hotkeys.GestureText(HotkeyAction.PauseAllShortcuts)} or use the tray menu to turn them back on." : "TrayTra's shortcuts work again.");
    }

    private void SetMicrophone(string? id)
    {
        _settings.Audio.MicrophoneDeviceId = id;
        SaveSettings();
    }

    private void SetOutputDevice(string? id)
    {
        _settings.Audio.OutputDeviceId = id;
        SaveSettings();
    }

    // ───────────────────────────── Jobs ─────────────────────────────

    private void OnRecordingStarted(TranscriptionJob liveJob)
    {
        // The worker starts now and loads the model while you talk; it transcribes as audio arrives.
        _liveJobs.Add(liveJob.JobId);
        EnqueueJob(liveJob);
    }

    private void OnRecordingFinished(TranscriptionJob job)
    {
        bool live = _liveJobs.Remove(job.JobId) && _jobs.Contains(job.JobId);
        PlaySound(SoundCue.Stop); // the devices are closed by now
        _pillJobId = job.JobId;
        _pillJobLive = live;
        _pillProgress = 0;
        if (live)
            _jobs.Finish(job); // only the last few seconds are left to transcribe
        else
            EnqueueJob(job);
        NotifyRecordingStopped(live);
        UpdatePill();
    }

    // ───────────────────────────── Models ─────────────────────────────

    private void OnModelDownloadFinished(CatalogModel model, string? error)
    {
        if (error is not null)
        {
            Notify(NotificationKind.Always, $"{model.DisplayName} wasn't downloaded", error);
            return;
        }
        string choices = string.Join(", ", model.Languages.Select(l => LanguageNames.ModelChoice(l, model)));
        Notify(NotificationKind.Always, $"{model.DisplayName} is ready",
            choices.Length > 0 ? $"Choose {choices} in the tray menu → Models." : "Installed.");
        RefreshStatus();
    }

    ModelManager Settings.ISettingsHost.Models => _models;

    // ───────────────────────────── Notifications ─────────────────────────────

    /// <summary>Tag shared by the recording status toasts, so each replaces the previous one.</summary>
    private const string RecordingToastTag = "recording";

    /// <summary>
    /// Shows a notification when its kind is switched on (Settings → Notifications). Recording status
    /// toasts replace each other and leave Action Center after a few minutes. While recording, every
    /// toast is silent so its sound doesn't end up in the recording.
    /// </summary>
    private void Notify(NotificationKind kind, string title, string text, string? openPathOnClick = null)
    {
        if (!_settings.Notifications.IsEnabled(kind))
            return;
        bool status = kind is NotificationKind.RecordingStarted or NotificationKind.RecordingPaused
            or NotificationKind.RecordingStopped or NotificationKind.RecordingDiscarded or NotificationKind.NothingSaved;
        _notifier.Show(title, text, openPathOnClick, new ToastOptions(
            Tag: status ? RecordingToastTag : null,
            Silent: status || _recording.IsRecording,
            ExpiresAfter: status ? TimeSpan.FromMinutes(5) : null));
    }

    private static HotkeyAction ActionFor(RecordingMode mode) => mode switch
    {
        RecordingMode.Device => HotkeyAction.Device,
        RecordingMode.Both => HotkeyAction.Both,
        _ => HotkeyAction.Mic,
    };

    private void NotifyRecordingStarted(RecordingMode mode, bool fromShortcut)
    {
        if (_recording.ActiveMode != mode)
            return; // already stopped again (a very short push-to-talk press)
        string title = mode switch
        {
            RecordingMode.Device => "Recording the PC's sound",
            RecordingMode.Both => "Recording mic + PC sound",
            _ => "Recording the microphone",
        };
        var sc = _settings.Shortcuts;
        var behavior = mode switch { RecordingMode.Device => sc.DeviceBehavior, RecordingMode.Both => sc.BothBehavior, _ => sc.MicBehavior };
        string keys = _hotkeys.GestureText(ActionFor(mode));
        string how = !fromShortcut || keys.Length == 0 ? "Stop it from the tray menu."
            : behavior switch
            {
                TriggerBehavior.PushToTalk => $"Release {keys} to stop.",
                TriggerBehavior.Smart => $"Release {keys} to stop, or press it again if you tapped it.",
                _ => $"Press {keys} again to stop.",
            };
        Notify(NotificationKind.RecordingStarted, title, how);
    }

    private void NotifyRecordingStopped(bool live)
    {
        var (reason, length) = _recording.LastStop;
        if (reason == StopReason.DeviceLost)
            return; // already reported as a problem
        var audio = _settings.Audio;
        (string title, string why) = reason switch
        {
            StopReason.Silence => ("Recording stopped after silence", $"No sound for {audio.AutoStopSilenceMinutes} min. "),
            StopReason.MaxLength => ("Recording stopped at the maximum length", $"{audio.MaxLengthMinutes} min reached. "),
            _ => ("Recording stopped", ""),
        };
        string next = live ? "The transcript will be ready in a moment." : "Transcribing…";
        Notify(NotificationKind.RecordingStopped, title, $"{why}{FormatElapsed(length)} recorded. {next}");
    }

    private void OnRecordingDiscarded(string jobId, string dir)
    {
        PlaySound(SoundCue.Cancel);
        _pasteTargets.Remove(jobId);
        if (_liveJobs.Remove(jobId) && _jobs.Contains(jobId))
            _jobs.Cancel(jobId); // the folder is deleted once the worker has let go of the files
        else
            RecordingController.TryDelete(dir);
        _pillJobId = jobId;
        PillDone(jobId, "Discarded", "", success: false);
    }

    private void OnJobCancelled(TranscriptionJob job)
    {
        _queuedDirs.Remove(Path.GetFullPath(SessionDirOf(job)));
        _pasteTargets.Remove(job.JobId);
        RecordingController.TryDelete(SessionDirOf(job));
        if (job.JobId == _pillJobId)
        {
            _pillJobId = null;
            UpdatePill();
        }
    }

    private void EnqueueJob(TranscriptionJob job)
    {
        _queuedDirs.Add(Path.GetFullPath(SessionDirOf(job)));
        _jobs.Enqueue(job);
    }

    private void OnJobCompleted(TranscriptionJob job, TranscriptionResult result)
    {
        _queuedDirs.Remove(Path.GetFullPath(SessionDirOf(job)));
        RecordingController.TryDelete(SessionDirOf(job));
        var o = _settings.Output;
        bool hadPasteTarget = _pasteTargets.Remove(job.JobId, out var pasteTarget);

        if (result.OutputPath is null)
        {
            PillDone(job.JobId, "No speech found", "Nothing saved", success: false);
            Notify(NotificationKind.NothingSaved, "No speech detected", "Nothing was saved.");
            return;
        }

        _state.AddRecent(result.OutputPath);
        TrySaveState();

        string tip = Path.GetFileName(result.OutputPath);
        if (o.PasteIntoActiveWindow && hadPasteTarget && result.Text.Length > 0)
            _ = PasteAsync(job.JobId, pasteTarget, result.Text, keepOnClipboard: o.CopyToClipboard, tip); // the bar reports the outcome
        else
        {
            PillDone(job.JobId, "Saved", "click to open", success: true, tip);
            if (o.CopyToClipboard)
                CopyToClipboard(result.OutputPath);
        }
        // The saved toast stays in Action Center; it replaces "Recording stopped" unless a new
        // recording's status toast is showing.
        if (!_recording.IsRecording)
            _notifier.Remove(RecordingToastTag);
        Notify(NotificationKind.TranscriptSaved, "Transcript saved", result.Preview, openPathOnClick: result.OutputPath);
        if (o.OpenFileAfterSave)
            Shell.Open(result.OutputPath);
    }

    private void OnJobFailed(TranscriptionJob job, string error)
    {
        _queuedDirs.Remove(Path.GetFullPath(SessionDirOf(job)));
        Log.Error("Job {JobId} failed: {Error}", job.JobId, error);
        if (_liveJobs.Remove(job.JobId))
        {
            // Live transcription failed while still recording: the recording carries on and is
            // queued again normally when it stops.
            return;
        }
        _pasteTargets.Remove(job.JobId);
        PillDone(job.JobId, "Transcription failed", "audio kept", success: false);
        Notify(NotificationKind.Always, "Transcription failed",
            $"{error}\nThe audio was kept. Retry from the tray menu: Unfinished Recordings.");
    }

    // ───────────────────────────── Crash recovery ─────────────────────────────

    private const string CmdRecoverAll = "recover-all";
    private const string CmdDeleteAll = "delete-unfinished";

    private void OnToastCommand(string command)
    {
        switch (command)
        {
            case CmdRecoverAll: RecoverUnfinished(); break;
            case CmdDeleteAll: DeleteUnfinished(); break;
        }
    }

    private IReadOnlyList<UnfinishedRecording> FindUnfinished() => _recording.FindUnfinished(_queuedDirs);

    private void RefreshUnfinishedMenu()
    {
        var list = FindUnfinished();
        _unfinished.Items.Clear();
        _unfinished.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (list.Count == 0)
            return;
        _unfinished.Header = $"Unfinished Recordings ({list.Count})";
        foreach (var r in list)
        {
            var started = r.Manifest.StartedAt.LocalDateTime;
            _unfinished.Items.Add(Disabled($"{started:yyyy-MM-dd HH:mm} · {r.Manifest.Mode}{(r.HasAudio ? "" : " · no audio")}"));
        }
        _unfinished.Items.Add(new Separator());
        _unfinished.Items.Add(Item("Transcribe All", "", RecoverUnfinished));
        _unfinished.Items.Add(Item("Delete All…", "", DeleteUnfinished));
        _unfinished.Items.Add(Item("Open Folder", "", () => Shell.OpenFolder(_paths.RecordingTempDir)));
    }

    private void RecoverUnfinished()
    {
        int queued = 0;
        string? problem = null;
        foreach (var r in FindUnfinished())
        {
            // One recording that can't be queued (e.g. its language's model was removed) must not
            // stop the others; it stays in Unfinished Recordings.
            try
            {
                if (_recording.Recover(r) is { } job)
                {
                    EnqueueJob(job);
                    queued++;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not queue unfinished recording {Dir}", r.Dir);
                problem ??= ex.Message;
            }
        }
        if (queued > 0)
            Notify(NotificationKind.Always, "Transcribing recovered audio", $"{queued} recording(s) queued.");
        if (problem is not null)
            Notify(NotificationKind.Always, "Some recordings weren't queued", problem);
    }

    private void DeleteUnfinished()
    {
        var list = FindUnfinished();
        if (list.Count == 0)
            return;
        var answer = MessageBox.Show(
            $"Delete {list.Count} unfinished recording(s)? The audio can't be recovered afterwards.",
            "TrayTra", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;
        foreach (var r in list)
            RecordingController.TryDelete(r.Dir);
        Log.Information("Deleted {Count} unfinished recording(s)", list.Count);
    }

    private static string SessionDirOf(TranscriptionJob job) => Path.GetDirectoryName(job.Tracks[0].WavPath)!;

    private static void CopyToClipboard(string path) => Paste.SetClipboardText(File.ReadAllText(path));

    /// <summary>Types the transcript into the app that was in front when the recording started.</summary>
    private async Task PasteAsync(string jobId, IntPtr target, string text, bool keepOnClipboard, string tip)
    {
        var outcome = Paste.Outcome.Failed;
        try
        {
            outcome = await Paste.IntoAsync(target, text, keepOnClipboard);
            Log.Information("Paste into the active window: {Outcome}", outcome);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Paste into the active window failed");
        }
        switch (outcome)
        {
            case Paste.Outcome.Pasted:
                PillDone(jobId, "Done", "typed into your app", success: true, tip);
                break;
            case Paste.Outcome.WindowChanged:
            case Paste.Outcome.NoTarget:
                PillDone(jobId, "Saved", "copied, press Ctrl+V", success: true, tip);
                Notify(NotificationKind.Always, "Text copied, press Ctrl+V",
                    "You were in another window by the time the transcript was ready, so TrayTra didn't type it. It's on the clipboard.");
                break;
            default:
                PillDone(jobId, "Saved", "click to open", success: true, tip);
                Notify(NotificationKind.Always, "Couldn't type the text",
                    "The transcript is saved. Windows didn't let TrayTra type into that app.");
                break;
        }
    }

    private void OpenLastTranscript()
    {
        _state.PruneMissing(File.Exists);
        if (_state.RecentTranscripts.FirstOrDefault() is { } last)
            Shell.Open(last);
        else
            Notify(NotificationKind.Always, "No transcripts yet", "Record something first.");
    }

    // ───────────────────────────── Settings ─────────────────────────────

    // ── Settings window (ISettingsHost) ──

    private Settings.SettingsWindow? _settingsWindow;

    /// <summary>Opens the Settings window, or brings the open one to the front (one instance only).</summary>
    public void OpenSettings(string? page = null)
    {
        if (_settingsWindow is { } open)
        {
            open.ShowPage(page);
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }

        var window = new Settings.SettingsWindow(this, page);
        // Dropped on close, so the window doesn't stay in memory.
        window.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = window;
        window.Show();
        window.Activate();
    }

    AppPaths Settings.ISettingsHost.Paths => _paths;

    AppSettings Settings.ISettingsHost.GetSettingsCopy() => SettingsStore.Clone(_settings);

    IReadOnlyList<string> Settings.ISettingsHost.ApplySettings(AppSettings settings)
    {
        _settings = settings;
        SaveSettings();
        Log.Information("Settings applied from the Settings window");
        return ApplySettings(showProblems: false);
    }

    void Settings.ISettingsHost.SuspendShortcuts(bool suspended)
    {
        _hotkeys.Suspend(suspended);
        foreach (var t in _triggers.Values)
            t.Reset();
    }

    string? Settings.ISettingsHost.ActiveRecordingDir => _recording.ActiveSessionDir;

    IReadOnlyList<string> Settings.ISettingsHost.UnfinishedRecordingDirs() => FindUnfinished().Select(r => r.Dir).ToList();

    /// <summary>Pushes settings into hotkeys, triggers, theme and tray behaviour. Returns shortcut problems.</summary>
    private IReadOnlyList<string> ApplySettings(bool showProblems)
    {
        var sc = _settings.Shortcuts;
        var minHold = TimeSpan.FromSeconds(sc.MinPushToTalkSeconds);
        _triggers[RecordingMode.Mic] = new RecordingTrigger(sc.MicBehavior, minHold);
        _triggers[RecordingMode.Device] = new RecordingTrigger(sc.DeviceBehavior, minHold);
        _triggers[RecordingMode.Both] = new RecordingTrigger(sc.BothBehavior, minHold);

        var problems = _hotkeys.Apply(sc, sc.AllPaused);
        if (showProblems && problems.Count > 0)
            Notify(NotificationKind.Always, "Shortcut problem", string.Join("\n", problems));

        App.ApplyTheme(_settings.General.Theme);
        _settingsWindow?.RefreshAppearance(_settings.General);
        ApplyPillLook();
        Serilog.Events.LogEventLevel level = Core.Logging.LogSetup.Parse(_settings.Advanced.LogLevel);
        Core.Logging.LogSetup.LevelSwitch.MinimumLevel = level;

        bool leftShowsMenu = _settings.General.LeftClick == TrayClickAction.ShowMenu;
        _icon.MenuActivation = leftShowsMenu ? PopupActivationMode.LeftOrRightClick : PopupActivationMode.RightClick;
        // Without a double-click action, single clicks react instantly.
        _icon.NoLeftClickDelay = _settings.General.DoubleClick == TrayClickAction.None;
        RefreshVisuals();
        return problems;
    }

    private void SaveSettings()
    {
        try
        {
            _store.Save(_settings);
            _lastSavedSettingsJson = File.ReadAllText(_store.FilePath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not save settings");
            Notify(NotificationKind.Always, "Couldn't save settings", ex.Message);
        }
    }

    private void ReloadSettingsFromDisk()
    {
        _settingsReloadDebounce.Stop();
        try
        {
            string json = File.ReadAllText(_store.FilePath);
            if (json == _lastSavedSettingsJson)
                return; // our own save
            _lastSavedSettingsJson = json;
        }
        catch (IOException)
        {
            return; // editor still writing; another change event will follow
        }

        var loaded = _store.Load();
        if (_store.LastLoadError is { } err)
        {
            Notify(NotificationKind.Always, "settings.json has an error", $"{err}\nKeeping the previous settings.");
            return;
        }
        _settings = loaded;
        Log.Information("Settings reloaded from disk");
        ApplySettings(showProblems: true);
        Notify(NotificationKind.Always, "Settings applied", "Changes from settings.json are now active.");
    }

    private void TrySaveState()
    {
        try { _state.Save(_paths.StateFile); }
        catch (Exception ex) { Log.Warning(ex, "Could not save state.json"); }
    }

    // ───────────────────────────── Startup / about ─────────────────────────────

    private void RunStartupChecks()
    {
        if (_store.LastLoadError is { } err)
        {
            if (err.StartsWith("settings.json couldn't be read", StringComparison.Ordinal))
                Notify(NotificationKind.Always, "Settings couldn't be read", $"Defaults are in use for now; your file was left as it is.\n{err}");
            else
                Notify(NotificationKind.Always, "settings.json was invalid", $"Defaults are in use. Your file was saved as settings.json.bad.\n{err}");
        }

        // The chosen language has no model (say only Hindi was picked in setup): use one that has.
        var language = _models.Store.UsableLanguage(_settings.Transcription.Language);
        if (language != _settings.Transcription.Language)
        {
            Log.Information("No {From} model installed; switching to {To}", _settings.Transcription.Language, language);
            _settings.Transcription.Language = language;
            SaveSettings();
        }
        if (!_models.Store.IsVadInstalled)
        {
            Notify(NotificationKind.Always, "Voice detection model missing",
                "Every language needs it. Download it in Settings → Models.");
        }
        else if (_models.Store.InstalledFor(language) is null)
        {
            Notify(NotificationKind.Always, $"No {LanguageNames.Describe(language)} speech model",
                "Download one in Settings → Models (or choose another language in the tray menu).");
        }
        else
        {
            string how = _settings.Shortcuts.MicBehavior switch
            {
                TriggerBehavior.PushToTalk => $"Hold {_hotkeys.GestureText(HotkeyAction.Mic)} and speak.",
                TriggerBehavior.Smart => $"Hold {_hotkeys.GestureText(HotkeyAction.Mic)} to talk, or tap it to start/stop.",
                _ => $"Press {_hotkeys.GestureText(HotkeyAction.Mic)} to start and stop.",
            };
            Notify(NotificationKind.AppStarted, "TrayTra started", how);
        }

        // Unfinished recordings from a crash, a quit mid-recording or a failed transcription (SPEC §3):
        // offer to transcribe or delete them. The tray menu offers the same if the toast is missed.
        var leftovers = FindUnfinished();
        if (leftovers.Count > 0)
        {
            Log.Information("Found {Count} unfinished recording(s): {Dirs}", leftovers.Count, leftovers.Select(l => l.Dir));
            _notifier.ShowWithButtons("Unfinished recordings found",
                $"{leftovers.Count} recording(s) weren't transcribed (TrayTra was closed or stopped). Transcribe them now?",
                ("Transcribe", CmdRecoverAll), ("Delete…", CmdDeleteAll));
        }
    }

    private static void SafeRun(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            Log.Error(ex, "Menu action failed");
            MessageBox.Show(ex.Message, "TrayTra", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void ShowAlreadyRunning() => _ui.BeginInvoke(() =>
        Notify(NotificationKind.Always, "TrayTra is already running", "Find it in the system tray (you may need to click ^ to see it)."));

    /// <summary>Another process asked TrayTra to quit (<c>TrayTra.exe --quit</c>, e.g. the uninstaller).</summary>
    public void RequestQuit() => _ui.BeginInvoke(() => _ = QuitAsync());

    /// <summary>
    /// Starts Windows' uninstaller for TrayTra. TrayTra keeps running until the user confirms there;
    /// the uninstaller then asks it to quit (TrayTra.exe --quit) before removing the files.
    /// </summary>
    private void StartUninstall()
    {
        if (!Uninstaller.TryStart(out string? problem) && problem is not null)
            MessageBox.Show(problem, "TrayTra", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private bool _shutDown;

    /// <summary>Quit from the menu: stop cleanly (worker gets time to exit), then end the app.</summary>
    private async Task QuitAsync()
    {
        if (_shutDown)
            return;
        _shutDown = true;
        Log.Information("Quit requested");
        try
        {
            // Each step on its own: one failing (e.g. disk full while saving the recording) must not
            // keep the others from running, and Quit must always end the app.
            Step(() => _settingsWindow?.Close());
            Step(() => _pill?.Close());
            Step(() => _settingsWatcher?.Dispose());
            Step(_recording.Dispose); // saves an in-progress recording for recovery
            Step(_models.Dispose);    // stops downloads; partial files are resumed next time
            try { await _jobs.DisposeAsync(); }
            catch (Exception ex) { Log.Error(ex, "Stopping the worker failed during quit"); }
            Step(_hotkeys.Dispose);
            Step(_icon.Dispose);
        }
        finally
        {
            Application.Current.Shutdown();
        }

        static void Step(Action cleanup)
        {
            try { cleanup(); }
            catch (Exception ex) { Log.Error(ex, "A cleanup step failed during quit"); }
        }
    }

    /// <summary>App is exiting for another reason (Windows logoff/shutdown): fast, synchronous cleanup.</summary>
    public void ShutdownNow()
    {
        if (_shutDown)
            return;
        _shutDown = true;
        _pill?.Close();
        _settingsWatcher?.Dispose();
        _recording.Dispose();
        _models.Dispose();
        _jobs.KillWorkerNow();
        _hotkeys.Dispose();
        _icon.Dispose();
    }

    public async ValueTask DisposeAsync() => await QuitAsync();
}
