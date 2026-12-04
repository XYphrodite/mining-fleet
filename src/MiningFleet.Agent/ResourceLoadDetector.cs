using MiningFleet.Contracts;

namespace MiningFleet.Agent;

/// <summary>
/// Pure, clock-injected detector that turns raw CPU/GPU/VRAM samples into two completely
/// independent busy signals:
/// - CPU load pauses ONLY CPU mining.
/// - GPU or VRAM load pauses ONLY GPU mining.
///
/// Each channel uses simple symmetric debounce/hysteresis: load must stay above threshold for
/// ConfirmSeconds (default 5s) to enter Busy, and stay below threshold for QuietSeconds
/// (default 180s) to return to Free. Unusable samples hold the current state.
/// </summary>
public sealed class ResourceLoadDetector
{
    private readonly ChannelState _cpu = new();
    private readonly ChannelState _gpu = new();

    public bool CpuBusy => _cpu.Busy;
    public string CpuReason => _cpu.Reason;

    public bool GpuBusy => _gpu.Busy;
    public string GpuReason => _gpu.Reason;

    public ResourceUsageDto Update(
        ResourceLoadSample sample,
        double totalVramMb,
        bool gpuMinerRunning,
        LoadPauseSettingsDto? settings,
        DateTimeOffset now)
    {
        var cpuThreshold = settings?.CpuThresholdPercent ?? LoadPauseSettingsDto.DefaultCpuThresholdPercent;
        var gpuThreshold = gpuMinerRunning
            ? (settings?.GpuThresholdMiningPercent ?? LoadPauseSettingsDto.DefaultGpuThresholdMiningPercent)
            : (settings?.GpuThresholdIdlePercent ?? LoadPauseSettingsDto.DefaultGpuThresholdIdlePercent);
        var vramThreshold = settings?.VramThresholdMb ?? LoadPauseSettingsDto.DefaultVramThresholdMb;
        var confirmSeconds = Math.Max(0, settings?.ConfirmSeconds ?? LoadPauseSettingsDto.DefaultConfirmSeconds);
        var quietSeconds = Math.Max(0, settings?.QuietSeconds ?? LoadPauseSettingsDto.DefaultQuietSeconds);

        // 1. CPU channel (independent of GPU/VRAM).
        if (sample.CpuUsable)
        {
            var rawCpuBusy = sample.OtherCpuPercent >= cpuThreshold;
            var cpuDesc = $"CPU busy (other {sample.OtherCpuPercent:0.#}% >= {cpuThreshold:0.#}%)";
            _cpu.Update(rawCpuBusy, cpuDesc, confirmSeconds, quietSeconds, now);
        }

        // 2. GPU / VRAM channel (independent of CPU).
        var rawGpuOver = sample.GpuUsable && sample.OtherGpuPercent >= gpuThreshold;
        var rawVramOver = sample.GpuUsable && sample.OtherVramMb >= vramThreshold;
        if (sample.GpuUsable)
        {
            var rawGpuBusy = rawGpuOver || rawVramOver;
            var hasTop = !string.IsNullOrWhiteSpace(sample.TopGpuProcess);
            var gpuDesc = (rawGpuOver, rawVramOver) switch
            {
                (true, true) => hasTop
                    ? $"GPU+VRAM busy: {sample.TopGpuProcess}"
                    : $"GPU+VRAM busy ({sample.OtherGpuPercent:0.#}% GPU, {sample.OtherVramMb:0} MB VRAM)",
                (true, false) => hasTop
                    ? $"GPU busy: {sample.TopGpuProcess}"
                    : $"GPU busy ({sample.OtherGpuPercent:0.#}% >= {gpuThreshold:0.#}%)",
                (false, true) => hasTop
                    ? $"VRAM busy: {sample.TopGpuProcess}"
                    : $"VRAM busy ({sample.OtherVramMb:0} MB >= {vramThreshold:0} MB)",
                _ => "idle",
            };
            _gpu.Update(rawGpuBusy, gpuDesc, confirmSeconds, quietSeconds, now);
        }

        return new ResourceUsageDto
        {
            CpuUsable = sample.CpuUsable,
            TotalCpuPercent = sample.TotalCpuPercent,
            MinerCpuPercent = sample.MinerCpuPercent,
            OtherCpuPercent = sample.OtherCpuPercent,
            CpuInUse = _cpu.Busy,
            CpuReason = _cpu.Reason,

            GpuUsable = sample.GpuUsable,
            TotalGpuPercent = sample.TotalGpuPercent,
            MinerGpuPercent = sample.MinerGpuPercent,
            OtherGpuPercent = sample.OtherGpuPercent,
            TotalVramMb = Math.Round(totalVramMb, 0),
            UsedVramMb = sample.UsedVramMb,
            MinerVramMb = sample.MinerVramMb,
            OtherVramMb = sample.OtherVramMb,
            GpuInUse = _gpu.Busy,
            VramInUse = rawVramOver || (_gpu.Busy && sample.OtherVramMb >= vramThreshold),
            TopGpuProcess = sample.TopGpuProcess,
            GpuReason = _gpu.Reason,

            MeasuredAt = now,
        };
    }

    public void ResetCpu() => _cpu.Reset();
    public void ResetGpu() => _gpu.Reset();

    private sealed class ChannelState
    {
        private DateTimeOffset? _busySince;
        private DateTimeOffset? _quietSince;

        public bool Busy { get; private set; }
        public string Reason { get; private set; } = "idle";

        public void Update(bool rawBusy, string busyDescription, int confirmSeconds, int quietSeconds, DateTimeOffset now)
        {
            if (rawBusy)
            {
                _quietSince = null;
                if (Busy)
                {
                    Reason = busyDescription;
                    return;
                }

                _busySince ??= now;
                var held = (now - _busySince.Value).TotalSeconds;
                if (held >= confirmSeconds)
                {
                    Busy = true;
                    Reason = busyDescription;
                }
                else
                {
                    Reason = $"confirming busy ({held:0}/{confirmSeconds}s): {busyDescription}";
                }
                return;
            }

            _busySince = null;
            if (!Busy)
            {
                Reason = "idle";
                return;
            }

            _quietSince ??= now;
            var waited = (now - _quietSince.Value).TotalSeconds;
            if (waited >= quietSeconds)
            {
                Busy = false;
                _quietSince = null;
                Reason = $"idle (quiet {quietSeconds}s)";
            }
            else
            {
                Reason = $"busy cooldown ({quietSeconds - waited:0}s quiet left)";
            }
        }

        public void Reset()
        {
            _busySince = null;
            _quietSince = null;
            Busy = false;
            Reason = "idle";
        }
    }
}
