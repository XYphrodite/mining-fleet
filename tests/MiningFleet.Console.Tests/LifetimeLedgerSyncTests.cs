using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MiningFleet.Agent;
using MiningFleet.Console;
using MiningFleet.Contracts;

namespace MiningFleet.Console.Tests;

public sealed class LifetimeLedgerSyncTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static string SampleLedgerJson(string nodeName, double cpuXmr, double prl, double kwh) =>
        $$"""
        {
          "nodes": [
            {
              "nodeName": "{{nodeName}}",
              "trackedSince": "2026-11-02T18:01:50Z",
              "updatedAt": "2026-12-04T20:00:00Z",
              "activeMiningSeconds": 100000,
              "cpuMiningSeconds": 100000,
              "gpuMiningSeconds": 100000,
              "totalCpuHashes": 5000000000,
              "cpuXmr": {{cpuXmr.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "pendingCpuHashes": 0,
              "energyKwh": {{kwh.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "gpuCoins": { "prl": {{prl.ToString(System.Globalization.CultureInfo.InvariantCulture)}} },
              "pendingGpuHashrateDays": {},
              "lastGpuBuckets": {}
            }
          ]
        }
        """;

    [Fact]
    public void LifetimeLedgerSyncStore_applies_newer_remote_and_mirrors_to_local_console()
    {
        using var agentDir = new TempDirectory();
        using var consoleDir = new TempDirectory();
        var consolePath = Path.Combine(consoleDir.Path, FleetConfigSync.LifetimeLedgerFileName);

        var t1 = new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);
        var json1 = SampleLedgerJson("rig-a", cpuXmr: 0.01, prl: 10.0, kwh: 50.0);
        var json2 = SampleLedgerJson("rig-a", cpuXmr: 0.02, prl: 25.0, kwh: 120.0);

        FleetConfigSync.WriteFileAtomic(consolePath, json1, t1);

        var store = new LifetimeLedgerSyncStore(agentDir.Path, () => [consolePath]);
        Assert.NotNull(store.CurrentMeta);
        Assert.Equal(FleetConfigSync.ComputeSha256(json1), store.CurrentMeta!.Sha256);

        // Stale remote is rejected
        var stale = store.ApplyRemote(new FleetConfigSyncDto
        {
            UpdatedAtUtc = t1.AddMinutes(-1),
            Sha256 = FleetConfigSync.ComputeSha256(json2),
            Json = json2,
            OriginHost = "old-pc",
        });
        Assert.False(stale.Accepted);
        Assert.Equal("stale", stale.Status);

        // Newer remote is accepted and mirrored to local console file
        var applied = store.ApplyRemote(new FleetConfigSyncDto
        {
            UpdatedAtUtc = t2,
            Sha256 = FleetConfigSync.ComputeSha256(json2),
            Json = json2,
            OriginHost = "xeon",
        });
        Assert.True(applied.Accepted);
        Assert.Equal("updated", applied.Status);
        Assert.Equal(json2, File.ReadAllText(consolePath, Encoding.UTF8));

        // Invalid JSON is rejected without touching existing files
        var bad = store.ApplyRemote(new FleetConfigSyncDto
        {
            UpdatedAtUtc = t2.AddMinutes(1),
            Sha256 = "abc",
            Json = "{not-json",
            OriginHost = "bad",
        });
        Assert.False(bad.Accepted);
        Assert.Equal("invalid", bad.Status);
        Assert.Equal(json2, File.ReadAllText(consolePath, Encoding.UTF8));
    }

    [Fact]
    public void LifetimeIncomeLedger_reloads_externally_synced_file_and_supports_ApplySynced()
    {
        using var dir = new TempDirectory();
        var path = Path.Combine(dir.Path, LifetimeIncomeLedger.FileName);
        var t1 = new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(10);

        FleetConfigSync.WriteFileAtomic(path, SampleLedgerJson("mks68i7rtx", 0.005, 10.0, 50.0), t1);

        var ledger = new LifetimeIncomeLedger(path);
        var env1 = ledger.ToSyncEnvelope();
        Assert.NotNull(env1);

        // Simulate local agent writing a newer synced copy from Xeon onto disk
        var syncedJson = SampleLedgerJson("mks68i7rtx", 0.015, 22.5, 110.0);
        FleetConfigSync.WriteFileAtomic(path, syncedJson, t2);

        Assert.True(ledger.RefreshFromDiskIfChanged());
        var summary = ledger.UpdateAndCalculate([], new FleetConfig(), network: null, xmrPrice: 30000);
        var node = summary.ForNode("mks68i7rtx");
        Assert.NotNull(node);
        Assert.Equal(0.015, node!.CpuXmr, 5);
        Assert.Equal(22.5, node.GpuCoins.Single(c => c.Slug == "prl").Amount, 5);

        // ApplySynced updates both disk and in-memory state
        var t3 = t2.AddMinutes(5);
        var json3 = SampleLedgerJson("mks68i7rtx", 0.025, 30.0, 140.0);
        Assert.True(ledger.ApplySynced(json3, t3, "xeon"));
        Assert.Equal(FleetConfigSync.ComputeSha256(json3), ledger.SyncMeta!.Sha256);
        var summary3 = ledger.UpdateAndCalculate([], new FleetConfig(), network: null, xmrPrice: 30000);
        Assert.Equal(30.0, summary3.ForNode("mks68i7rtx")!.GpuCoins.Single(c => c.Slug == "prl").Amount, 5);
    }

    [Fact]
    public async Task FleetConfigSyncService_propagates_newest_lifetime_ledger_across_peers()
    {
        using var dirA = new TempDirectory();
        using var dirB = new TempDirectory();
        using var dirC = new TempDirectory();

        var fleetJson = """
        {
          "token": "secret",
          "nodes": [
            { "name": "peer-b", "host": "100.64.0.2", "port": 47800, "enabled": true },
            { "name": "peer-c", "host": "100.64.0.3", "port": 47800, "enabled": true }
          ]
        }
        """;
        var tFleet = new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);
        FleetConfigSync.WriteFileAtomic(Path.Combine(dirA.Path, FleetConfigSync.FleetConfigFileName), fleetJson, tFleet);

        var tOld = new DateTimeOffset(2026, 12, 4, 18, 10, 0, TimeSpan.Zero);
        var tNew = new DateTimeOffset(2026, 12, 4, 18, 20, 0, TimeSpan.Zero);
        var oldLedger = SampleLedgerJson("mks68i7rtx", 0.01, 10.0, 50.0);
        var newLedger = SampleLedgerJson("mks68i7rtx", 0.02, 26.0, 150.0);

        // Agent A has old ledger; Peer B has newest ledger; Peer C has none yet.
        FleetConfigSync.WriteFileAtomic(Path.Combine(dirA.Path, FleetConfigSync.LifetimeLedgerFileName), oldLedger, tOld);
        FleetConfigSync.WriteFileAtomic(Path.Combine(dirB.Path, FleetConfigSync.LifetimeLedgerFileName), newLedger, tNew);

        var fleetStoreA = new FleetConfigSyncStore(dirA.Path, () => []);
        var ltStoreA = new LifetimeLedgerSyncStore(dirA.Path, () => []);
        var ltStoreB = new LifetimeLedgerSyncStore(dirB.Path, () => []);
        var ltStoreC = new LifetimeLedgerSyncStore(dirC.Path, () => []);

        HttpClient CreatePeerClient(FleetPeerEndpoint peer)
        {
            var ltStore = peer.Host == "100.64.0.2" ? ltStoreB : ltStoreC;
            var handler = new FakeSyncHandler(fleetJson, tFleet, ltStore);
            return new HttpClient(handler) { BaseAddress = new Uri($"{peer.Endpoint}/api/v1/") };
        }

        var svc = new FleetConfigSyncService(
            fleetStoreA,
            Options.Create(new AgentOptions { Token = "secret" }),
            NullLogger<FleetConfigSyncService>.Instance,
            clientFactory: CreatePeerClient,
            isSelfHost: _ => false,
            lifetimeStore: ltStoreA);

        await svc.SyncOnceAsync(CancellationToken.None);

        var expectedSha = FleetConfigSync.ComputeSha256(newLedger);
        Assert.Equal(expectedSha, ltStoreA.CurrentMeta!.Sha256);
        Assert.Equal(expectedSha, ltStoreC.CurrentMeta!.Sha256);
    }

    [Fact]
    public void Update_protection_preserves_lifetime_ledger_and_sync_metadata()
    {
        Assert.Contains(FleetConfigSync.LifetimeLedgerFileName, AgentUpdateService.ProtectedFileNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(FleetConfigSync.LifetimeSyncMetadataFileName, AgentUpdateService.ProtectedFileNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(FleetConfigSync.LifetimeLedgerFileName, FleetConsoleUpdate.ProtectedFileNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(FleetConfigSync.LifetimeSyncMetadataFileName, FleetConsoleUpdate.ProtectedFileNames, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FakeSyncHandler(string fleetJson, DateTimeOffset fleetUpdated, LifetimeLedgerSyncStore lifetimeStore) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/fleet-config/meta"))
            {
                var meta = new FleetConfigMetaDto(fleetUpdated, FleetConfigSync.ComputeSha256(fleetJson), "peer");
                return JsonResp(HttpStatusCode.OK, meta);
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/lifetime-ledger/meta"))
            {
                return lifetimeStore.CurrentMeta is { } meta
                    ? JsonResp(HttpStatusCode.OK, meta)
                    : new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/lifetime-ledger"))
            {
                return lifetimeStore.GetCurrentSync() is { } sync
                    ? JsonResp(HttpStatusCode.OK, sync)
                    : new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Put && path.EndsWith("/lifetime-ledger"))
            {
                var incoming = await request.Content!.ReadFromJsonAsync<FleetConfigSyncDto>(WebJson, ct);
                var result = lifetimeStore.ApplyRemote(incoming!);
                return JsonResp(HttpStatusCode.OK, result);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResp<T>(HttpStatusCode code, T body) =>
            new(code) { Content = JsonContent.Create(body, options: WebJson) };
    }
}
