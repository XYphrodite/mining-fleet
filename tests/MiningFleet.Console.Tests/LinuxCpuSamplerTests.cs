using System.Diagnostics;
using MiningFleet.Agent;

namespace MiningFleet.Console.Tests;

public class LinuxCpuSamplerTests
{
    [Fact]
    public void ProcStat_counts_iowait_as_idle_and_does_not_double_count_guest()
    {
        string[] lines = ["cpu  100 20 30 400 50 6 7 8 9 10", "cpu0 1", "cpu1 1", "intr 123"];
        Assert.True(LinuxCpuSampler.TryParseProcStat(lines, out var total, out var idle, out var cores));
        Assert.Equal(621, total);
        Assert.Equal(450, idle);
        Assert.Equal(2, cores);
    }

    [Fact]
    public void ProcStat_rejects_missing_or_malformed_counters()
    {
        Assert.False(LinuxCpuSampler.TryParseProcStat(["cpu 1 2 bad 4", "cpu0 0"], out _, out _, out _));
        Assert.False(LinuxCpuSampler.TryParseProcStat(["cpu 1 2 3 4"], out _, out _, out _));
    }

    [Fact]
    public void Subtracts_miner_share_from_whole_machine_load()
    {
        var old = new LinuxCpuSampler.CpuSnapshot(1000, 400, 4, 0, new Dictionary<(int, long), long> { [(42, 1)] = 0 });
        var current = new LinuxCpuSampler.CpuSnapshot(1400, 500, 4, Stopwatch.Frequency,
            new Dictionary<(int, long), long> { [(42, 1)] = 2 * TimeSpan.TicksPerSecond });
        var result = LinuxCpuSampler.Calculate(old, current);
        Assert.True(result.Usable);
        Assert.Equal(75, result.Total);
        Assert.Equal(50, result.Miner);
        Assert.Equal(25, result.Other);
    }

    [Fact]
    public void Miner_restart_does_not_get_counted_as_external_load()
    {
        var old = new LinuxCpuSampler.CpuSnapshot(100, 50, 2, 0, new Dictionary<(int, long), long> { [(42, 1)] = 1 });
        var current = new LinuxCpuSampler.CpuSnapshot(200, 80, 2, Stopwatch.Frequency,
            new Dictionary<(int, long), long> { [(42, 2)] = 10 });
        Assert.False(LinuxCpuSampler.Calculate(old, current).Usable);
    }

    [Fact]
    public void Agent_readers_are_safe_on_linux()
    {
        if (!OperatingSystem.IsLinux()) return;
        var load = new SystemLoadReader();
        Assert.False(load.Read().Usable); // First reading primes the counters.
        using var resources = new ResourceUsageReader();
        Assert.False(resources.Read(null, null).CpuUsable);
    }
}
