using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Serilog;

namespace TrayTra.Platform;

/// <summary>
/// Windows' uninstaller for TrayTra: unins000.exe, written next to TrayTra.exe by the Inno Setup
/// installer. Development builds have none.
/// </summary>
internal static partial class Uninstaller
{
    [GeneratedRegex(@"^unins(\d{3})\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex UninstallerName();

    /// <summary>The uninstaller in the app folder, or null (not installed with the setup program).</summary>
    public static string? Find(string? appDir = null)
    {
        appDir ??= AppContext.BaseDirectory;
        try
        {
            // Inno Setup normally uses unins000; it picks the next number only if that one is taken.
            // Each uninstaller needs its matching .dat log.
            return Directory.EnumerateFiles(appDir, "unins*.exe")
                .Select(path => (path, match: UninstallerName().Match(Path.GetFileName(path))))
                .Where(x => x.match.Success && File.Exists(Path.ChangeExtension(x.path, ".dat")))
                .OrderByDescending(x => int.Parse(x.match.Groups[1].Value))
                .Select(x => x.path)
                .FirstOrDefault();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Starts the uninstaller (Windows asks for administrator permission first). Returns false with a
    /// message to show when it could not start; false with a null message when the user declined
    /// the permission prompt.
    /// </summary>
    public static bool TryStart(out string? problem)
    {
        problem = null;
        string? path = Find();
        if (path is null)
        {
            problem = "This copy of TrayTra was not installed with the setup program, so there is nothing to uninstall.\n\n" +
                      "To remove an installed TrayTra, use Windows Settings → Apps → Installed apps.";
            return false;
        }
        try
        {
            Log.Information("Starting the uninstaller {Path}", path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED: "No" on the permission prompt
        {
            Log.Information("Uninstall cancelled at the permission prompt");
            return false;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not start the uninstaller");
            problem = $"The uninstaller could not be started:\n{ex.Message}\n\nUse Windows Settings → Apps → Installed apps instead.";
            return false;
        }
    }
}
