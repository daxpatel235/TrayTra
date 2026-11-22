using System.Runtime.InteropServices;

namespace TrayTra.Core;

/// <summary>
/// The CPU's real cores, for choosing how many threads speech recognition uses. Hyper-threads
/// (SMT) don't speed up this kind of math, and on hybrid CPUs (Intel P+E cores, Apple Silicon) the
/// fast threads would wait for the slow ones, so the count is of performance cores only.
/// Falls back to half the logical processors when the OS can't say.
/// </summary>
public static class CpuInfo
{
    /// <summary>Physical performance cores (at least 1).</summary>
    public static int PerformanceCores { get; } = Detect();

    private static int Detect()
    {
        int found = 0;
        try
        {
            if (OperatingSystem.IsWindows())
                found = WindowsPerformanceCores();
            else if (OperatingSystem.IsMacOS())
                found = SysctlInt("hw.perflevel0.physicalcpu") is > 0 and var p ? p : SysctlInt("hw.physicalcpu");
            else if (OperatingSystem.IsLinux())
                found = LinuxPerformanceCores();
        }
        catch (Exception)
        {
            found = 0; // unknown: use the fallback
        }
        return found > 0 ? Math.Min(found, Environment.ProcessorCount) : Math.Max(1, Environment.ProcessorCount / 2);
    }

    // ───────────── Windows ─────────────

    private const int RelationProcessorCore = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref int length);

    /// <summary>
    /// One SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX record per physical core; its EfficiencyClass
    /// (byte 9) is higher for faster cores, so only the highest class counts.
    /// </summary>
    private static int WindowsPerformanceCores()
    {
        int length = 0;
        GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref length);
        if (length <= 0)
            return 0;
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length))
                return 0;
            var classes = new List<byte>();
            for (int offset = 0; offset + 10 <= length;)
            {
                int size = Marshal.ReadInt32(buffer, offset + 4);
                if (size <= 0)
                    break;
                classes.Add(Marshal.ReadByte(buffer, offset + 9));
                offset += size;
            }
            return classes.Count == 0 ? 0 : classes.Count(c => c == classes.Max());
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ───────────── macOS ─────────────

    [DllImport("libc", EntryPoint = "sysctlbyname")]
    private static extern int SysCtlByName(string name, out int value, ref IntPtr size, IntPtr newValue, IntPtr newSize);

    private static int SysctlInt(string name)
    {
        IntPtr size = 4;
        return SysCtlByName(name, out int value, ref size, IntPtr.Zero, IntPtr.Zero) == 0 ? value : 0;
    }

    // ───────────── Linux ─────────────

    /// <summary>
    /// Distinct cores from sysfs topology; on Intel hybrid CPUs only those listed under
    /// /sys/devices/cpu_core (the P-cores).
    /// </summary>
    private static int LinuxPerformanceCores()
    {
        const string cpus = "/sys/devices/system/cpu";
        HashSet<int>? pCpus = File.Exists("/sys/devices/cpu_core/cpus")
            ? ParseCpuList(File.ReadAllText("/sys/devices/cpu_core/cpus")) : null;
        var cores = new HashSet<string>();
        foreach (string dir in Directory.EnumerateDirectories(cpus, "cpu*"))
        {
            if (!int.TryParse(Path.GetFileName(dir)[3..], out int id) || (pCpus is not null && !pCpus.Contains(id)))
                continue;
            string topo = Path.Combine(dir, "topology");
            string? siblings = new[] { "core_cpus_list", "thread_siblings_list" }
                .Select(f => Path.Combine(topo, f)).Where(File.Exists).Select(f => File.ReadAllText(f).Trim()).FirstOrDefault();
            if (siblings is not null)
                cores.Add(siblings);
        }
        return cores.Count;
    }

    /// <summary>"0-3,8,10-11" → {0,1,2,3,8,10,11}.</summary>
    internal static HashSet<int> ParseCpuList(string list)
    {
        var set = new HashSet<int>();
        foreach (string part in list.Trim().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] r = part.Split('-');
            if (r.Length == 2 && int.TryParse(r[0], out int a) && int.TryParse(r[1], out int b))
                for (int i = a; i <= b; i++) set.Add(i);
            else if (int.TryParse(part, out int one))
                set.Add(one);
        }
        return set;
    }
}
