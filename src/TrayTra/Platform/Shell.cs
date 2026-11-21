using System.Diagnostics;
using Serilog;

namespace TrayTra.Platform;

/// <summary>Opening files and folders with their default apps.</summary>
internal static class Shell
{
    public static void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not open {Path}", path);
        }
    }

    public static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Open(folder);
    }
}
