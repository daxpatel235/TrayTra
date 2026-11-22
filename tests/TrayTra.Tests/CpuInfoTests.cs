using TrayTra.Core;
using TrayTra.Core.Settings;

namespace TrayTra.Tests;

public class CpuInfoTests
{
    [Fact]
    public void Performance_cores_are_real_cores_of_this_machine()
    {
        Assert.InRange(CpuInfo.PerformanceCores, 1, Environment.ProcessorCount);
    }

    [Fact]
    public void Automatic_threads_use_the_performance_cores_up_to_eight()
    {
        Assert.Equal(Math.Clamp(CpuInfo.PerformanceCores, 1, 8), new TranscriptionSettings().EffectiveCpuThreads);
        Assert.Equal(3, new TranscriptionSettings { CpuThreads = 3 }.EffectiveCpuThreads); // a chosen number wins
    }

    [Theory]
    [InlineData("0-3", new[] { 0, 1, 2, 3 })]
    [InlineData("0-1,8,10-11\n", new[] { 0, 1, 8, 10, 11 })]
    [InlineData("5", new[] { 5 })]
    [InlineData("", new int[0])]
    public void Linux_cpu_lists_are_parsed(string list, int[] expected)
    {
        Assert.Equal(expected.Order(), CpuInfo.ParseCpuList(list).Order());
    }
}
