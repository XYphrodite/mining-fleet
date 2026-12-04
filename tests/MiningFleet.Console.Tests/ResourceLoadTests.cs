using MiningFleet.Agent;
using MiningFleet.Console;
using MiningFleet.Contracts;

namespace MiningFleet.Console.Tests;

public sealed class ResourceLoadTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);

    private static ResourceLoadSample Sample(
        bool cpuUsable = true,
        double otherCpu = 0,
        bool gpuUsable = true,
        double otherGpu = 0,
        double otherVram = 0,
        string? topGpu = null) =>
        new(
            CpuUsable: cpuUsable,
            TotalCpuPercent: otherCpu,
            MinerCpuPercent: 0,
            OtherCpuPercent: otherCpu,
            GpuUsable: gpuUsable,
            TotalGpuPercent: otherGpu,
            MinerGpuPercent: 0,
            OtherGpuPercent: otherGpu,
            UsedVramMb: otherVram,
            MinerVramMb: 0,
            OtherVramMb: otherVram,
            TopGpuProcess: topGpu);

    [Fact]
    public void Gpu_load_marks_only_gpu_busy_and_leaves_cpu_free()
    {
        var detector = new ResourceLoadDetector();
        var cfg = new LoadPauseSettingsDto { Enabled = true, ConfirmSeconds = 5, QuietSeconds = 60 };

        // Spike starts at t=0, not confirmed yet at t=4, confirmed at t=5.
        var s0 = detector.Update(Sample(otherCpu: 5, otherGpu: 35, topGpu: "blender (35% GPU, 400 MB VRAM)"), 8192, gpuMinerRunning: false, cfg, T0);
        Assert.False(s0.GpuInUse);
        Assert.False(s0.CpuInUse);

        var s4 = detector.Update(Sample(otherCpu: 5, otherGpu: 35, topGpu: "blender (35% GPU, 400 MB VRAM)"), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(4));
        Assert.False(s4.GpuInUse);
        Assert.False(s4.CpuInUse);

        var s5 = detector.Update(Sample(otherCpu: 5, otherGpu: 35, topGpu: "blender (35% GPU, 400 MB VRAM)"), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(5));
        Assert.True(s5.GpuInUse);
        Assert.False(s5.CpuInUse);
        Assert.Contains("blender", s5.GpuReason);
    }

    [Fact]
    public void Cpu_load_marks_only_cpu_busy_and_leaves_gpu_free()
    {
        var detector = new ResourceLoadDetector();
        var cfg = new LoadPauseSettingsDto { Enabled = true, ConfirmSeconds = 5, QuietSeconds = 60 };

        detector.Update(Sample(otherCpu: 40, otherGpu: 1, otherVram: 120), 8192, gpuMinerRunning: false, cfg, T0);
        var confirmed = detector.Update(Sample(otherCpu: 42, otherGpu: 1, otherVram: 120), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(5));

        Assert.True(confirmed.CpuInUse);
        Assert.False(confirmed.GpuInUse);
        Assert.False(confirmed.VramInUse);
    }

    [Fact]
    public void Brief_spike_shorter_than_confirm_seconds_does_not_pause()
    {
        var detector = new ResourceLoadDetector();
        var cfg = new LoadPauseSettingsDto { Enabled = true, ConfirmSeconds = 5, QuietSeconds = 60 };

        detector.Update(Sample(otherCpu: 60, otherGpu: 60), 8192, gpuMinerRunning: false, cfg, T0);
        detector.Update(Sample(otherCpu: 60, otherGpu: 60), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(3));
        // Drops back before 5s
        var calm = detector.Update(Sample(otherCpu: 2, otherGpu: 2), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(4));
        Assert.False(calm.CpuInUse);
        Assert.False(calm.GpuInUse);
    }

    [Fact]
    public void Busy_waits_for_full_quiet_seconds_before_clearing()
    {
        var detector = new ResourceLoadDetector();
        var cfg = new LoadPauseSettingsDto { Enabled = true, ConfirmSeconds = 5, QuietSeconds = 120 };

        detector.Update(Sample(otherGpu: 40), 8192, gpuMinerRunning: false, cfg, T0);
        Assert.True(detector.Update(Sample(otherGpu: 40), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(5)).GpuInUse);

        // Goes quiet at t=10
        Assert.True(detector.Update(Sample(otherGpu: 0), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(10)).GpuInUse);
        Assert.True(detector.Update(Sample(otherGpu: 0), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(129)).GpuInUse);
        // Full 120s quiet at t=130 -> free
        Assert.False(detector.Update(Sample(otherGpu: 0), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(130)).GpuInUse);
    }

    [Fact]
    public void Lower_gpu_threshold_applies_while_gpu_miner_is_running()
    {
        var detector = new ResourceLoadDetector();
        var cfg = new LoadPauseSettingsDto
        {
            Enabled = true,
            GpuThresholdIdlePercent = 15,
            GpuThresholdMiningPercent = 5,
            ConfirmSeconds = 5,
            QuietSeconds = 60,
        };

        // 6% GPU when miner is stopped (< 15%) -> stays idle
        detector.Update(Sample(otherGpu: 6), 8192, gpuMinerRunning: false, cfg, T0);
        Assert.False(detector.Update(Sample(otherGpu: 6), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(6)).GpuInUse);

        // 6% GPU when miner is running (>= 5%) -> enters busy
        detector.Update(Sample(otherGpu: 6), 8192, gpuMinerRunning: true, cfg, T0.AddSeconds(10));
        Assert.True(detector.Update(Sample(otherGpu: 6), 8192, gpuMinerRunning: true, cfg, T0.AddSeconds(15)).GpuInUse);
    }

    [Fact]
    public void High_external_vram_triggers_gpu_busy_even_at_zero_gpu_compute()
    {
        var detector = new ResourceLoadDetector();
        var cfg = new LoadPauseSettingsDto { Enabled = true, VramThresholdMb = 1024, ConfirmSeconds = 5, QuietSeconds = 60 };

        detector.Update(Sample(otherGpu: 0, otherVram: 2400, topGpu: "ollama (0% GPU, 2400 MB VRAM)"), 8192, gpuMinerRunning: false, cfg, T0);
        var confirmed = detector.Update(Sample(otherGpu: 0, otherVram: 2400, topGpu: "ollama (0% GPU, 2400 MB VRAM)"), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(5));

        Assert.True(confirmed.GpuInUse);
        Assert.True(confirmed.VramInUse);
        Assert.False(confirmed.CpuInUse);
        Assert.Contains("VRAM busy", confirmed.GpuReason);
    }

    [Fact]
    public void Unusable_samples_hold_current_state()
    {
        var detector = new ResourceLoadDetector();
        var cfg = new LoadPauseSettingsDto { Enabled = true, ConfirmSeconds = 5, QuietSeconds = 30 };

        detector.Update(Sample(otherCpu: 50), 8192, gpuMinerRunning: false, cfg, T0);
        Assert.True(detector.Update(Sample(otherCpu: 50), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(5)).CpuInUse);

        // Unusable CPU samples for 100s must NOT release pause.
        var held = detector.Update(Sample(cpuUsable: false, otherCpu: 0), 8192, gpuMinerRunning: false, cfg, T0.AddSeconds(105));
        Assert.True(held.CpuInUse);
    }

    [Fact]
    public void Pdh_parser_and_aggregation_subtract_miners_and_desktop_noise()
    {
        var parsed = ResourceUsageReader.ParseGpuEngineInstance("pid_4200_luid_0x00000000_0x0000F123_phys_0_eng_0_engtype_3D");
        Assert.Equal((4200, "3D"), parsed);
        Assert.Equal(4200, ResourceUsageReader.ParseGpuProcessMemoryInstance("pid_4200_luid_0x00000000_0x0000F123_phys_0"));
        Assert.True(ResourceUsageReader.IsActiveGpuEngine("3D"));
        Assert.True(ResourceUsageReader.IsActiveGpuEngine("Compute_0"));
        Assert.False(ResourceUsageReader.IsActiveGpuEngine("VideoDecode"));

        var engineSamples = new List<(string, double)>
        {
            ("pid_100_luid_0x0_phys_0_eng_0_engtype_3D", 88.0),          // lolMiner
            ("pid_200_luid_0x0_phys_0_eng_0_engtype_3D", 2.0),           // dwm (noise)
            ("pid_300_luid_0x0_phys_0_eng_0_engtype_3D", 8.0),           // game
            ("pid_400_luid_0x0_phys_0_eng_1_engtype_VideoDecode", 30.0), // browser decode (ignored)
        };
        var procMemSamples = new List<(string, double)>
        {
            ("pid_100_luid_0x0_phys_0", 6000.0 * 1024 * 1024), // lolMiner 6000 MB
            ("pid_200_luid_0x0_phys_0", 300.0 * 1024 * 1024),  // dwm 300 MB
            ("pid_300_luid_0x0_phys_0", 1200.0 * 1024 * 1024), // game 1200 MB
        };
        var adapterMem = new List<(string, double)>
        {
            ("luid_0x0_phys_0", 7500.0 * 1024 * 1024),
        };
        var names = new Dictionary<int, string>
        {
            [100] = "lolMiner",
            [200] = "dwm",
            [300] = "Cyberpunk2077",
            [400] = "chrome",
        };
        var minerPids = new HashSet<int> { 100 };

        var agg = ResourceUsageReader.AggregateGpuSamples(engineSamples, procMemSamples, adapterMem, names, minerPids, gpuMinerRunning: true);

        Assert.True(agg.Usable);
        Assert.Equal(88.0, agg.MinerGpu);
        Assert.Equal(8.0, agg.OtherGpu);
        Assert.Equal(6000.0, agg.MinerVramMb);
        Assert.Equal(1200.0, agg.OtherVramMb);
        Assert.Equal(7500.0, agg.UsedVramMb);
        Assert.Contains("Cyberpunk2077", agg.TopGpu);
    }

    [Fact]
    public void Unattributed_running_gpu_miner_marks_sample_unusable()
    {
        var engineSamples = new List<(string, double)>
        {
            ("pid_999_luid_0x0_phys_0_eng_0_engtype_3D", 96.0),
        };
        var agg = ResourceUsageReader.AggregateGpuSamples(
            engineSamples,
            processMemSamples: [],
            adapterMemSamples: [],
            processNames: new Dictionary<int, string>(),
            minerPids: new HashSet<int> { 123 },
            gpuMinerRunning: true);

        Assert.False(agg.Usable);
    }

    [Fact]
    public void Load_pause_is_disabled_by_default_and_supports_fleet_and_node_overrides()
    {
        var fleet = new FleetConfig();
        Assert.Null(fleet.LoadPauseFor(new NodeConfig { Name = "rig" }));

        fleet.LoadPause = new LoadPauseConfig
        {
            Enabled = true,
            CpuThresholdPercent = 30,
            VramThresholdMb = 1500,
        };
        var node = new NodeConfig
        {
            Name = "rig",
            LoadPause = new LoadPauseConfig { PauseCpu = false, QuietSeconds = 90 },
        };

        var resolved = fleet.LoadPauseFor(node);
        Assert.NotNull(resolved);
        Assert.True(resolved!.IsEnabled);
        Assert.False(resolved.EffectivePauseCpu);
        Assert.True(resolved.EffectivePauseGpu);
        Assert.Equal(30, resolved.CpuThresholdPercent);
        Assert.Equal(1500, resolved.VramThresholdMb);
        Assert.Equal(90, resolved.QuietSeconds);
    }

    [Fact]
    public void MinerConfigStore_merges_LoadPause_field_by_field()
    {
        using var dir = new TempDirectory();
        var store = new MinerConfigStore(dir.Path);

        store.Update(new MinerConfigDto
        {
            LoadPause = new LoadPauseSettingsDto { Enabled = true, CpuThresholdPercent = 30, VramThresholdMb = 1536 },
        });
        var updated = store.Update(new MinerConfigDto
        {
            LoadPause = new LoadPauseSettingsDto { PauseCpu = false },
        });

        Assert.NotNull(updated.LoadPause);
        Assert.True(updated.LoadPause!.IsEnabled);
        Assert.False(updated.LoadPause.EffectivePauseCpu);
        Assert.True(updated.LoadPause.EffectivePauseGpu);
        Assert.Equal(30, updated.LoadPause.CpuThresholdPercent);
        Assert.Equal(1536, updated.LoadPause.VramThresholdMb);
    }

    [Fact]
    public void WudfHost_is_ignored_and_other_vram_is_capped_by_physical_adapter_memory()
    {
        var procMemSamples = new List<(string, double)>
        {
            ("pid_100_luid_0x0_phys_0", 100.0 * 1024 * 1024),   // SRBMiner-MULTI
            ("pid_200_luid_0x0_phys_0", 2270.0 * 1024 * 1024),  // WUDFHost (ignored)
            ("pid_300_luid_0x0_phys_0", 700.0 * 1024 * 1024),   // app A
            ("pid_301_luid_0x0_phys_0", 500.0 * 1024 * 1024),   // app B (double-counted shared surfaces)
        };
        var adapterMem = new List<(string, double)>
        {
            ("luid_0x0_phys_0", 960.0 * 1024 * 1024),
        };
        var names = new Dictionary<int, string>
        {
            [100] = "SRBMiner-MULTI",
            [200] = "WUDFHost",
            [300] = "brave",
            [301] = "AyuGram",
        };

        var agg = ResourceUsageReader.AggregateGpuSamples(
            engineSamples: [("pid_100_luid_0x0_phys_0_eng_0_engtype_3D", 100.0)],
            procMemSamples,
            adapterMem,
            names,
            minerPids: new HashSet<int> { 100 },
            gpuMinerRunning: true);

        Assert.True(agg.Usable);
        Assert.Equal(100.0, agg.MinerGpu);
        Assert.Equal(0.0, agg.OtherGpu);
        // Capped at physical adapter used (960) - miner (100) = 860 MB, never inflated by WUDFHost.
        Assert.Equal(860.0, agg.OtherVramMb);
        Assert.DoesNotContain("WUDFHost", agg.TopGpu ?? "");
    }

    [Fact]
    public void Nvidia_overlay_and_impossible_vram_spikes_are_ignored()
    {
        var procMemSamples = new List<(string, double)>
        {
            ("pid_100_luid_0x0_phys_0", 103.0 * 1024 * 1024),      // SRBMiner-MULTI
            ("pid_200_luid_0x0_phys_0", 388487.0 * 1024 * 1024),   // NVIDIA Overlay (bogus 388 GB)
            ("pid_201_luid_0x0_phys_0", 99999.0 * 1024 * 1024),    // Unknown driver spike > 1.5x adapter
            ("pid_300_luid_0x0_phys_0", 6358.0 * 1024 * 1024),     // llama-server (real 6.3 GB)
        };
        var engineSamples = new List<(string, double)>
        {
            ("pid_100_luid_0x0_phys_0_eng_0_engtype_3D", 43.2),
            ("pid_300_luid_0x0_phys_0_eng_0_engtype_3D", 42.8),
        };
        var adapterMem = new List<(string, double)>
        {
            ("luid_0x0_phys_0", 7419.0 * 1024 * 1024),
        };
        var names = new Dictionary<int, string>
        {
            [100] = "SRBMiner-MULTI",
            [200] = "NVIDIA Overlay",
            [201] = "WeirdDriverHost",
            [300] = "llama-server",
        };

        var agg = ResourceUsageReader.AggregateGpuSamples(
            engineSamples,
            procMemSamples,
            adapterMem,
            names,
            minerPids: new HashSet<int> { 100 },
            gpuMinerRunning: true);

        Assert.True(agg.Usable);
        Assert.Equal(43.2, agg.MinerGpu);
        Assert.Equal(42.8, agg.OtherGpu);
        Assert.Equal(6358.0, agg.OtherVramMb);
        Assert.Contains("llama-server", agg.TopGpu);
        Assert.DoesNotContain("NVIDIA Overlay", agg.TopGpu ?? "");
        Assert.DoesNotContain("WeirdDriverHost", agg.TopGpu ?? "");
    }

    [Fact]
    public void GpuBadge_compacts_long_pause_notices_to_protect_dashboard_width()
    {
        var longNotice = "port 11434 busy, 1 model(s) loaded (inkling-2-mini:latest); GPU+VRAM busy (36.6% GPU, 7390 MB VRAM): llama-server (36.6% GPU, 7190 MB VRAM)";
        Assert.Equal("busy: llama-server", MiningFleet.Console.Ui.UiHelpers.CompactGpuNotice(longNotice));
        Assert.Equal("paused: ollama", MiningFleet.Console.Ui.UiHelpers.CompactGpuNotice("port 11434 busy, 1 model(s) loaded (inkling-2-mini:latest)"));
        Assert.Equal("paused: GTA5_Enhanc…", MiningFleet.Console.Ui.UiHelpers.CompactGpuNotice("GTA5_Enhanced is running"));
        Assert.Equal("paused (240s)", MiningFleet.Console.Ui.UiHelpers.CompactGpuNotice("paused, 240s of quiet still needed"));
        Assert.True(MiningFleet.Console.Ui.UiHelpers.CompactGpuNotice(longNotice).Length <= 20);
    }
}
