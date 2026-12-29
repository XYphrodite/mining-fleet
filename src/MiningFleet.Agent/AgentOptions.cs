using System.Text.Json;
using MiningFleet.Contracts;

namespace MiningFleet.Agent;

public sealed class AgentOptions
{
    /// <summary>Shared secret the console must send in the X-Fleet-Token header. Empty disables auth (not recommended).</summary>
    public string Token { get; set; } = "";

    /// <summary>Where Kestrel listens. Tailscale traffic arrives on the 100.x address, so bind all interfaces and rely on tailnet ACLs + the token.</summary>
    public string ListenUrl { get; set; } = "http://0.0.0.0:47800";

    /// <summary>Loopback port xmrig's own HTTP API is started on.</summary>
    public int XmrigApiPort { get; set; } = 47801;

    /// <summary>
    /// Start the miner as soon as the agent starts.
    ///
    /// This is only the installed default now. Once an operator has set autostart from the
    /// console the node's own miner.json holds the answer and this is not consulted - see
    /// <see cref="MinerConfigStore.ShouldAutoStart"/>.
    /// </summary>
    public bool AutoStartMiner { get; set; }

    /// <summary>
    /// Keep Windows' performance-counter subsystem polled.
    ///
    /// This buys nothing. It was tried as a way to reproduce the hashrate an open Task Manager
    /// gives - see <see cref="PerformanceCounterPump"/> - and measured no effect at all. The +62%
    /// belongs to the window, not to the polling, and the workaround that actually works is
    /// <see cref="SessionMonitorService"/>. Kept on so the negative result stays reproducible;
    /// turning it off is safe.
    /// </summary>
    public bool PollPerformanceCounters { get; set; } = true;

    /// <summary>How often the counter query is collected. One second matches what Task Manager does.</summary>
    public int PerformanceCounterIntervalMs { get; set; } = 1000;

    /// <summary>
    /// Optional installed default electricity tariff (price per kWh). Overridden by
    /// <see cref="MinerConfigDto.PricePerKwh"/> in <c>miner.json</c> once set via the API.
    /// </summary>
    public double? PricePerKwh { get; set; }
}

/// <summary>
/// Persists the per-node miner settings the console pushes, so they survive an agent restart.
/// Stored next to the agent binary as miner.json.
/// </summary>
public sealed class MinerConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly string _apiTokenPath;
    private readonly object _gate = new();
    private MinerConfigDto _current;
    private bool _loadFailed;

    public MinerConfigStore(string basePath)
    {
        _path = Path.Combine(basePath, "miner.json");
        _apiTokenPath = Path.Combine(basePath, "xmrig-api.token");
        _current = Load();
    }

    public MinerConfigDto Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>
    /// The bearer token the agent starts XMRig with, kept across agent restarts.
    ///
    /// It used to be generated per process, so restarting the agent — a service restart, an
    /// update, a crash — left it unable to read the miner it had started itself, and the node
    /// reported "mining (no api)" with no hashrate until someone restarted the miner. The
    /// token lives beside the binary, which only administrators can read, and grants nothing
    /// beyond the local miner API.
    /// </summary>
    public string GetOrCreateApiToken()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(_apiTokenPath))
                {
                    var existing = File.ReadAllText(_apiTokenPath).Trim();
                    if (existing.Length >= 16) return existing;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An unreadable token file is not fatal: fall through and mint a new one.
            }

            var token = Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(_apiTokenPath, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Without persistence the agent still works, it just goes blind after a restart.
            }
            return token;
        }
    }

    public MinerConfigDto Update(MinerConfigDto patch) => UpdateCore(patch, requirePersistence: false);

    /// <summary>For explicit API changes: fail without changing live state if saving fails.</summary>
    public MinerConfigDto UpdatePersisted(MinerConfigDto patch) => UpdateCore(patch, requirePersistence: true);

    private MinerConfigDto UpdateCore(MinerConfigDto patch, bool requirePersistence)
    {
        lock (_gate)
        {
            var next = new MinerConfigDto
            {
                ExecutablePath = patch.ExecutablePath ?? _current.ExecutablePath,
                ConfigPath = patch.ConfigPath ?? _current.ConfigPath,
                PoolUrl = patch.PoolUrl ?? _current.PoolUrl,
                Wallet = patch.Wallet ?? _current.Wallet,
                WorkerName = patch.WorkerName ?? _current.WorkerName,
                Password = patch.Password ?? _current.Password,
                ExtraArgs = patch.ExtraArgs ?? _current.ExtraArgs,
                PowerFallbackWatts = patch.PowerFallbackWatts ?? _current.PowerFallbackWatts,
                PricePerKwh = patch.ClearPricePerKwh == true
                    ? null
                    : SanitizeTariff(patch.PricePerKwh) ?? _current.PricePerKwh,
                KeepMonitorOpen = patch.KeepMonitorOpen ?? _current.KeepMonitorOpen,
                AutoStartMiner = patch.AutoStartMiner ?? _current.AutoStartMiner,
                Throttle = MergeThrottle(_current.Throttle, patch.Throttle),
                ReservedCores = patch.ReservedCores ?? _current.ReservedCores,
                MaxCpuPercent = patch.MaxCpuPercent ?? _current.MaxCpuPercent,
                MaxCpuTemperatureC = patch.MaxCpuTemperatureC ?? _current.MaxCpuTemperatureC,
                MinerStoppedByThrottle = patch.MinerStoppedByThrottle ?? _current.MinerStoppedByThrottle,
                PauseWhile = MergePauseRule(_current.PauseWhile, patch.PauseWhile),
                ThrottleWhile = MergePauseRule(_current.ThrottleWhile, patch.ThrottleWhile),
                LoadPause = MergeLoadPause(_current.LoadPause, patch.LoadPause),
                MinerStoppedByPause = patch.MinerStoppedByPause ?? _current.MinerStoppedByPause,
                GpuMiner = MergeGpuMiner(_current.GpuMiner, patch.GpuMiner),
                GpuStoppedByPause = patch.GpuStoppedByPause ?? _current.GpuStoppedByPause,
                MinerWanted = patch.MinerWanted ?? _current.MinerWanted,
                GpuWanted = patch.GpuWanted ?? _current.GpuWanted,
            };
            try { Save(next); }
            catch (Exception ex) when (!requirePersistence && (ex is IOException or UnauthorizedAccessException))
            {
                // Preserve the existing runtime behavior for watchdog, stop and pause paths.
                // The explicit config API uses UpdatePersisted and reports these failures.
            }
            _current = next;
            return _current;
        }
    }

    public MinerConfigDto ClearXmrigPath()
    {
        lock (_gate)
        {
            var next = _current with { ExecutablePath = null };
            try { Save(next); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _current = next;
            return _current;
        }
    }

    public MinerConfigDto ClearGpuMinerPath()
    {
        lock (_gate)
        {
            var next = _current.GpuMiner is null ? _current
                : _current with { GpuMiner = _current.GpuMiner with { ExecutablePath = null } };
            try { Save(next); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _current = next;
            return _current;
        }
    }

    /// <summary>
    /// Whether the agent should put the miner to work the moment it starts.
    ///
    /// The node's own answer wins, and <paramref name="installedDefault"/> - the flag
    /// <c>install-agent.ps1</c> wrote into appsettings.json - only applies until an operator
    /// has said otherwise from the console. A node the throttle stopped is left alone either
    /// way: autostart exists so a rig that rebooted returns to work, not so a machine somebody
    /// is using starts mining under them again.
    /// </summary>
    public bool ShouldAutoStart(bool installedDefault) => ShouldAutoStart(Current, installedDefault);

    /// <inheritdoc cref="ShouldAutoStart(bool)"/>
    public static bool ShouldAutoStart(MinerConfigDto config, bool installedDefault) =>
        (config.AutoStartMiner ?? installedDefault)
        && config.MinerStoppedByThrottle != true
        && config.MinerStoppedByPause != true;

    /// <summary>
    /// Electricity tariff stored on this node, preferring <c>miner.json</c> over any installed
    /// <c>appsettings.json</c> default, or null when neither is set.
    /// </summary>
    public double? EffectivePricePerKwh(double? installedDefault) =>
        EffectivePricePerKwh(Current, installedDefault);

    /// <inheritdoc cref="EffectivePricePerKwh(double?)"/>
    public static double? EffectivePricePerKwh(MinerConfigDto config, double? installedDefault) =>
        SanitizeTariff(config.PricePerKwh) ?? SanitizeTariff(installedDefault);

    private static double? SanitizeTariff(double? value) =>
        value is { } v && double.IsFinite(v) && v >= 0 ? v : null;

    /// <summary>
    /// Folds a throttle patch into what the node already has, field by field.
    ///
    /// Whole-object replacement would be wrong here: the console pushes <c>{ enabled: true }</c>
    /// when an operator flips the switch and would silently take the tuned ladder with it. The one
    /// field that clears rather than merges is the pinned level, and it needs its own flag to say
    /// so - null already means "leave alone" everywhere else in this contract.
    /// </summary>
    private static ThrottleSettingsDto? MergeThrottle(ThrottleSettingsDto? current, ThrottleSettingsDto? patch)
    {
        if (patch is null) return current;
        if (current is null) return patch with { ClearManualLevel = null };

        return new ThrottleSettingsDto
        {
            Enabled = patch.Enabled ?? current.Enabled,
            Steps = patch.Steps is { Count: > 0 } ? patch.Steps : current.Steps,
            FloorLevel = patch.FloorLevel ?? current.FloorLevel,
            RampUpSeconds = patch.RampUpSeconds ?? current.RampUpSeconds,
            ManualLevel = patch.ClearManualLevel == true ? null : patch.ManualLevel ?? current.ManualLevel,
        };
    }

    /// <summary>
    /// Folds a GPU-miner patch into what the node already has, field by field, for the same reason
    /// <see cref="MergeThrottle"/> does.
    ///
    /// Two fields here are the node's own knowledge rather than the operator's instruction, and
    /// whole-object replacement would throw them away: <see cref="GpuMinerSettingsDto.ExecutablePath"/>
    /// is written by the installer and nothing else knows where lolMiner landed, and
    /// <see cref="GpuMinerSettingsDto.RunInInteractiveSession"/> records which launch path actually
    /// works on this machine - a difference between two nodes that nobody has explained yet.
    /// </summary>
    private static GpuMinerSettingsDto? MergeGpuMiner(GpuMinerSettingsDto? current, GpuMinerSettingsDto? patch)
    {
        if (patch is null) return current;
        if (current is null) return patch;

        return new GpuMinerSettingsDto
        {
            Enabled = patch.Enabled ?? current.Enabled,
            Miner = patch.Miner ?? current.Miner,
            Algorithm = patch.Algorithm ?? current.Algorithm,
            PoolUrl = patch.PoolUrl ?? current.PoolUrl,
            User = patch.User ?? current.User,
            Password = patch.Password ?? current.Password,
            ExecutablePath = patch.ExecutablePath ?? current.ExecutablePath,
            ApiPort = patch.ApiPort ?? current.ApiPort,
            RunInInteractiveSession = patch.RunInInteractiveSession ?? current.RunInInteractiveSession,
            ExtraArgs = patch.ExtraArgs ?? current.ExtraArgs,
            PauseWhile = MergePauseRule(current.PauseWhile, patch.PauseWhile),
        };
    }

    /// <summary>
    /// Folds the pause rule. A patch that names any condition replaces the whole set of them,
    /// rather than adding to what was there before.
    ///
    /// This is the one place "null means leave alone" is wrong. The console always resolves and
    /// sends a node's complete rule, so a condition missing from a push is one the operator has
    /// removed - and inheriting it would leave a node standing down for a reason nobody could
    /// find in any config. A patch naming no condition at all still leaves the rule alone, which
    /// is what a pool-settings push sends.
    /// </summary>
    private static LoadPauseSettingsDto? MergeLoadPause(LoadPauseSettingsDto? current, LoadPauseSettingsDto? patch)
    {
        if (patch is null) return current;
        if (current is null) return patch;

        return new LoadPauseSettingsDto
        {
            Enabled = patch.Enabled ?? current.Enabled,
            PauseCpu = patch.PauseCpu ?? current.PauseCpu,
            PauseGpu = patch.PauseGpu ?? current.PauseGpu,
            CpuThresholdPercent = patch.CpuThresholdPercent ?? current.CpuThresholdPercent,
            GpuThresholdIdlePercent = patch.GpuThresholdIdlePercent ?? current.GpuThresholdIdlePercent,
            GpuThresholdMiningPercent = patch.GpuThresholdMiningPercent ?? current.GpuThresholdMiningPercent,
            VramThresholdMb = patch.VramThresholdMb ?? current.VramThresholdMb,
            ConfirmSeconds = patch.ConfirmSeconds ?? current.ConfirmSeconds,
            QuietSeconds = patch.QuietSeconds ?? current.QuietSeconds,
        };
    }

    private static GpuPauseRuleDto? MergePauseRule(GpuPauseRuleDto? current, GpuPauseRuleDto? patch)
    {
        if (patch is null) return current;
        if (current is null) return patch;

        return new GpuPauseRuleDto
        {
            TcpPort = patch.NamesACondition ? patch.TcpPort : current.TcpPort,
            ProcessName = patch.NamesACondition ? patch.ProcessName : current.ProcessName,
            ProcessNames = patch.NamesACondition ? patch.ProcessNames : current.ProcessNames,
            QuietSeconds = patch.QuietSeconds ?? current.QuietSeconds,
        };
    }

    private MinerConfigDto Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<MinerConfigDto>(File.ReadAllText(_path))
                    ?? throw new JsonException("Miner configuration must be a JSON object.");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Start the agent, but never overwrite data we could not read. Repair the file
            // and restart to clear this guard; runtime updates retain their old best-effort behavior.
            _loadFailed = true;
        }
        return new MinerConfigDto();
    }

    private void Save(MinerConfigDto value)
    {
        if (_loadFailed)
            throw new IOException("Existing miner configuration could not be loaded; repair it and restart the agent.");
        // Stage beside the target so a failed write cannot truncate the last good settings.
        // Strict API updates publish the in-memory value only after this succeeds.
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                JsonSerializer.Serialize(stream, value, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
