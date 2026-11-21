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
        _jobs.Progress += (_, _, _) => RefreshStatus();
        _jobs.Completed += OnJobCompleted;
        _jobs.Failed += OnJobFailed;

        _recording = new RecordingController(ui, paths, () => _settings);
        _recording.StateChanged += RefreshVisuals;
        _recording.Tick += RefreshStatus;
        _recording.Notice += (t, m) => _notifier.Show(t, m);
        _recording.RecordingFinished += EnqueueJob;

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
        _menu = new ContextMenu();
        _menu.Opened += (_, _) => RefreshMenuOnOpen();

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
        _language = Item("Language", "", null);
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

        // Languages: only English has a model in Phase 1.
        _language.Items.Clear();
        foreach (var lang in new[] { TranscriptLanguage.Auto, TranscriptLanguage.English, TranscriptLanguage.Hindi, TranscriptLanguage.Hinglish })
        {
            bool available = lang == TranscriptLanguage.English;
            var item = AddCheck(_language, available ? lang.ToString() : $"{lang}  (Phase 4)",
                _settings.Transcription.Language == lang, () => { _settings.Transcription.Language = lang; SaveSettings(); });
            item.IsEnabled = available;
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
        _quick.Items.Add(Disabled("Sounds  (Phase 3)"));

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
            text = _recording.IsPaused
                ? $"❚❚ Paused {what} · {FormatElapsed(_recording.Elapsed)}"
                : $"● Recording {what} · {FormatElapsed(_recording.Elapsed)}";
            if (_jobs.IsBusy)
                text += $" · transcribing {_jobs.CurrentProgress:P0}";
        }
        else if (_jobs.IsBusy)
        {
            text = $"● Transcribing {_jobs.CurrentProgress:P0}";
            if (_jobs.PendingCount > 0)
                text += $" · {_jobs.PendingCount} queued";
        }
        else
        {
            text = $"● Idle · {BuiltInModels.ParakeetV2English.DisplayName} · CPU";
        }
        if (_hotkeys.Paused)
            text += " · shortcuts paused";

        _status.Header = text;
        _icon.ToolTipText = "TrayTra — " + text.TrimStart('●', '❚', ' ');
    }

    private static string FormatElapsed(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");

    private bool UseDarkTaskbarIcons() => _settings.General.Theme switch
    {
        ThemePreference.Dark => true,
        ThemePreference.Light => false,
        _ => TrayIconRenderer.IsTaskbarDark(),
    };

    /// <summary>Windows theme changed (light/dark) — redraw the icon variant.</summary>
    public void OnSystemThemeChanged() => _ui.BeginInvoke(RefreshVisuals);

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
                TryStart(mode);
                break;
            case TriggerAction.Stop:
                _recording.Stop();
                break;
            case TriggerAction.Discard:
                Log.Information("Push-to-talk press shorter than {Min}s ignored", trigger.MinHold.TotalSeconds);
                _recording.Discard();
                break;
            case TriggerAction.Busy:
                _notifier.Show("Already recording", $"Stop the {_recording.ActiveMode} recording first.");
                break;
        }
    }

    private void ToggleFromMenu(RecordingMode mode)
    {
        if (_recording.ActiveMode == mode)
            _recording.Stop();
        else if (_recording.IsRecording)
            _notifier.Show("Already recording", $"Stop the {_recording.ActiveMode} recording first.");
        else
            TryStart(mode);
    }

    private async void TryStart(RecordingMode mode)
    {
        // async void is deliberate: this is a fire-and-forget UI action and every exception is handled here.
        try
        {
            await _recording.StartAsync(mode);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not start {Mode} recording", mode);
            _notifier.Show("Couldn't start recording", ex.Message);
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
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Pause/resume failed");
            _notifier.Show("Couldn't pause or resume", ex.Message);
        }
    }

    private void CancelRecording()
    {
        if (!_recording.IsRecording)
            return;
        _recording.Discard();
        _notifier.Show("Recording discarded", "Nothing was saved.");
    }

    private void SetShortcutsPaused(bool paused)
    {
        _hotkeys.SetPaused(paused);
        foreach (var t in _triggers.Values)
            t.Reset();
        _settings.Shortcuts.AllPaused = paused;
        SaveSettings();
        RefreshVisuals();
        _notifier.Show(paused ? "Shortcuts paused" : "Shortcuts active",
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

        if (result.OutputPath is null)
        {
            if (o.NotifyOnSave)
                _notifier.Show("No speech detected", "Nothing was saved.");
            return;
        }

        _state.AddRecent(result.OutputPath);
        TrySaveState();

        if (o.CopyToClipboard)
            CopyToClipboard(result.OutputPath);
        if (o.NotifyOnSave)
            _notifier.Show("Transcript saved", result.Preview, openPathOnClick: result.OutputPath);
        if (o.OpenFileAfterSave)
            Shell.Open(result.OutputPath);
    }

    private void OnJobFailed(TranscriptionJob job, string error)
    {
        _queuedDirs.Remove(Path.GetFullPath(SessionDirOf(job)));
        Log.Error("Job {JobId} failed: {Error}", job.JobId, error);
        _notifier.Show("Transcription failed",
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
        foreach (var r in FindUnfinished())
        {
            if (_recording.Recover(r) is { } job)
            {
                EnqueueJob(job);
                queued++;
            }
        }
        if (queued > 0)
            _notifier.Show("Transcribing recovered audio", $"{queued} recording(s) queued.");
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

    private static void CopyToClipboard(string path)
    {
        // The clipboard can be briefly locked by another app; retry a few times.
        string text = File.ReadAllText(path);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Thread.Sleep(50);
            }
        }
        Log.Warning("Clipboard busy; transcript not copied");
    }

    private void OpenLastTranscript()
    {
        _state.PruneMissing(File.Exists);
        if (_state.RecentTranscripts.FirstOrDefault() is { } last)
            Shell.Open(last);
        else
            _notifier.Show("No transcripts yet", "Record something first.");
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
            _notifier.Show("Shortcut problem", string.Join("\n", problems));

        App.ApplyTheme(_settings.General.Theme);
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
            _notifier.Show("Couldn't save settings", ex.Message);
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
            _notifier.Show("settings.json has an error", $"{err}\nKeeping the previous settings.");
            return;
        }
        _settings = loaded;
        Log.Information("Settings reloaded from disk");
        ApplySettings(showProblems: true);
        _notifier.Show("Settings applied", "Changes from settings.json are now active.");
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
            _notifier.Show("settings.json was invalid", $"Defaults are in use. Your file was saved as settings.json.bad.\n{err}");

        bool modelOk = BuiltInModels.IsInstalled(_paths.ModelsRoot, BuiltInModels.ParakeetV2English)
                       && File.Exists(BuiltInModels.VadPath(_paths.ModelsRoot));
        if (!modelOk)
        {
            // Phase 4 turns this into "No model found. Download now?" with the in-app model manager.
            _notifier.Show("No speech model found", "Run tools\\get-models.ps1 to install the English model, then try again.");
        }
        else if (_settings.General.StartupNotification)
        {
            string how = _settings.Shortcuts.MicBehavior switch
            {
                TriggerBehavior.PushToTalk => $"Hold {_hotkeys.GestureText(HotkeyAction.Mic)} and speak.",
                TriggerBehavior.Smart => $"Hold {_hotkeys.GestureText(HotkeyAction.Mic)} to talk, or tap it to start/stop.",
                _ => $"Press {_hotkeys.GestureText(HotkeyAction.Mic)} to start and stop.",
            };
            _notifier.Show("TrayTra is running", how);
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
        _notifier.Show("TrayTra is already running", "Find it in the system tray (you may need to click ^ to see it)."));

    private bool _shutDown;

    /// <summary>Quit from the menu: stop cleanly (worker gets time to exit), then end the app.</summary>
    private async Task QuitAsync()
    {
        if (_shutDown)
            return;
        _shutDown = true;
        Log.Information("Quit requested");
        _settingsWindow?.Close();
        _settingsWatcher?.Dispose();
        _recording.Dispose(); // saves an in-progress recording for recovery
        await _jobs.DisposeAsync();
        _hotkeys.Dispose();
        _icon.Dispose();
        Application.Current.Shutdown();
    }

    /// <summary>App is exiting for another reason (Windows logoff/shutdown): fast, synchronous cleanup.</summary>
    public void ShutdownNow()
    {
        if (_shutDown)
            return;
        _shutDown = true;
        _settingsWatcher?.Dispose();
        _recording.Dispose();
        _jobs.KillWorkerNow();
        _hotkeys.Dispose();
        _icon.Dispose();
    }

    public async ValueTask DisposeAsync() => await QuitAsync();
}
