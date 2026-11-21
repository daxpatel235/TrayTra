using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Serilog;
using TrayTra.Audio;
using TrayTra.Core;
using TrayTra.Core.Models;
using TrayTra.Core.Naming;
using TrayTra.Core.Recording;
using TrayTra.Core.Settings;
using TrayTra.Platform;
using KeyGesture = TrayTra.Core.Hotkeys.KeyGesture;

namespace TrayTra.Settings;

/// <summary>An item in a settings drop-down.</summary>
internal sealed record Choice(object? Value, string Label, bool Enabled = true);

/// <summary>What the Settings window needs from the running app.</summary>
internal interface ISettingsHost
{
    AppPaths Paths { get; }
    /// <summary>A copy of the live settings to edit.</summary>
    AppSettings GetSettingsCopy();
    /// <summary>Saves and applies settings; returns problems to show (e.g. shortcut conflicts).</summary>
    IReadOnlyList<string> ApplySettings(AppSettings settings);
    /// <summary>Turns global shortcuts off while a key recorder has focus.</summary>
    void SuspendShortcuts(bool suspended);
    /// <summary>Folder of the recording currently in progress (must not be deleted), or null.</summary>
    string? ActiveRecordingDir { get; }
}

/// <summary>
/// The only window (SPEC §7): tabs on the left, page on the right, Save / Cancel / Apply.
/// Edits a copy of the settings; nothing changes until Apply or Save. One instance at a time
/// (enforced by the tray), closed with X or Esc, and released when closed.
/// </summary>
internal sealed partial class SettingsWindow : Window
{
    private readonly ISettingsHost _host;
    private readonly Dictionary<string, FrameworkElement> _pages;
    private AppSettings _edit;

    public SettingsWindow(ISettingsHost host, string? page = null)
    {
        _host = host;
        InitializeComponent();

        _pages = new()
        {
            ["General"] = GeneralPage, ["Shortcuts"] = ShortcutsPage, ["Audio"] = AudioPage,
            ["Transcription"] = TranscriptionPage, ["Output"] = OutputPage, ["Sounds"] = SoundsPage,
            ["Models"] = ModelsPage, ["Advanced"] = AdvancedPage, ["About"] = AboutPage,
        };

        FillChoices();
        foreach (var box in ShortcutBoxes())
        {
            box.RecordingChanged += _host.SuspendShortcuts;
            box.TextChanged += (_, _) => ShowShortcutProblems(LocalShortcutProblems());
        }

        _edit = _host.GetSettingsCopy();
        LoadFromSettings();
        ShowPage(page ?? "General");
    }

    /// <summary>Selects a tab, e.g. "About". Unknown names are ignored.</summary>
    public void ShowPage(string? page)
    {
        if (page is null)
            return;
        foreach (ListBoxItem item in Nav.Items)
            if ((string)item.Tag == page)
                Nav.SelectedItem = item;
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is not ListBoxItem { Tag: string tag } || _pages is null)
            return;
        foreach (var (name, el) in _pages)
            el.Visibility = name == tag ? Visibility.Visible : Visibility.Collapsed;
        PageScroller.ScrollToTop();
        if (tag == "Models") RefreshModels();
        if (tag == "Advanced") RefreshTempSummary();
    }

    // ───────────────────────────── Load / apply ─────────────────────────────

    private void FillChoices()
    {
        ThemeCombo.ItemsSource = new[]
        {
            new Choice(ThemePreference.FollowWindows, "Follow Windows"),
            new Choice(ThemePreference.Light, "Light"),
            new Choice(ThemePreference.Dark, "Dark"),
        };
        var clicks = new[]
        {
            new Choice(TrayClickAction.ShowMenu, "Open the menu"),
            new Choice(TrayClickAction.OpenTranscriptsFolder, "Open the transcripts folder"),
            new Choice(TrayClickAction.OpenLastTranscript, "Open the last transcript"),
            new Choice(TrayClickAction.ToggleMic, "Start / stop Mic"),
            new Choice(TrayClickAction.None, "Do nothing"),
        };
        LeftClickCombo.ItemsSource = clicks;
        DoubleClickCombo.ItemsSource = clicks.Where(c => (TrayClickAction)c.Value! != TrayClickAction.ShowMenu).ToArray();

        var behaviors = new[]
        {
            new Choice(TriggerBehavior.PushToTalk, "Push-to-talk"),
            new Choice(TriggerBehavior.Toggle, "Toggle"),
            new Choice(TriggerBehavior.Smart, "Smart"),
        };
        MicBehaviorCombo.ItemsSource = DeviceBehaviorCombo.ItemsSource = BothBehaviorCombo.ItemsSource = behaviors;

        LanguageCombo.ItemsSource = new[]
        {
            new Choice(TranscriptLanguage.English, "English"),
            new Choice(TranscriptLanguage.Hindi, "Hindi  (Phase 4)", Enabled: false),
            new Choice(TranscriptLanguage.Hinglish, "Hinglish  (Phase 4)", Enabled: false),
            new Choice(TranscriptLanguage.Auto, "Auto-detect  (Phase 4)", Enabled: false),
        };
        LayoutCombo.ItemsSource = new[]
        {
            new Choice(TextLayout.Paragraphs, "Paragraphs"),
            new Choice(TextLayout.SentencePerLine, "One sentence per line"),
        };
        TimestampsCombo.ItemsSource = new[]
        {
            new Choice(TimestampMode.Off, "Off"),
            new Choice(TimestampMode.EveryParagraph, "Every paragraph"),
            new Choice(TimestampMode.EveryLine, "Every line"),
        };
        LogLevelCombo.ItemsSource = new[] { "Error", "Warning", "Information", "Debug", "Verbose" }
            .Select(l => new Choice(l, l == "Information" ? "Information (default)" : l)).ToArray();

        ThreadsHint.Text = $"0 = automatic ({new TranscriptionSettings().EffectiveCpuThreads} on this PC)";
        ModelsFolderText.Text = _host.Paths.ModelsRoot;
        AboutText.Text = AboutInfo.Text;
    }

    /// <summary>Pushes <see cref="_edit"/> into the controls (bindings plus the few manual ones).</summary>
    private void LoadFromSettings()
    {
        RebindData();
        AutostartCheck.IsChecked = Autostart.IsEnabled;
        LoadMicrophones();
    }

    /// <summary>Refreshes only the data-bound controls (keeps unsaved mic/autostart choices).</summary>
    private void RebindData()
    {
        DataContext = null;
        DataContext = _edit;
        UpdatePatternPreview();
        ShowShortcutProblems(LocalShortcutProblems());
    }

    private void LoadMicrophones()
    {
        var items = new List<Choice> { new("", "Windows default") };
        items.AddRange(AudioDevices.ListMicrophones().Select(d => new Choice(d.Id, d.Name)));
        string selected = _edit.Audio.MicrophoneDeviceId ?? "";
        if (selected.Length > 0 && items.All(c => (string)c.Value! != selected))
            items.Add(new Choice(selected, "Saved microphone (not connected)"));
        MicCombo.ItemsSource = items;
        MicCombo.SelectedValue = selected;

        var outputs = new List<Choice> { new("", "All system audio (Windows default output)") };
        outputs.AddRange(AudioDevices.ListOutputs().Select(d => new Choice(d.Id, d.Name)));
        string output = _edit.Audio.OutputDeviceId ?? "";
        if (output.Length > 0 && outputs.All(c => (string)c.Value! != output))
            outputs.Add(new Choice(output, "Saved output (not connected)"));
        OutputCombo.ItemsSource = outputs;
        OutputCombo.SelectedValue = output;
    }

    /// <summary>Validates, then hands a copy to the app. Returns false if the user must fix something first.</summary>
    private bool TryApply()
    {
        var invalid = new[] { MinPttBox, SilenceBox, MaxLenBox, ThreadsBox, IdleBox }.FirstOrDefault(Validation.GetHasError);
        if (invalid is not null)
        {
            StatusText.Text = "Please enter a number in the highlighted box.";
            invalid.Focus();
            return false;
        }

        _edit.Audio.MicrophoneDeviceId = MicCombo.SelectedValue is string id && id.Length > 0 ? id : null;
        _edit.Audio.OutputDeviceId = OutputCombo.SelectedValue is string oid && oid.Length > 0 ? oid : null;
        SettingsStore.Normalize(_edit);

        try
        {
            if (AutostartCheck.IsChecked != Autostart.IsEnabled)
                Autostart.Set(AutostartCheck.IsChecked == true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not change autostart");
            StatusText.Text = "Couldn't change \"Start with Windows\": " + ex.Message;
            return false;
        }

        var problems = _host.ApplySettings(SettingsStore.Clone(_edit));
        LoadFromSettings(); // show normalized values
        ShowShortcutProblems(problems);
        StatusText.Text = problems.Count == 0 ? "Settings saved." : "Saved, but check the Shortcuts tab.";
        return problems.Count == 0;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (TryApply())
            Close();
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => TryApply();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _host.SuspendShortcuts(false); // in case a key box still had focus
        base.OnClosed(e);
    }

    // ───────────────────────────── Shortcuts tab ─────────────────────────────

    private IEnumerable<ShortcutBox> ShortcutBoxes() =>
        new[] { MicKey, DeviceKey, BothKey, PauseKey, CancelKey, OpenLastKey, PauseAllKey };

    /// <summary>Duplicates within TrayTra (checked live; conflicts with other apps are checked on Apply).</summary>
    private List<string> LocalShortcutProblems()
    {
        var names = new Dictionary<ShortcutBox, string>
        {
            [MicKey] = "Mic", [DeviceKey] = "Device", [BothKey] = "Both", [PauseKey] = "Pause / resume",
            [CancelKey] = "Cancel", [OpenLastKey] = "Open last transcript", [PauseAllKey] = "Pause all shortcuts",
        };
        var problems = new List<string>();
        var seen = new Dictionary<KeyGesture, string>();
        foreach (var box in ShortcutBoxes())
        {
            if (string.IsNullOrWhiteSpace(box.Text) || !KeyGesture.TryParse(box.Text, out var g))
                continue;
            if (seen.TryGetValue(g.Value, out var other))
                problems.Add($"{g} is used for both \"{other}\" and \"{names[box]}\".");
            else
                seen[g.Value] = names[box];
        }
        return problems;
    }

    private void ShowShortcutProblems(IReadOnlyList<string> problems) =>
        ShortcutProblems.Text = string.Join(Environment.NewLine, problems);

    private void ResetShortcuts_Click(object sender, RoutedEventArgs e)
    {
        bool paused = _edit.Shortcuts.AllPaused;
        _edit.Shortcuts = new ShortcutSettings { AllPaused = paused };
        RebindData();
        StatusText.Text = "Shortcuts reset. Click Save or Apply to use them.";
    }

    // ───────────────────────────── Output tab ─────────────────────────────

    private void PatternBox_TextChanged(object sender, TextChangedEventArgs e) => UpdatePatternPreview();

    private void UpdatePatternPreview()
    {
        if (PatternPreview is null)
            return;
        string name = FileNamer.Expand(PatternBox.Text, DateTime.Now, RecordingMode.Mic, _edit.Transcription.Language);
        PatternPreview.Text = "Example: " + name + ".txt";
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose where to save transcripts",
            InitialDirectory = Directory.Exists(_edit.Output.Folder) ? _edit.Output.Folder : AppPaths.DefaultTranscriptsDir,
        };
        if (dialog.ShowDialog(this) == true)
        {
            _edit.Output.Folder = dialog.FolderName;
            RebindData();
        }
    }

    // ───────────────────────────── Models tab ─────────────────────────────

    private void RefreshModels()
    {
        ModelList.Children.Clear();
        string root = _host.Paths.ModelsRoot;
        var parakeet = BuiltInModels.ParakeetV2English;
        AddModelRow(parakeet.DisplayName + " (English)", parakeet.License,
            BuiltInModels.IsInstalled(root, parakeet), BuiltInModels.ModelDir(root, parakeet), isDefault: true);
        AddModelRow("Silero VAD (speech detection)", "MIT",
            File.Exists(BuiltInModels.VadPath(root)), Path.GetDirectoryName(BuiltInModels.VadPath(root))!, isDefault: false);
        foreach (var later in new[] { "Hindi", "Hinglish", "Whisper turbo (Auto-detect)", "Speaker labels" })
            ModelList.Children.Add(new TextBlock { Text = $"{later} — available in a later phase", Opacity = 0.6, Margin = new Thickness(0, 4, 0, 4) });
    }

    private void AddModelRow(string name, string license, bool installed, string dir, bool isDefault)
    {
        long bytes = Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;
        string status = installed ? $"Installed · {bytes / 1024.0 / 1024.0:N0} MB" : "Not installed";
        var row = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
        row.Children.Add(new TextBlock { Text = name + (isDefault ? "  ·  default" : ""), FontWeight = FontWeights.SemiBold });
        row.Children.Add(new TextBlock { Text = $"{status}  ·  {license}", Opacity = 0.75 });
        ModelList.Children.Add(row);
    }

    private void OpenModelsFolder_Click(object sender, RoutedEventArgs e) => Shell.OpenFolder(_host.Paths.ModelsRoot);

    // ───────────────────────────── Advanced tab ─────────────────────────────

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Shell.OpenFolder(_host.Paths.LogsDir);

    private List<string> UnfinishedRecordingDirs()
    {
        string temp = _host.Paths.RecordingTempDir;
        if (!Directory.Exists(temp))
            return new();
        string? active = _host.ActiveRecordingDir;
        return Directory.GetDirectories(temp)
            .Where(d => !string.Equals(d, active, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void RefreshTempSummary()
    {
        var dirs = UnfinishedRecordingDirs();
        long bytes = dirs.Sum(d => new DirectoryInfo(d).EnumerateFiles().Sum(f => f.Length));
        TempSummary.Text = dirs.Count == 0
            ? "No unfinished recordings."
            : $"{dirs.Count} unfinished recording(s), {bytes / 1024.0 / 1024.0:N1} MB, in {_host.Paths.RecordingTempDir}";
        ClearTempButton.IsEnabled = dirs.Count > 0;
    }

    private void ClearTemp_Click(object sender, RoutedEventArgs e)
    {
        var dirs = UnfinishedRecordingDirs();
        if (MessageBox.Show(this, $"Permanently delete {dirs.Count} unfinished recording(s)? They have not been transcribed.",
                "Delete unfinished recordings", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        foreach (var d in dirs)
            Recording.RecordingController.TryDelete(d);
        RefreshTempSummary();
    }
}

/// <summary>Version and credits, shown on the About tab.</summary>
internal static class AboutInfo
{
    public static string Version => typeof(AboutInfo).Assembly.GetName().Version?.ToString(3) ?? "";

    public static string Text =>
        $"TrayTra {Version}\nOffline speech-to-text in your system tray.\n\n" +
        "Everything runs on this PC. No audio or text is sent anywhere.\n\n" +
        "Credits & licenses\n" +
        "• NVIDIA Parakeet TDT 0.6B v2 — CC-BY-4.0 (attribution: NVIDIA)\n" +
        "• Silero VAD — MIT\n" +
        "• sherpa-onnx (k2-fsa) — Apache-2.0\n" +
        "• ONNX Runtime — MIT\n" +
        "• NAudio — MIT\n" +
        "• H.NotifyIcon — MIT\n" +
        "• Windows Community Toolkit (notifications) — MIT\n" +
        "• Serilog — Apache-2.0\n" +
        "• Python — PSF License\n" +
        "• NumPy — BSD-3-Clause\n" +
        "• PyInstaller — GPL-2.0 with bootloader exception (packaging only)";
}
