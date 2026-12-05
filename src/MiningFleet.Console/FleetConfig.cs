using System.Text.Json;
using System.Text.Json.Serialization;
using MiningFleet.Contracts;

namespace MiningFleet.Console;

/// <summary>
/// The whole fleet definition, persisted as fleet.json next to the console binary
/// (override with MINING_FLEET_CONFIG, or the older XMRIG_FLEET_CONFIG).
/// </summary>
public sealed class FleetConfig
{
    /// <summary>Default X-Fleet-Token, used for every node that does not carry its own.</summary>
    public string Token { get; set; } = "";

    /// <summary>Port newly added nodes default to.</summary>
    public int AgentPort { get; set; } = 47800;

    public int PollIntervalSeconds { get; set; } = 5;

    public ElectricityConfig Electricity { get; set; } = new();
    public PoolConfig Pool { get; set; } = new();

    /// <summary>
    /// Where to read the XMR spot price when the pool does not publish the configured
    /// currency. Must return CoinGecko-shaped JSON. `{currency}` is replaced with the
    /// lower-cased currency code, so the feed is asked for the currency actually in use.
    /// </summary>
    public string PriceApiUrl { get; set; } = "https://api.coingecko.com/api/v3/simple/price?ids=monero&vs_currencies={currency}";

    public UpdateConfig Update { get; set; } = new();

    /// <summary>Fleet-wide throttle rules. Individual nodes override parts of this.</summary>
    public ThrottleConfig Throttle { get; set; } = new();

    /// <summary>
    /// Physical cores every node holds back for whoever is sitting at it. Usually left at 0 and
    /// answered per node instead; see <see cref="ReservedCoresFor"/>.
    /// </summary>
    public int? ReservedCores { get; set; }

    /// <summary>Fleet-wide ceiling on how much of its own full speed a miner may use, 1-100.</summary>
    public int? MaxCpuPercent { get; set; }

    /// <summary>Fleet-wide CPU temperature ceiling in Celsius. Usually a per-node answer.</summary>
    public double? MaxCpuTemperatureC { get; set; }

    /// <summary>
    /// Fleet-wide rule for stopping CPU mining while somebody is at the machine. Nodes override it.
    /// Uniform across all nodes — cs2/dota2/deadlock/r5apex/Rust (RustClient), GTA 5 (GTA5/GTA5_Enhanced) and Minecraft (javaw) pause CPU and
    /// GPU mining fleet-wide. Minecraft has no dedicated image name: TLauncher and the official
    /// launcher both run it as javaw.exe, so that is what the rule watches.
    /// </summary>
    public GpuPauseConfig? PauseWhile { get; set; } = new() { ProcessNames = ["cs2", "dota2", "deadlock", "r5apex", "RustClient", "rust", "GTA5", "GTA5_Enhanced", "javaw", "Minecraft"], QuietSeconds = 30 };

    /// <summary>
    /// Fleet-wide rule for throttling (not stopping) CPU/GPU mining for light games like DST.
    /// Held at ~45% CPU and throttled GPU while the process runs, restored after QuietSeconds.
    /// </summary>
    public GpuPauseConfig? ThrottleWhile { get; set; } = new() { ProcessNames = ["dontstarve_steam", "dontstarve"], QuietSeconds = 30 };

    /// <summary>
    /// Optional load-based auto-pause defaults (off unless Enabled is true).
    /// Individual nodes can override any field under <see cref="NodeConfig.LoadPause"/>.
    /// </summary>
    public LoadPauseConfig? LoadPause { get; set; }

    /// <summary>
    /// Fleet-wide GPU mining defaults. Mostly a place to keep the pause rule and the pool login;
    /// the algorithm usually belongs on the node, because it is a property of the card.
    /// Uniform pause rule across all nodes — any node hands its card to cs2/dota2/deadlock/r5apex/Rust, GTA 5
    /// and Minecraft (javaw).
    /// </summary>
    public GpuMinerConfig GpuMiner { get; set; } = new() { PauseWhile = new() { ProcessNames = ["cs2", "dota2", "deadlock", "r5apex", "RustClient", "rust", "GTA5", "GTA5_Enhanced", "javaw", "Minecraft"], QuietSeconds = 30 } };

    /// <summary>
    /// Remembered pool and wallet per GPU algorithm (CR29, pearlhash, NEXA) so switching a node
    /// between coins prefills the right pool and wallet without retyping them.
    /// </summary>
    public Dictionary<string, GpuCoinProfile> GpuProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<NodeConfig> Nodes { get; set; } = [];

    [JsonIgnore]
    public string Path { get; private set; } = "";

    [JsonIgnore]
    public FleetConfigMetaDto? SyncMeta { get; private set; }

    public event Action? Saved;

    private readonly object _syncGate = new();

    public static string DefaultPath =>
        FirstEnvironmentVariable("MINING_FLEET_CONFIG", "XMRIG_FLEET_CONFIG")
        ?? System.IO.Path.Combine(AppContext.BaseDirectory, "fleet.json");

    internal static string? FirstEnvironmentVariable(params string[] names)
    {
        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static FleetConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        FleetConfig config;
        FleetConfigMetaDto? meta = null;
        if (File.Exists(path))
        {
            var raw = File.ReadAllText(path);
            try
            {
                config = JsonSerializer.Deserialize<FleetConfig>(raw, JsonOptions) ?? new FleetConfig();
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"{path} is not valid JSON: {ex.Message}", ex);
            }

            var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            meta = new FleetConfigMetaDto(mtime, FleetConfigSync.ComputeSha256(raw), Environment.MachineName);
        }
        else
        {
            config = new FleetConfig();
        }

        config.Path = path;
        config.SyncMeta = meta;
        return config;
    }

    public void Save()
    {
        var path = string.IsNullOrEmpty(Path) ? DefaultPath : Path;
        var json = JsonSerializer.Serialize(this, JsonOptions);
        var sha = FleetConfigSync.ComputeSha256(json);
        DateTimeOffset updatedAt;

        lock (_syncGate)
        {
            var now = DateTimeOffset.UtcNow;
            updatedAt = SyncMeta is { } prev && now <= prev.UpdatedAtUtc
                ? prev.UpdatedAtUtc.AddMilliseconds(1)
                : now;

            FleetConfigSync.WriteFileAtomic(path, json, updatedAt);
            Path = path;
            SyncMeta = new FleetConfigMetaDto(updatedAt, sha, Environment.MachineName);
        }

        Saved?.Invoke();
    }

    /// <summary>
    /// Reloads <c>fleet.json</c> if the file on disk was edited outside this process (for example
    /// in a text editor or by the local agent sync service) after the last load/save.
    /// </summary>
    public bool RefreshFromDiskIfChanged()
    {
        var path = string.IsNullOrEmpty(Path) ? DefaultPath : Path;
        if (!File.Exists(path)) return false;

        lock (_syncGate)
        {
            string raw;
            DateTimeOffset mtime;
            try
            {
                raw = File.ReadAllText(path);
                mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            var sha = FleetConfigSync.ComputeSha256(raw);
            if (SyncMeta is { } prev && string.Equals(prev.Sha256, sha, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!FleetConfigSync.TryValidateJson(raw, out _)) return false;

            var effectiveTime = SyncMeta is { } previous && mtime <= previous.UpdatedAtUtc
                ? previous.UpdatedAtUtc.AddMilliseconds(1)
                : mtime;

            if (!TryApplyJsonLocked(raw)) return false;
            SyncMeta = new FleetConfigMetaDto(effectiveTime, sha, Environment.MachineName);
            return true;
        }
    }

    /// <summary>
    /// Applies a newer <c>fleet.json</c> received from a peer node, updating both the file on
    /// disk (preserving the peer's timestamp so it is not re-flagged as a new edit) and the
    /// live in-memory configuration.
    /// </summary>
    public bool ApplySynced(string json, DateTimeOffset updatedAtUtc, string? originHost = null)
    {
        if (!FleetConfigSync.TryValidateJson(json, out _)) return false;

        lock (_syncGate)
        {
            if (!TryApplyJsonLocked(json)) return false;

            var path = string.IsNullOrEmpty(Path) ? DefaultPath : Path;
            var sha = FleetConfigSync.ComputeSha256(json);
            if (!string.IsNullOrEmpty(path))
            {
                FleetConfigSync.WriteFileAtomic(path, json, updatedAtUtc);
                Path = path;
            }

            SyncMeta = new FleetConfigMetaDto(updatedAtUtc, sha, originHost);
            return true;
        }
    }

    /// <summary>Builds the sync envelope for the current <c>fleet.json</c>.</summary>
    public FleetConfigSyncDto ToSyncEnvelope()
    {
        lock (_syncGate)
        {
            var path = string.IsNullOrEmpty(Path) ? DefaultPath : Path;
            string json;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                json = File.ReadAllText(path);
            }
            else
            {
                json = JsonSerializer.Serialize(this, JsonOptions);
            }

            var sha = FleetConfigSync.ComputeSha256(json);
            var meta = SyncMeta;
            var updatedAt = meta is not null && string.Equals(meta.Sha256, sha, StringComparison.OrdinalIgnoreCase)
                ? meta.UpdatedAtUtc
                : (!string.IsNullOrEmpty(path) && File.Exists(path)
                    ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero)
                    : DateTimeOffset.UtcNow);

            SyncMeta = new FleetConfigMetaDto(updatedAt, sha, meta?.OriginHost ?? Environment.MachineName);
            return new FleetConfigSyncDto
            {
                UpdatedAtUtc = updatedAt,
                Sha256 = sha,
                Json = json,
                OriginHost = SyncMeta.OriginHost,
            };
        }
    }

    private bool TryApplyJsonLocked(string json)
    {
        FleetConfig? loaded;
        try
        {
            loaded = JsonSerializer.Deserialize<FleetConfig>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (loaded is null) return false;

        Token = loaded.Token;
        AgentPort = loaded.AgentPort;
        PollIntervalSeconds = loaded.PollIntervalSeconds;
        Electricity = loaded.Electricity;
        Pool = loaded.Pool;
        PriceApiUrl = loaded.PriceApiUrl;
        Update = loaded.Update;
        Throttle = loaded.Throttle;
        ReservedCores = loaded.ReservedCores;
        MaxCpuPercent = loaded.MaxCpuPercent;
        MaxCpuTemperatureC = loaded.MaxCpuTemperatureC;
        PauseWhile = loaded.PauseWhile;
        ThrottleWhile = loaded.ThrottleWhile;
        LoadPause = loaded.LoadPause;
        GpuMiner = loaded.GpuMiner;
        GpuProfiles = loaded.GpuProfiles;
        Nodes = loaded.Nodes;
        return true;
    }

    public NodeConfig? FindNode(string name) =>
        Nodes.FirstOrDefault(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public string TokenFor(NodeConfig node) =>
        Sanitize(string.IsNullOrWhiteSpace(node.Token) ? Token : node.Token);

    /// <summary>
    /// Strips whitespace and a byte-order mark from a token. A token pasted from a file or
    /// a terminal easily carries a trailing newline or a BOM, and those characters make the
    /// HTTP header itself invalid: the request then fails at the transport level and the node
    /// is reported unreachable rather than unauthorized, which sends the operator hunting the
    /// wrong problem.
    /// </summary>
    private static string Sanitize(string token) => token.Trim().Trim('﻿', '​');

    /// <summary>
    /// Node-specific tariff when one exists: the tariff stored on the agent itself wins when
    /// reported in <paramref name="snapshot"/>, falling back to any legacy/offline override in
    /// <c>fleet.json</c>, or null when the node uses the fleet default.
    /// </summary>
    public double? OwnPricePerKwhFor(NodeConfig node, NodeSnapshotDto? snapshot = null) =>
        (snapshot?.PricePerKwh is { } agentRate && double.IsFinite(agentRate) && agentRate >= 0 ? (double?)agentRate : null)
        ?? (node.PricePerKwh is { } localRate && double.IsFinite(localRate) && localRate >= 0 ? (double?)localRate : null);

    /// <summary>The tariff that actually applies to a node: agent's own, else local fallback, else fleet default.</summary>
    public double PricePerKwhFor(NodeConfig node, NodeSnapshotDto? snapshot = null) =>
        OwnPricePerKwhFor(node, snapshot) ?? Electricity.PricePerKwh;

    /// <summary>The tariff that actually applies to a polled node state.</summary>
    public double PricePerKwhFor(NodeState state) =>
        PricePerKwhFor(state.Node, state.Snapshot);

    /// <summary>
    /// The throttle rules a node should actually run: the fleet's, with that node's exceptions
    /// laid over them.
    ///
    /// Resolved here rather than on the node so the machines cannot drift apart. A rig only ever
    /// receives a finished answer, and the file on the operator's machine stays the single place
    /// the rules are read from and edited.
    /// </summary>
    public ThrottleSettingsDto ThrottleFor(NodeConfig node)
    {
        var own = node.Throttle;

        return new ThrottleSettingsDto
        {
            Enabled = own?.Enabled ?? Throttle.Enabled,
            Steps = (own?.Steps ?? Throttle.Steps) is { Count: > 0 } steps
                ? steps.Select(s => new ThrottleStepDto(s.OtherCpuPercent, s.Level)).ToList()
                : ThrottleSettingsDto.DefaultSteps,
            FloorLevel = own?.FloorLevel ?? Throttle.FloorLevel,
            RampUpSeconds = own?.RampUpSeconds ?? Throttle.RampUpSeconds,
        };
    }

    /// <summary>
    /// How many physical cores a node holds back for whoever is sitting at it.
    ///
    /// Almost always a per-node answer rather than a fleet one, and more so than the algorithm is:
    /// a rig in a cupboard reserves nothing, and the machine somebody games on reserves two. A
    /// fleet-wide default exists only so a fleet of workstations can say it once.
    /// </summary>
    public int ReservedCoresFor(NodeConfig node) => node.ReservedCores ?? ReservedCores ?? 0;

    /// <summary>
    /// The two ceilings a node runs under: how much of its own full speed the miner may use, and
    /// how hot its CPU may get. Both resolve node-first, like everything else here.
    ///
    /// Nulls are passed through rather than defaulted. A fleet that has never set either must not
    /// have a number invented for it — the agent leaves a node alone when both are absent, and
    /// picking a temperature on the operator's behalf would be picking one for hardware this
    /// console has never seen.
    /// </summary>
    public (int? MaxCpuPercent, double? MaxCpuTemperatureC) CpuBudgetFor(NodeConfig node) =>
        (node.MaxCpuPercent ?? MaxCpuPercent, node.MaxCpuTemperatureC ?? MaxCpuTemperatureC);

    /// <summary>
    /// When a node stops CPU mining for whoever is at it. Fleet-wide uniform — every node uses
    /// the fleet rule only, so all rigs pause for the same set (cs2/dota2/deadlock).
    /// Per-node pause is ignored to keep the fleet identical.
    /// </summary>
    public GpuPauseRuleDto? MinerPauseFor(NodeConfig node) => PauseRuleFor(PauseWhile);

    /// <summary>When a node throttles (not stops) CPU mining for light games like DST.</summary>
    public GpuPauseRuleDto? ThrottleWhileFor(NodeConfig node) => PauseRuleFor(ThrottleWhile);

    /// <summary>
    /// Resolves load-based auto-pause settings for a node (node fields override fleet defaults).
    /// Returns null when neither fleet nor node configures load pause.
    /// </summary>
    public LoadPauseSettingsDto? LoadPauseFor(NodeConfig node)
    {
        var own = node.LoadPause;
        var fleet = LoadPause;
        if (own is null && fleet is null) return null;

        return new LoadPauseSettingsDto
        {
            Enabled = own?.Enabled ?? fleet?.Enabled,
            PauseCpu = own?.PauseCpu ?? fleet?.PauseCpu,
            PauseGpu = own?.PauseGpu ?? fleet?.PauseGpu,
            CpuThresholdPercent = own?.CpuThresholdPercent ?? fleet?.CpuThresholdPercent,
            GpuThresholdIdlePercent = own?.GpuThresholdIdlePercent ?? fleet?.GpuThresholdIdlePercent,
            GpuThresholdMiningPercent = own?.GpuThresholdMiningPercent ?? fleet?.GpuThresholdMiningPercent,
            VramThresholdMb = own?.VramThresholdMb ?? fleet?.VramThresholdMb,
            ConfirmSeconds = own?.ConfirmSeconds ?? fleet?.ConfirmSeconds,
            QuietSeconds = own?.QuietSeconds ?? fleet?.QuietSeconds,
        };
    }

    /// <summary>
    /// What a node's graphics card should mine: the fleet's answer with that node's exceptions
    /// laid over it, resolved here for the same reason <see cref="ThrottleFor"/> is.
    ///
    /// The per-node half carries more weight here than it does for the throttle, because the
    /// algorithm belongs to the card rather than to the fleet. A fleet-wide "mine Tari" is
    /// meaningless on a 4 GB card that cannot run Cuckaroo29 at all.
    /// </summary>
    public GpuMinerSettingsDto GpuMinerFor(NodeConfig node)
    {
        var own = node.GpuMiner;

        return new GpuMinerSettingsDto
        {
            Enabled = own?.Enabled ?? GpuMiner.Enabled,
            Miner = own?.Miner ?? GpuMiner.Miner,
            Algorithm = own?.Algorithm ?? GpuMiner.Algorithm,
            PoolUrl = own?.PoolUrl ?? GpuMiner.PoolUrl,
            User = own?.User ?? GpuMiner.User,
            Password = own?.Password ?? GpuMiner.Password ?? "x",
            ApiPort = own?.ApiPort ?? GpuMiner.ApiPort ?? DefaultGpuApiPort,
            RunInInteractiveSession = own?.RunInInteractiveSession ?? GpuMiner.RunInInteractiveSession,
            ExtraArgs = own?.ExtraArgs ?? GpuMiner.ExtraArgs,
            PauseWhile = PauseRuleFor(GpuMiner.PauseWhile),
        };
    }

    /// <summary>
    /// lolMiner's loopback API port when nobody has chosen one. One above the xmrig API's 47801,
    /// so the two miners cannot collide on a node running both.
    /// </summary>
    public const int DefaultGpuApiPort = 47802;

    private static GpuPauseConfig? MergePauseConfigs(GpuPauseConfig? fleet, GpuPauseConfig? node)
    {
        if (fleet is null) return node;
        if (node is null) return fleet;
        // Union: fleet provides uniform base, node adds any extra without dropping fleet entries.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in fleet.ProcessNames ?? []) if (!string.IsNullOrWhiteSpace(n)) names.Add(n.Trim());
        if (!string.IsNullOrWhiteSpace(fleet.ProcessName)) names.Add(fleet.ProcessName.Trim());
        foreach (var n in node.ProcessNames ?? []) if (!string.IsNullOrWhiteSpace(n)) names.Add(n.Trim());
        if (!string.IsNullOrWhiteSpace(node.ProcessName)) names.Add(node.ProcessName.Trim());
        return new GpuPauseConfig
        {
            TcpPort = node.TcpPort ?? fleet.TcpPort,
            ProcessNames = names.Count > 0 ? names.ToList() : null,
            QuietSeconds = node.QuietSeconds ?? fleet.QuietSeconds,
        };
    }

    /// <summary>
    /// Converts a pause rule, or returns null when the rule names no condition — a block with only
    /// a quiet time in it would stand a node down forever with nothing to wake it.
    /// </summary>
    private static GpuPauseRuleDto? PauseRuleFor(GpuPauseConfig? rule)
    {
        if (rule is null) return null;

        var resolved = new GpuPauseRuleDto
        {
            TcpPort = rule.TcpPort,
            ProcessName = string.IsNullOrWhiteSpace(rule.ProcessName) ? null : rule.ProcessName.Trim(),
            ProcessNames = rule.ProcessNames is { Count: > 0 } ? rule.ProcessNames : null,
            QuietSeconds = rule.QuietSeconds,
        };

        return resolved.NamesACondition ? resolved : null;
    }

    public static bool IsSrMinerAlgorithm(string? algorithm) =>
        algorithm?.Trim().ToLowerInvariant() is "pearlhash" or "quantus";

    public GpuCoinProfile ResolveGpuProfile(string algorithm, IEnumerable<GpuMinerSettingsDto?>? liveNodeConfigs = null)
    {
        var key = algorithm.Trim();
        var software = IsSrMinerAlgorithm(key)
            ? GpuMinerSoftware.SrMiner
            : GpuMinerSoftware.LolMiner;

        string? pool = null;
        string? wallet = null;

        if (GpuProfiles.TryGetValue(key, out var saved))
        {
            if (!string.IsNullOrWhiteSpace(saved.PoolUrl)) pool = saved.PoolUrl;
            if (!string.IsNullOrWhiteSpace(saved.Wallet)) wallet = saved.Wallet;
        }

        var localCandidates = Nodes.Select(n => n.GpuMiner).Prepend(GpuMiner)
            .Where(g => g is not null && string.Equals(g.Algorithm, key, StringComparison.OrdinalIgnoreCase));
        foreach (var g in localCandidates)
        {
            pool ??= string.IsNullOrWhiteSpace(g!.PoolUrl) ? null : g.PoolUrl;
            wallet ??= WalletBase(g!.User);
        }

        if (liveNodeConfigs is not null)
        {
            foreach (var g in liveNodeConfigs.Where(g => g is not null && string.Equals(g.Algorithm, key, StringComparison.OrdinalIgnoreCase)))
            {
                pool ??= string.IsNullOrWhiteSpace(g!.PoolUrl) ? null : g.PoolUrl;
                wallet ??= WalletBase(g!.User);
            }
        }

        pool ??= key.ToLowerInvariant() switch
        {
            "pearlhash" => "prl.kryptex.network:7048",
            "quantus" => "qtc.kryptex.network:7049",
            "cr29" or "c29" => "taric29.luckypool.io:3111",
            "nexa" => "nexa.kryptex.network:7777",
            _ => "",
        };

        return new GpuCoinProfile
        {
            Miner = software,
            Algorithm = key,
            PoolUrl = pool,
            Wallet = wallet ?? "",
        };
    }

    public void RememberGpuProfile(string? algorithm, string? poolUrl, string? userOrWallet)
    {
        if (string.IsNullOrWhiteSpace(algorithm)) return;
        var key = algorithm.Trim();
        var wallet = WalletBase(userOrWallet);
        if (string.IsNullOrWhiteSpace(poolUrl) && string.IsNullOrWhiteSpace(wallet)) return;

        var existing = GpuProfiles.TryGetValue(key, out var prev) ? prev : new GpuCoinProfile { Algorithm = key };
        existing.Algorithm = key;
        existing.Miner = IsSrMinerAlgorithm(key)
            ? GpuMinerSoftware.SrMiner
            : GpuMinerSoftware.LolMiner;
        if (!string.IsNullOrWhiteSpace(poolUrl)) existing.PoolUrl = poolUrl.Trim();
        if (!string.IsNullOrWhiteSpace(wallet)) existing.Wallet = wallet;
        GpuProfiles[key] = existing;
    }

    public static string? WalletBase(string? user)
    {
        if (string.IsNullOrWhiteSpace(user)) return null;
        var beforeSlash = user.Split('/')[0].Trim();
        // Kryptex email logins (user@domain.com/worker) contain dots in the domain; only strip .worker on non-emails.
        var basePart = beforeSlash.Contains('@') ? beforeSlash : beforeSlash.Split('.')[0].Trim();
        return basePart.Length == 0 ? null : basePart;
    }

    public static string FormatPoolUser(string walletOrUser, string nodeName)
    {
        var wallet = WalletBase(walletOrUser) ?? walletOrUser.Trim();
        return string.IsNullOrWhiteSpace(nodeName) ? wallet : $"{wallet}/{nodeName}";
    }
}

public sealed class GpuCoinProfile
{
    public GpuMinerSoftware? Miner { get; set; }
    public string Algorithm { get; set; } = "";
    public string PoolUrl { get; set; } = "";
    public string Wallet { get; set; } = "";
}

/// <summary>
/// What a graphics card mines. Every field is nullable at node level so one rig can name a
/// different algorithm without restating the pool, the login or the pause rule.
/// </summary>
public sealed class GpuMinerConfig
{
    /// <summary>Off unless asked for, like the throttle and for the same reason.</summary>
    public bool? Enabled { get; set; }

    /// <summary>
    /// Which GPU miner to run. Null means lolMiner, so an old fleet.json keeps mining CR29.
    /// SRBMiner is the Pearl (pearlhash) path.
    /// </summary>
    public GpuMinerSoftware? Miner { get; set; }

    /// <summary>Algorithm name as the selected miner spells it, e.g. <c>CR29</c> or <c>pearlhash</c>.</summary>
    public string? Algorithm { get; set; }

    /// <summary>host:port of the pool.</summary>
    public string? PoolUrl { get; set; }

    /// <summary>
    /// The pool login exactly as that pool wants it — <c>XMR:address.worker</c> for unMineable,
    /// <c>address/worker</c> for Kryptex. Written whole because no two pools agree on the shape.
    /// </summary>
    public string? User { get; set; }

    public string? Password { get; set; }

    /// <summary>Loopback port for lolMiner's API. Null uses <see cref="FleetConfig.DefaultGpuApiPort"/>.</summary>
    public int? ApiPort { get; set; }

    /// <summary>
    /// Start the miner in the node's logged-on session rather than the agent's session 0. Needed
    /// on some machines and not others; see <see cref="GpuMinerSettingsDto.RunInInteractiveSession"/>.
    /// </summary>
    public bool? RunInInteractiveSession { get; set; }

    /// <summary>Extra CLI arguments passed to the GPU miner (e.g. SRBMiner <c>--gpu-cclock0</c>, <c>--gpu-coffset0</c>, <c>--gpu-plimit0</c>).</summary>
    public string[]? ExtraArgs { get; set; }

    /// <summary>When the card should be handed back to whoever is using the machine.</summary>
    public GpuPauseConfig? PauseWhile { get; set; }
}

/// <summary>
/// When GPU mining stands down. Names ports and processes, not applications, because a local
/// model, a game and a render all want the card for the same reason.
///
/// Every condition named is watched and any one of them is enough, so a node can hand its card
/// both to a model and to a game without the operator having to choose which matters more.
/// </summary>
public sealed class GpuPauseConfig
{
    /// <summary>Stand down while anything holds a connection to this local port, e.g. 11434 for Ollama.</summary>
    public int? TcpPort { get; set; }

    /// <summary>Stand down while a process of this name runs. No extension.</summary>
    public string? ProcessName { get; set; }

    /// <summary>
    /// Stand down while any of these processes run. No extensions. Kept alongside the singular
    /// field above, which older configs use and which is folded in rather than ignored.
    /// </summary>
    public List<string>? ProcessNames { get; set; }

    /// <summary>Seconds of quiet before mining resumes. Standing down is immediate.</summary>
    public int? QuietSeconds { get; set; }
}

/// <summary>
/// How hard a miner may run while somebody is using its machine. Every field is nullable at node
/// level so an exception can name one setting without restating the rest.
/// </summary>
public sealed class ThrottleConfig
{
    /// <summary>Off unless asked for: throttling a rig nobody sits at only loses money.</summary>
    public bool? Enabled { get; set; }

    /// <summary>The ladder, read against CPU used by everything except the miner.</summary>
    public List<ThrottleStepConfig>? Steps { get; set; }

    /// <summary>Never go below this level. 0 lets the miner stop and hand its memory back.</summary>
    public int? FloorLevel { get; set; }

    /// <summary>Seconds of quiet before climbing a rung. Coming down is always immediate.</summary>
    public int? RampUpSeconds { get; set; }
}

public sealed class ThrottleStepConfig
{
    public double OtherCpuPercent { get; set; }
    public int Level { get; set; }
}

public sealed class NodeConfig
{
    public string Name { get; set; } = "";

    /// <summary>Tailscale IP or MagicDNS name.</summary>
    public string Host { get; set; } = "";

    public int Port { get; set; } = 47800;

    /// <summary>Per-node override of the fleet token. Null falls back to <see cref="FleetConfig.Token"/>.</summary>
    public string? Token { get; set; }

    /// <summary>Excluded nodes are kept in the file but never polled or controlled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Directory xmrig lives in on that node, used to prefill the install prompt.</summary>
    public string? MinerPath { get; set; }

    /// <summary>Watts assumed when the node reports no power sensor.</summary>
    public double? PowerFallbackWatts { get; set; }

    /// <summary>
    /// Electricity tariff at this machine, when it differs from the fleet default — rigs
    /// often sit in different flats, regions or tariff bands. Null uses
    /// <see cref="ElectricityConfig.PricePerKwh"/>. The currency stays fleet-wide, because
    /// totals across nodes are only meaningful in one currency.
    /// </summary>
    public double? PricePerKwh { get; set; }

    /// <summary>
    /// This machine's exceptions to the fleet throttle rules. Only the fields that differ need
    /// setting; the rest come from <see cref="FleetConfig.Throttle"/>. A gaming rig and a
    /// headless one want different answers, and the Xeon's 16 GB wants a different one again.
    /// </summary>
    public ThrottleConfig? Throttle { get; set; }

    /// <summary>Per-node overrides for load-based auto-pause (CPU/GPU/VRAM).</summary>
    public LoadPauseConfig? LoadPause { get; set; }

    /// <summary>
    /// Physical cores this machine holds back from the miner for the person using it.
    ///
    /// Set on the node rather than the fleet because it answers a question about the room the
    /// machine is in. Two cores cost 7% of `mks68i7rtx`'s hashrate and made a game playable; the
    /// same two on a rig nobody touches would be 7% given away for nothing.
    /// </summary>
    public int? ReservedCores { get; set; }

    /// <summary>
    /// The most of its own full speed this miner may use, 1-100. Full speed is the thread count
    /// xmrig would pick unaided: one RandomX thread per physical core, capped by 2 MB of L3 each.
    /// </summary>
    public int? MaxCpuPercent { get; set; }

    /// <summary>
    /// The temperature this machine's CPU package must stay under, in Celsius.
    ///
    /// Belongs on the node because it is a fact about a cooler and a room, not about a fleet. The
    /// i7-12700KF here reaches 99.7 C at twelve threads and 89.3 C at eight, and the machine
    /// beside it never gets near either number.
    /// </summary>
    public double? MaxCpuTemperatureC { get; set; }

    /// <summary>
    /// This machine's graphics card settings. Usually where the algorithm actually lives: an
    /// RTX 4060 mines Cuckaroo29 and a 4 GB RX 6500 XT cannot, so the fleet default rarely fits
    /// every card at once.
    /// </summary>
    public GpuMinerConfig? GpuMiner { get; set; }

    /// <summary>
    /// When this node stops CPU mining entirely for whoever is at the machine.
    ///
    /// Same conditions as the card's rule and, on a node that has both, usually the same list:
    /// a game wants the processor and the graphics card at once.
    /// </summary>
    public GpuPauseConfig? PauseWhile { get; set; }

    /// <summary>Directory lolMiner lives in on that node, used to prefill the install prompt.</summary>
    public string? GpuMinerPath { get; set; }

    public string Endpoint => $"http://{Host}:{Port}";

    public override string ToString() => $"{Name} ({Host}:{Port})";
}

public sealed class UpdateConfig
{
    /// <summary>GitHub repository holding the releases, as `owner/name`.</summary>
    public string Repository { get; set; } = ReleaseAssets.GitHubRepositories[0];

    /// <summary>Personal access token, needed only when the repository is private.</summary>
    public string? Token { get; set; }

    /// <summary>Check for a newer release when the interactive console starts.</summary>
    public bool CheckOnStart { get; set; } = true;
}

public sealed class ElectricityConfig
{
    public double PricePerKwh { get; set; } = 5.0;

    /// <summary>The currency every amount is counted in: the tariff, costs and income.</summary>
    public string Currency { get; set; } = "RUB";

    /// <summary>
    /// Optional second currency each amount is echoed in. Blank shows amounts once.
    /// The rate comes from the pool quoting XMR in both currencies, so both columns move
    /// together instead of drifting apart on two different feeds.
    /// </summary>
    public string? SecondaryCurrency { get; set; } = "USD";
}

public sealed class PoolConfig
{
    /// <summary>Hashvault REST base for the coin you mine.</summary>
    public string ApiBase { get; set; } = "https://api.hashvault.pro/v3/monero";

    /// <summary>Stratum URL the agents are pointed at.</summary>
    public string Url { get; set; } = "pool.hashvault.pro:443";

    /// <summary>Wallet address, used both for the miner user and for the pool/balance lookups.</summary>
    public string Wallet { get; set; } = "";

    public string? Password { get; set; }
}

/// <summary>
/// Config section for load-based auto-pause (fleet-wide or per-node).
/// Off unless <see cref="Enabled"/> is true.
/// </summary>
public sealed class LoadPauseConfig
{
    public bool? Enabled { get; set; }
    public bool? PauseCpu { get; set; }
    public bool? PauseGpu { get; set; }
    public double? CpuThresholdPercent { get; set; }
    public double? GpuThresholdIdlePercent { get; set; }
    public double? GpuThresholdMiningPercent { get; set; }
    public double? VramThresholdMb { get; set; }
    public int? ConfirmSeconds { get; set; }
    public int? QuietSeconds { get; set; }
}
