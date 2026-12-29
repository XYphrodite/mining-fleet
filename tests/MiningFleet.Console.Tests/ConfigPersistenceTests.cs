using MiningFleet.Agent;
using MiningFleet.Contracts;

namespace MiningFleet.Console.Tests;

public class ConfigPersistenceTests
{
    [Fact]
    public void Successful_update_survives_new_store()
    {
        using var dir = new TempDirectory();
        var store = new MinerConfigStore(dir.Path);
        store.UpdatePersisted(new MinerConfigDto { MinerWanted = true, ExecutablePath = "/miners/xmrig" });
        var restored = new MinerConfigStore(dir.Path).Current;
        Assert.True(restored.MinerWanted);
        Assert.Equal("/miners/xmrig", restored.ExecutablePath);
    }

    [Fact]
    public void Failed_update_is_reported_and_does_not_change_live_settings()
    {
        using var dir = new TempDirectory();
        var store = new MinerConfigStore(dir.Path);
        // A directory at the destination is a deterministic write failure even for root.
        Directory.CreateDirectory(Path.Combine(dir.Path, "miner.json"));
        var error = Record.Exception(() => store.UpdatePersisted(new MinerConfigDto { MinerWanted = true }));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Null(store.Current.MinerWanted);
        Assert.Empty(Directory.GetFiles(dir.Path, "miner.json.tmp-*"));
    }

    [Fact]
    public void Background_update_keeps_existing_best_effort_runtime_behavior()
    {
        using var dir = new TempDirectory();
        var store = new MinerConfigStore(dir.Path);
        Directory.CreateDirectory(Path.Combine(dir.Path, "miner.json"));
        var error = Record.Exception(() => store.Update(new MinerConfigDto { MinerWanted = false }));
        Assert.Null(error);
        Assert.False(store.Current.MinerWanted);
        Assert.Empty(Directory.GetFiles(dir.Path, "miner.json.tmp-*"));
    }

    [Fact]
    public void Corrupt_existing_settings_are_not_overwritten_by_api_or_background_updates()
    {
        using var dir = new TempDirectory();
        var path = Path.Combine(dir.Path, "miner.json");
        const string broken = "{invalid json";
        File.WriteAllText(path, broken);
        var store = new MinerConfigStore(dir.Path);
        store.Update(new MinerConfigDto { MinerWanted = false }); // Runtime callers remain non-throwing.
        var error = Record.Exception(() => store.UpdatePersisted(new MinerConfigDto { MinerWanted = true }));
        Assert.IsType<IOException>(error);
        Assert.Equal(broken, File.ReadAllText(path));
    }
}
