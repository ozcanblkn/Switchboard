using System.Net.Sockets;
using Switchboard.Channels;
using Switchboard.Pipeline;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Initial state and deploy order.</summary>
public sealed class ChannelStartupTests
{
    [Fact]
    public async Task A_paused_channel_runs_its_queues_but_does_not_listen_until_started()
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        var channel = Samples.Channel("paused", new MllpSource { Port = port }, Samples.Capture("copy")) with { InitialState = ChannelInitialState.Paused };

        await t.Engine.DeployAsync(channel, CancellationToken.None);
        var runtime = t.Engine.Find("paused")!;

        Assert.Equal(ChannelState.Paused, runtime.State);
        Assert.False(await CanConnectAsync(port));
        // an operator can still send into it, as into any paused channel
        Assert.Equal(MessageStatus.Sent, (await t.SendAsync("paused", Samples.Adt())).Status);

        await t.Engine.StartAsync("paused", CancellationToken.None);
        Assert.Equal(ChannelState.Started, runtime.State);
        Assert.True(await CanConnectAsync(port));
        Assert.Contains(await t.Store.EventsAsync("paused", 10, CancellationToken.None), e => e.Text == "Started paused");
    }

    [Fact]
    public async Task A_stopped_channel_is_deployed_without_starting_and_a_redeploy_keeps_a_running_channel_running()
    {
        await using var t = await TestEngine.CreateAsync();
        var channel = Samples.Channel("stopped", null, Samples.Capture("copy")) with { InitialState = ChannelInitialState.Stopped };

        await t.Engine.DeployAsync(channel, CancellationToken.None);
        Assert.Equal(ChannelState.Stopped, t.Engine.Find("stopped")!.State);

        await t.Engine.StartAsync("stopped", CancellationToken.None);
        await t.Engine.DeployAsync(channel with { Description = "edited" }, CancellationToken.None);
        Assert.Equal(ChannelState.Started, t.Engine.Find("stopped")!.State);

        await t.Engine.PauseAsync("stopped", CancellationToken.None);
        await t.Engine.DeployAsync(channel with { Description = "edited again" }, CancellationToken.None);
        Assert.Equal(ChannelState.Paused, t.Engine.Find("stopped")!.State);
    }

    [Fact]
    public void Deploy_order_puts_dependencies_first_and_otherwise_keeps_the_given_order()
    {
        var a = Samples.Channel("a") with { DependsOn = ["c"] };
        var b = Samples.Channel("b");
        var c = Samples.Channel("c") with { DependsOn = ["d", "gone"] };
        var d = Samples.Channel("d");

        Assert.Equal(["d", "c", "a", "b"], ChannelEngine.DeployOrder([a, b, c, d]).Select(x => x.Id));
        Assert.Equal(["b", "d"], ChannelEngine.DeployOrder([b, d]).Select(x => x.Id));
    }

    [Fact]
    public void Validation_refuses_bad_ids_self_references_duplicates_and_cycles_but_allows_missing_channels()
    {
        var a = Samples.Channel("a") with { DependsOn = ["b"] };
        var b = Samples.Channel("b") with { DependsOn = ["c"] };
        var c = Samples.Channel("c") with { DependsOn = ["a"] };

        Assert.Contains(ChannelValidator.Validate(c, [a, b]), e => e == "dependsOn: a cycle c → a → b → c; channels cannot depend on each other in a circle.");
        Assert.Empty(ChannelValidator.Validate(Samples.Channel("x") with { DependsOn = ["not-deployed"] }, [a, b]));

        var errors = ChannelValidator.Validate(Samples.Channel("x") with { DependsOn = ["x", "Bad Id", "y", "y"] }, []);
        Assert.Contains("dependsOn[0]: a channel cannot depend on itself.", errors);
        Assert.Contains("dependsOn[1]: 'Bad Id' is not a channel id.", errors);
        Assert.Contains("dependsOn lists a channel more than once.", errors);

        var json = ChannelJson.Serialize(Samples.Channel("x") with { InitialState = ChannelInitialState.Paused, DependsOn = ["y"] });
        Assert.Contains("\"initialState\": \"paused\"", json, StringComparison.Ordinal);
        Assert.Equal(["y"], ChannelJson.Deserialize(json).DependsOn);
    }

    private static async Task<bool> CanConnectAsync(int port)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(2));
            return true;
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            return false;
        }
    }
}
