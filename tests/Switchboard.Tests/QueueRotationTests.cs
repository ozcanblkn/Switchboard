using Switchboard.Channels;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>queue.rotate: a failing message waits for its retry without holding the queue.</summary>
public sealed class QueueRotationTests
{
    private static ChannelDefinition Channel(bool rotate) => Samples.Channel("rot", destinations: new ScriptDestination
    {
        Name = "Out",
        Code = "if (msg.get('MSH-10') === 'STUCK') throw new Error('receiver rejects this one for now'); return 'ok';",
        Queue = new QueueSettings { Mode = QueueMode.Always, RetryIntervalSeconds = 300, Rotate = rotate },
    });

    [Fact]
    public async Task With_rotate_later_messages_pass_a_failing_one()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Channel(rotate: true));

        var stuck = await t.SendAsync("rot", Samples.Adt(controlId: "STUCK"));
        var next = await t.SendAsync("rot", Samples.Adt(controlId: "NEXT"));

        await t.WaitForAsync(next.MessageId, m => m.Destinations.Single().Status == MessageStatus.Sent);
        var held = await t.WaitForAsync(stuck.MessageId, m => m.Destinations.Single().Attempts >= 1);
        Assert.Equal(MessageStatus.Queued, held.Destinations.Single().Status);
    }

    [Fact]
    public async Task Without_rotate_the_failing_message_holds_the_queue()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Channel(rotate: false));

        var stuck = await t.SendAsync("rot", Samples.Adt(controlId: "STUCK"));
        var next = await t.SendAsync("rot", Samples.Adt(controlId: "NEXT"));

        await t.WaitForAsync(stuck.MessageId, m => m.Destinations.Single().Attempts >= 1);
        await Task.Delay(300);
        var waiting = await t.Store.GetAsync(next.MessageId, CancellationToken.None);
        Assert.Equal(MessageStatus.Queued, waiting!.Destinations.Single().Status);
        Assert.Equal(0, waiting.Destinations.Single().Attempts);
    }

    [Fact]
    public void Rotate_is_refused_where_it_cannot_work()
    {
        var never = Samples.Channel("rot", destinations: new ScriptDestination { Name = "Out", Code = "return 1;", Queue = new QueueSettings { Mode = QueueMode.Never, Rotate = true } });
        Assert.Contains(ChannelValidator.Validate(never, []), e => e.Contains("queue.rotate has no effect", StringComparison.Ordinal));

        var chain = Samples.Channel("rot",
            destinations: [new ScriptDestination { Name = "First", Code = "return 1;", Queue = new QueueSettings { Rotate = true } },
                new ScriptDestination { Name = "Second", Code = "return 1;", WaitForPrevious = true }]);
        Assert.Contains(ChannelValidator.Validate(chain, []), e => e.Contains("destinations[0].queue.rotate cannot be used in a chain", StringComparison.Ordinal));
    }
}
