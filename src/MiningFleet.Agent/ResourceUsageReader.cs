using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace MiningFleet.Agent;

/// <summary>Raw per-resource load sample with own miners separated from external workloads.</summary>
public readonly record struct ResourceLoadSample(
    bool CpuUsable,
    double TotalCpuPercent,
    double MinerCpuPercent,
    double OtherCpuPercent,
    bool GpuUsable,
    double TotalGpuPercent,
    double MinerGpuPercent,
    double OtherGpuPercent,
    double UsedVramMb,
    double MinerVramMb,
    double OtherVramMb,
    string? TopGpuProcess);

/// <summary>
/// Cheap, once-a-second CPU, GPU and VRAM sampler built for control loops.
///
/// CPU load uses GetSystemTimes minus all miner processes (xmrig, lolMiner, SRBMiner-MULTI).
/// GPU 3D/Compute utilization and dedicated VRAM per process come from Windows PDH English
/// wildcard counters, which work from session 0 across NVIDIA, AMD and Intel cards without
/// spawning nvidia-smi or walking LibreHardwareMonitor.
/// </summary>
public sealed class ResourceUsageReader : IDisposable
{
    private static readonly string[] MinerProcessNames = ["xmrig", "lolMiner", "SRBMiner-MULTI"];

    private static readonly HashSet<string> DesktopNoiseProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm",
        "csrss",
        "explorer",
        "SearchHost",
        "StartMenuExperienceHost",
        "ShellExperienceHost",
        "TextInputHost",
        "ApplicationFrameHost",
        "Taskmgr",
        "mining-fleet-agent",
        "xmrig-fleet-agent",
        "WUDFHost",
        "LogonUI",
        "LockApp",
        "WidgetBoard",
        "RadeonSoftware",
        "AMDRSServ",
        "NVIDIA Overlay",
        "NVIDIA Share",
        "NVDisplay.Container",
        "nvcontainer",
        "GameBar",
        "GameBarFTServer",
        "RuntimeBroker",
        "svchost",
        "Idle",
        "System",
    };

    private const uint ErrorSuccess = 0;
    private const uint PdhCstatusNewData = 0x00000001;
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFmtDouble = 0x00000200;

    private long _lastIdle, _lastKernel, _lastUser;
    private long _lastMinerCpuTicks;
    private bool _cpuPrimed;
    private readonly LinuxCpuSampler _linuxCpu = new(MinerProcessNames);

    private IntPtr _pdhQuery;
    private IntPtr _gpuEngineCounter;
    private IntPtr _gpuProcessMemCounter;
    private IntPtr _gpuAdapterMemCounter;
    private bool _pdhInitAttempted;
    private bool _pdhPrimed;

    public ResourceLoadSample Read(int? cpuMinerPid, int? gpuMinerPid)
    {
        var (cpuUsable, totalCpu, minerCpu, otherCpu) = ReadCpu();
        var (gpuUsable, totalGpu, minerGpu, otherGpu, usedVram, minerVram, otherVram, topGpu) =
            ReadGpuAndVram(cpuMinerPid, gpuMinerPid);

        return new ResourceLoadSample(
            cpuUsable, totalCpu, minerCpu, otherCpu,
            gpuUsable, totalGpu, minerGpu, otherGpu,
            usedVram, minerVram, otherVram, topGpu);
    }

    private (bool Usable, double Total, double Miner, double Other) ReadCpu()
    {
        if (OperatingSystem.IsLinux()) return _linuxCpu.Read();
        if (!OperatingSystem.IsWindows() || !GetSystemTimes(out var idle, out var kernel, out var user))
            return (false, 0, 0, 0);

        var idleTicks = ToTicks(idle);
        var kernelTicks = ToTicks(kernel);
        var userTicks = ToTicks(user);
        var (minerTicks, minerKnown) = ReadAllMinersCpuTicks();

        if (!_cpuPrimed)
        {
            (_lastIdle, _lastKernel, _lastUser, _lastMinerCpuTicks) = (idleTicks, kernelTicks, userTicks, minerTicks);
            _cpuPrimed = true;
            return (false, 0, 0, 0);
        }

        var totalDelta = (kernelTicks - _lastKernel) + (userTicks - _lastUser);
        var idleDelta = idleTicks - _lastIdle;
        var minerDelta = minerTicks - _lastMinerCpuTicks;
        (_lastIdle, _lastKernel, _lastUser, _lastMinerCpuTicks) = (idleTicks, kernelTicks, userTicks, minerTicks);

        if (totalDelta <= 0 || minerDelta < 0 || !minerKnown)
            return (false, 0, 0, 0);

        var total = Math.Clamp(100.0 * (totalDelta - idleDelta) / totalDelta, 0, 100);
        var miner = Math.Clamp(100.0 * minerDelta / totalDelta, 0, 100);
        var other = Math.Max(0, total - miner);
        return (true, Math.Round(total, 1), Math.Round(miner, 1), Math.Round(other, 1));
    }

    private static (long Ticks, bool Known) ReadAllMinersCpuTicks()
    {
        long ticks = 0;
        var known = true;
        foreach (var name in MinerProcessNames)
        {
            Process[] found;
            try { found = Process.GetProcessesByName(name); }
            catch (InvalidOperationException) { return (0, false); }

            foreach (var p in found)
            {
                try { ticks += p.TotalProcessorTime.Ticks; }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    known = false;
                }
                finally { p.Dispose(); }
            }
        }
        return (ticks, known);
    }

    private (bool Usable, double TotalGpu, double MinerGpu, double OtherGpu, double UsedVramMb, double MinerVramMb, double OtherVramMb, string? TopGpu)
        ReadGpuAndVram(int? cpuMinerPid, int? gpuMinerPid)
    {
        if (!OperatingSystem.IsWindows()) return (false, 0, 0, 0, 0, 0, 0, null);
        if (!EnsurePdhOpen()) return (false, 0, 0, 0, 0, 0, 0, null);

        if (PdhCollectQueryData(_pdhQuery) != ErrorSuccess)
            return (false, 0, 0, 0, 0, 0, 0, null);

        if (!_pdhPrimed)
        {
            _pdhPrimed = true;
            return (false, 0, 0, 0, 0, 0, 0, null);
        }

        var engineSamples = ReadCounterArray(_gpuEngineCounter);
        var procMemSamples = ReadCounterArray(_gpuProcessMemCounter);
        var adapterMemSamples = ReadCounterArray(_gpuAdapterMemCounter);

        var processNames = SnapshotProcessNames();
        var minerPids = BuildMinerPidSet(processNames, cpuMinerPid, gpuMinerPid);

        return AggregateGpuSamples(
            engineSamples,
            procMemSamples,
            adapterMemSamples,
            processNames,
            minerPids,
            gpuMinerRunning: gpuMinerPid is not null);
    }

    /// <summary>
    /// Pure aggregation of PDH GPU Engine and GPU Process/Adapter Memory counters.
    /// Kept static and free of Win32 calls so tests can verify filtering, miner subtraction,
    /// desktop-noise exclusion and unattributed-miner safety on any platform.
    /// </summary>
    public static (bool Usable, double TotalGpu, double MinerGpu, double OtherGpu, double UsedVramMb, double MinerVramMb, double OtherVramMb, string? TopGpu)
        AggregateGpuSamples(
            IReadOnlyList<(string Instance, double Value)> engineSamples,
            IReadOnlyList<(string Instance, double Value)> processMemSamples,
            IReadOnlyList<(string Instance, double Value)> adapterMemSamples,
            IReadOnlyDictionary<int, string> processNames,
            IReadOnlySet<int> minerPids,
            bool gpuMinerRunning)
    {
        if (engineSamples.Count == 0 && processMemSamples.Count == 0 && adapterMemSamples.Count == 0)
            return (false, 0, 0, 0, 0, 0, 0, null);

        var gpuByPid = new Dictionary<int, double>();
        foreach (var (instance, value) in engineSamples)
        {
            if (value <= 0 || !double.IsFinite(value)) continue;
            var parsed = ParseGpuEngineInstance(instance);
            if (parsed is null || !IsActiveGpuEngine(parsed.Value.EngineType)) continue;
            gpuByPid[parsed.Value.Pid] = gpuByPid.GetValueOrDefault(parsed.Value.Pid) + value;
        }

        var vramMbByPid = new Dictionary<int, double>();
        foreach (var (instance, bytes) in processMemSamples)
        {
            if (bytes <= 0 || !double.IsFinite(bytes)) continue;
            var pid = ParseGpuProcessMemoryInstance(instance);
            if (pid is null) continue;
            vramMbByPid[pid.Value] = vramMbByPid.GetValueOrDefault(pid.Value) + (bytes / (1024.0 * 1024.0));
        }

        double adapterVramMb = 0;
        foreach (var (_, bytes) in adapterMemSamples)
        {
            if (bytes > 0 && double.IsFinite(bytes))
                adapterVramMb += bytes / (1024.0 * 1024.0);
        }

        double totalGpu = 0, minerGpu = 0, otherGpu = 0;
        double sumProcVramMb = 0, minerVramMb = 0, otherVramMb = 0;
        string? topProcess = null;
        double topScore = 0;

        var allPids = new HashSet<int>(gpuByPid.Keys);
        allPids.UnionWith(vramMbByPid.Keys);

        foreach (var pid in allPids)
        {
            var g = gpuByPid.GetValueOrDefault(pid);
            var v = vramMbByPid.GetValueOrDefault(pid);
            // Guard against corrupted/virtual-surface PDH process memory spikes (e.g. overlays reporting hundreds of GB).
            if (adapterVramMb > 0 && v > adapterVramMb * 1.5)
                v = 0;
            totalGpu += g;
            sumProcVramMb += v;

            processNames.TryGetValue(pid, out var name);
            var isMiner = minerPids.Contains(pid) || (name is not null && IsMinerProcessName(name));
            if (isMiner)
            {
                minerGpu += g;
                minerVramMb += v;
                continue;
            }

            if (name is not null && DesktopNoiseProcesses.Contains(name))
                continue;

            otherGpu += g;
            otherVramMb += v;

            // Rank top external GPU consumer by GPU % plus VRAM weight (1024 MB ~= 15% GPU).
            var score = g + (v / 1024.0) * 15.0;
            if (score > topScore && (g >= 1.0 || v >= 64.0))
            {
                topScore = score;
                var label = string.IsNullOrWhiteSpace(name) ? $"pid {pid}" : name;
                topProcess = $"{label} ({g:0.#}% GPU, {v:0} MB VRAM)";
            }
        }

        var usedVramMb = adapterVramMb > 0 ? adapterVramMb : sumProcVramMb;
        if (adapterVramMb > 0)
            otherVramMb = Math.Min(otherVramMb, Math.Max(0, adapterVramMb - minerVramMb));
        totalGpu = Math.Clamp(totalGpu, 0, 100);
        minerGpu = Math.Clamp(minerGpu, 0, 100);
        otherGpu = Math.Clamp(otherGpu, 0, 100);

        // Safety guard: if our GPU miner is running but produced zero attributed GPU/VRAM while the
        // card is heavily loaded, treat the sample as unusable so we never mistake our own miner
        // for external load.
        if (gpuMinerRunning && minerGpu < 0.5 && minerVramMb < 50 && totalGpu > 50)
            return (false, Math.Round(totalGpu, 1), 0, 0, Math.Round(usedVramMb, 0), 0, 0, null);

        return (
            true,
            Math.Round(totalGpu, 1),
            Math.Round(minerGpu, 1),
            Math.Round(otherGpu, 1),
            Math.Round(usedVramMb, 0),
            Math.Round(minerVramMb, 0),
            Math.Round(otherVramMb, 0),
            topProcess);
    }

    /// <summary>Parses a PDH GPU Engine instance name such as <c>pid_1234_luid_0x0_..._engtype_3D</c>.</summary>
    public static (int Pid, string EngineType)? ParseGpuEngineInstance(string instance)
    {
        var pid = ParseGpuProcessMemoryInstance(instance);
        if (pid is null) return null;

        const string marker = "_engtype_";
        var idx = instance.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;

        var engineType = instance[(idx + marker.Length)..].Trim();
        return engineType.Length == 0 ? null : (pid.Value, engineType);
    }

    /// <summary>Parses the leading <c>pid_&lt;N&gt;_</c> segment from a PDH GPU counter instance name.</summary>
    public static int? ParseGpuProcessMemoryInstance(string instance)
    {
        if (string.IsNullOrWhiteSpace(instance)) return null;
        if (!instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return null;

        var end = instance.IndexOf('_', 4);
        var slice = end > 4 ? instance.AsSpan(4, end - 4) : instance.AsSpan(4);
        return int.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && pid > 0
            ? pid
            : null;
    }

    /// <summary>Counts 3D, Compute and CUDA engines; skips VideoDecode and Copy background noise.</summary>
    public static bool IsActiveGpuEngine(string engineType) =>
        engineType.Equals("3D", StringComparison.OrdinalIgnoreCase)
        || engineType.StartsWith("Compute", StringComparison.OrdinalIgnoreCase)
        || engineType.StartsWith("Cuda", StringComparison.OrdinalIgnoreCase);

    private static bool IsMinerProcessName(string name) =>
        MinerProcessNames.Any(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase));

    private static HashSet<int> BuildMinerPidSet(IReadOnlyDictionary<int, string> processNames, int? cpuPid, int? gpuPid)
    {
        var set = new HashSet<int>();
        if (cpuPid is > 0) set.Add(cpuPid.Value);
        if (gpuPid is > 0) set.Add(gpuPid.Value);
        foreach (var (pid, name) in processNames)
            if (IsMinerProcessName(name)) set.Add(pid);
        return set;
    }

    private static Dictionary<int, string> SnapshotProcessNames()
    {
        var map = new Dictionary<int, string>();
        Process[] snapshot;
        try { snapshot = Process.GetProcesses(); }
        catch (InvalidOperationException) { return map; }

        foreach (var p in snapshot)
        {
            try { map[p.Id] = p.ProcessName; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally { p.Dispose(); }
        }
        return map;
    }

    private bool EnsurePdhOpen()
    {
        if (_pdhQuery != IntPtr.Zero) return true;
        if (_pdhInitAttempted) return false;
        _pdhInitAttempted = true;

        if (PdhOpenQueryW(null, IntPtr.Zero, out var query) != ErrorSuccess)
            return false;

        var okEngine = PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out var cEngine) == ErrorSuccess;
        var okProcMem = PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out var cProcMem) == ErrorSuccess;
        var okAdapterMem = PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out var cAdapterMem) == ErrorSuccess;

        if (!okEngine && !okProcMem)
        {
            PdhCloseQuery(query);
            return false;
        }

        _pdhQuery = query;
        _gpuEngineCounter = okEngine ? cEngine : IntPtr.Zero;
        _gpuProcessMemCounter = okProcMem ? cProcMem : IntPtr.Zero;
        _gpuAdapterMemCounter = okAdapterMem ? cAdapterMem : IntPtr.Zero;
        return true;
    }

    private static List<(string Instance, double Value)> ReadCounterArray(IntPtr counter)
    {
        var list = new List<(string, double)>();
        if (counter == IntPtr.Zero) return list;

        uint bufferSize = 0;
        uint itemCount = 0;
        var status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount, IntPtr.Zero);
        if (status != PdhMoreData || bufferSize == 0) return list;

        var buffer = Marshal.AllocHGlobal((int)bufferSize);
        try
        {
            status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount, buffer);
            if (status != ErrorSuccess) return list;

            var itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
            for (var i = 0; i < itemCount; i++)
            {
                var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(IntPtr.Add(buffer, i * itemSize));
                if (item.FmtValue.CStatus is not (ErrorSuccess or PdhCstatusNewData)) continue;
                var name = Marshal.PtrToStringUni(item.SzName);
                if (!string.IsNullOrEmpty(name))
                    list.Add((name, item.FmtValue.DoubleValue));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return list;
    }

    public void Dispose()
    {
        if (_pdhQuery != IntPtr.Zero)
        {
            PdhCloseQuery(_pdhQuery);
            _pdhQuery = IntPtr.Zero;
        }
    }

    private static long ToTicks(FileTime time) => ((long)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public int dwHighDateTime;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct PdhFmtCounterValue
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public IntPtr SzName;
        public PdhFmtCounterValue FmtValue;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(
        IntPtr counter,
        uint format,
        ref uint bufferSize,
        ref uint itemCount,
        IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
