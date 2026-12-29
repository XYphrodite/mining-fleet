using System.Diagnostics;
using System.Globalization;

namespace MiningFleet.Agent;

/// <summary>Linux CPU samples. An uncertain miner snapshot must never be treated as external load.</summary>
public sealed class LinuxCpuSampler
{
    private readonly string[] _minerNames;
    private CpuSnapshot? _previous;

    public LinuxCpuSampler(params string[] minerNames) => _minerNames = minerNames;

    public void Reset() => _previous = null;

    public (bool Usable, double Total, double Miner, double Other) Read()
    {
        try
        {
            var lines = File.ReadAllLines("/proc/stat");
            if (!TryParseProcStat(lines, out var total, out var idle, out var cores))
            {
                Reset();
                return default;
            }

            var miners = new Dictionary<(int Pid, long Start), long>();
            foreach (var name in _minerNames)
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        // Include start time so a reused PID cannot inherit the prior process's CPU time.
                        miners[(process.Id, process.StartTime.ToUniversalTime().Ticks)] = process.TotalProcessorTime.Ticks;
                    }
                }
            }

            var current = new CpuSnapshot(total, idle, cores, Stopwatch.GetTimestamp(), miners);
            var previous = _previous;
            _previous = current;
            return previous is null ? default : Calculate(previous, current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                   or System.ComponentModel.Win32Exception or NotSupportedException or ArgumentException)
        {
            Reset();
            return default;
        }
    }

    public sealed record CpuSnapshot(long Total, long Idle, int Cores, long Timestamp,
        IReadOnlyDictionary<(int Pid, long Start), long> MinerTicks);

    public static (bool Usable, double Total, double Miner, double Other) Calculate(CpuSnapshot previous, CpuSnapshot current)
    {
        var totalDelta = current.Total - previous.Total;
        var idleDelta = current.Idle - previous.Idle;
        var elapsed = (current.Timestamp - previous.Timestamp) / (double)Stopwatch.Frequency;
        if (totalDelta <= 0 || idleDelta < 0 || idleDelta > totalDelta || elapsed <= 0 ||
            current.Cores <= 0 || current.Cores != previous.Cores ||
            current.MinerTicks.Count != previous.MinerTicks.Count)
            return default;

        long minerTicks = 0;
        foreach (var (key, value) in current.MinerTicks)
        {
            if (!previous.MinerTicks.TryGetValue(key, out var old) || value < old) return default;
            minerTicks += value - old;
        }

        var total = Math.Clamp(100.0 * (totalDelta - idleDelta) / totalDelta, 0, 100);
        var miner = Math.Clamp(100.0 * minerTicks / TimeSpan.TicksPerSecond / elapsed / current.Cores, 0, 100);
        return (true, Math.Round(total, 1), Math.Round(miner, 1), Math.Round(Math.Max(0, total - miner), 1));
    }

    public static bool TryParseProcStat(string[] lines, out long total, out long idle, out int cores)
    {
        total = idle = 0;
        cores = 0;
        var aggregate = lines.FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
        if (aggregate is null) return false;
        var fields = aggregate.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // user, nice, system and idle are mandatory; guest is excluded (already in user/nice).
        if (fields.Length < 5) return false;
        for (var i = 1; i < Math.Min(fields.Length, 9); i++)
        {
            if (!long.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return false;
            try { total = checked(total + value); }
            catch (OverflowException) { return false; }
            if (i is 4 or 5) idle += value; // idle + iowait
        }
        cores = lines.Count(l => l.StartsWith("cpu", StringComparison.Ordinal) && l.Length > 3 && char.IsDigit(l[3]));
        return total > 0 && cores > 0;
    }
}
