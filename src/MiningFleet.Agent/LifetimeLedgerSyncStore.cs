using MiningFleet.Contracts;

namespace MiningFleet.Agent;

/// <summary>
/// Persists and mirrors the newest <c>lifetime-income.json</c> across the agent directory and
/// any local console installations on this PC, reusing the exact atomic-write and last-write-wins
/// semantics of <see cref="FleetConfigSyncStore"/>.
/// </summary>
public sealed class LifetimeLedgerSyncStore
{
    private readonly FleetConfigSyncStore _inner;

    public LifetimeLedgerSyncStore(
        string basePath,
        Func<IReadOnlyList<string>>? localPathsProvider = null,
        ILogger<LifetimeLedgerSyncStore>? log = null)
    {
        _inner = new FleetConfigSyncStore(
            basePath,
            localPathsProvider,
            log,
            FleetConfigSync.LifetimeLedgerFileName,
            FleetConfigSync.LifetimeSyncMetadataFileName);
    }

    public FleetConfigMetaDto? CurrentMeta => _inner.CurrentMeta;

    public FleetConfigSyncDto? GetCurrentSync() => _inner.GetCurrentSync();

    public bool RefreshFromLocalFiles(out FleetConfigSyncDto? updated) => _inner.RefreshFromLocalFiles(out updated);

    public FleetConfigPushResultDto ApplyRemote(FleetConfigSyncDto incoming) => _inner.ApplyRemote(incoming);
}
