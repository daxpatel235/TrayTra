using Microsoft.Toolkit.Uwp.Notifications;
using Serilog;

namespace TrayTra.Platform;

/// <summary>
/// How a toast behaves: <see cref="Tag"/> makes a newer toast with the same tag replace the older one,
/// <see cref="Silent"/> plays no sound, <see cref="ExpiresAfter"/> removes it from Action Center.
/// </summary>
internal readonly record struct ToastOptions(string? Tag = null, bool Silent = false, TimeSpan? ExpiresAfter = null);

/// <summary>
/// Windows toast notifications. A notification can carry a file path (clicking it opens the file) or
/// buttons that send a command back to the app. Works for unpackaged apps: the toolkit registers
/// TrayTra's app id under HKCU on first use.
/// </summary>
internal sealed class Notifier
{
    private const string ArgAction = "action";
    private const string ArgPath = "path";
    private const string ArgCommand = "command";

    private readonly Action<string> _openFile;
    private readonly Action<string>? _onCommand;

    /// <param name="openFile">Called (background thread) when a toast with a file is clicked.</param>
    /// <param name="onCommand">Called (background thread) when a toast button is clicked.</param>
    public Notifier(Action<string> openFile, Action<string>? onCommand = null)
    {
        _openFile = openFile;
        _onCommand = onCommand;
        try
        {
            // Raised on a background thread when the user clicks a toast (also after Windows
            // relaunches TrayTra from the Action Center).
            ToastNotificationManagerCompat.OnActivated += e =>
            {
                var args = ToastArguments.Parse(e.Argument);
                if (!args.TryGetValue(ArgAction, out var action))
                    return;
                if (action == "open" && args.TryGetValue(ArgPath, out var path))
                    _openFile(path);
                else if (action == "command" && args.TryGetValue(ArgCommand, out var command))
                    _onCommand?.Invoke(command);
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Toast activation unavailable");
        }
    }

    public void Show(string title, string message, string? openPathOnClick = null, ToastOptions options = default)
    {
        try
        {
            var b = new ToastContentBuilder()
                .AddText(title)
                .AddText(message);
            if (openPathOnClick is not null)
                b.AddArgument(ArgAction, "open").AddArgument(ArgPath, openPathOnClick);
            else
                b.AddArgument(ArgAction, "none");
            if (options.Silent)
                b.AddAudio(new ToastAudio { Silent = true });
            b.Show(toast =>
            {
                if (options.Tag is not null)
                {
                    // A newer toast with the same tag replaces the older one instead of piling up.
                    toast.Tag = options.Tag;
                    toast.Group = "traytra";
                }
                if (options.ExpiresAfter is { } after)
                    toast.ExpirationTime = DateTimeOffset.Now + after; // removed from Action Center then
            });
        }
        catch (Exception ex)
        {
            // Notifications disabled by policy, Focus Assist quirks, etc. Never crash for a toast.
            Log.Warning(ex, "Could not show notification: {Title} — {Message}", title, message);
        }
    }

    /// <summary>Removes the toast with this tag (shown with <see cref="ToastOptions.Tag"/>) from the screen and Action Center.</summary>
    public void Remove(string tag)
    {
        try { ToastNotificationManagerCompat.History.Remove(tag, "traytra"); }
        catch (Exception ex) { Log.Debug(ex, "Could not remove toast {Tag}", tag); }
    }

    /// <summary>A toast with buttons; clicking one calls onCommand(command).</summary>
    public void ShowWithButtons(string title, string message, params (string Label, string Command)[] buttons)
    {
        try
        {
            var b = new ToastContentBuilder()
                .AddText(title)
                .AddText(message)
                .AddArgument(ArgAction, "none");
            foreach (var (label, command) in buttons)
            {
                b.AddButton(new ToastButton()
                    .SetContent(label)
                    .AddArgument(ArgAction, "command")
                    .AddArgument(ArgCommand, command));
            }
            b.Show();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not show notification: {Title} — {Message}", title, message);
        }
    }

    /// <summary>Removes TrayTra's toasts and registration (used by the uninstaller later).</summary>
    public static void Uninstall()
    {
        try { ToastNotificationManagerCompat.Uninstall(); }
        catch (Exception ex) { Log.Warning(ex, "Toast uninstall failed"); }
    }
}
