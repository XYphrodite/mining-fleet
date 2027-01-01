using System.Net;
using MiningFleet.Console;

namespace MiningFleet.Console.Tests;

public sealed class HugePagesTests
{
    [Theory]
    [InlineData("huge-pages")]
    [InlineData("huge-pages first second")]
    public async Task CliRejectsAnythingOtherThanOneExplicitNode(string command)
    {
        var config = new FleetConfig { Nodes = [new NodeConfig { Name = "rig", Host = "127.0.0.1" }] };
        var fleet = new FleetService(config, (_, _) => throw new InvalidOperationException("Must not contact agents"));
        using var market = new MarketService(config);
        Assert.Equal(1, await Cli.RunAsync(command.Split(' '), config, fleet, market, default));
    }

    [Fact]
    public async Task ClientAppliesLinuxProfileWithoutRestartingMiner()
    {
        using var handler = new ProfileHandler();
        using var client = new AgentClient(new NodeConfig { Name = "rig", Host = "127.0.0.1" }, handler);
        var result = await client.ApplyHugePagesAsync(default);
        Assert.True(result?.Ok);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class ProfileHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v1/miner/huge-pages", request.RequestUri?.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"message\":\"saved\"}")
            });
        }
    }
}
