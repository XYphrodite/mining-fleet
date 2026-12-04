using MiningFleet.Contracts;

namespace MiningFleet.Agent;

/// <summary>
/// Polls CPU, GPU and VRAM load once per second in a single shared loop so
/// <see cref="MinerPauseService"/>, <see cref="GpuPauseService"/> and the HTTP status endpoints
/// never duplicate PDH queries.
/// </summary>
public sealed class ResourceMonitorService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private readonly MinerConfigStore _config;
    private readonly MinerService _miner;
    private readonly GpuMinerService _gpuMiner;
    private readonly HardwareService _hardware;
    private readonly ILogger<ResourceMonitorService> _log;
    private readonly ResourceUsageReader _reader = new();
    private readonly ResourceLoadDetector _detector = new();
    private readonly object _gate = new();

    private ResourceUsageDto _current = new() { MeasuredAt = DateTimeOffset.UtcNow };
    private double _totalVramMb;
    private bool _vramTotalProbed;

    public ResourceMonitorService(
        MinerConfigStore config,
        MinerService miner,
        GpuMinerService gpuMiner,
        HardwareService hardware,
        ILogger<ResourceMonitorService> log)
    {
        _config = config;
        _miner = miner;
        _gpuMiner = gpuMiner;
        _hardware = hardware;
        _log = log;
    }

    /// <summary>Latest CPU/GPU/VRAM usage snapshot (always collected for observability).</summary>
    public ResourceUsageDto Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>
    /// Current CPU-only load-pause observation, or null when load-based CPU pause is disabled
    /// or CPU telemetry is currently unusable.
    /// </summary>
    public (bool Busy, string Description)? ObserveCpuLoadPause()
    {
        var settings = _config.Current.LoadPause;
        if (settings?.EffectivePauseCpu != true) return null;

        lock (_gate)
        {
            if (!_current.CpuUsable) return null;
            return (_current.CpuInUse, _current.CpuReason ?? "CPU idle");
        }
    }

    /// <summary>
    /// Current GPU/VRAM-only load-pause observation, or null when load-based GPU pause is disabled
    /// or GPU telemetry is currently unusable.
    /// </summary>
    public (bool Busy, string Description)? ObserveGpuLoadPause()
    {
        var settings = _config.Current.LoadPause;
        if (settings?.EffectivePauseGpu != true) return null;

        lock (_gate)
        {
            if (!_current.GpuUsable) return null;
            return (_current.GpuInUse, _current.GpuReason ?? "GPU idle");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await TickAsync(stoppingToken); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { _log.LogDebug(ex, "Resource monitor tick failed"); }

                try { await Task.Delay(Tick, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
        finally
        {
            _reader.Dispose();
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (!_vramTotalProbed)
        {
            _vramTotalProbed = true;
            try
            {
                var hw = await _hardware.ReadAsync(ct);
                _totalVramMb = hw.Gpus.Sum(g => g.MemoryTotalMb ?? 0);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogDebug(ex, "Initial GPU VRAM total probe failed");
            }
        }

        var cpuPid = _miner.RunningPid();
        var gpuPid = _gpuMiner.RunningPid();
        var sample = _reader.Read(cpuPid, gpuPid);
        var settings = _config.Current.LoadPause;
        var snapshot = _detector.Update(sample, _totalVramMb, gpuPid is not null, settings, DateTimeOffset.UtcNow);

        lock (_gate) _current = snapshot;
    }
}
