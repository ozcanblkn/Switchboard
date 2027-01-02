using Switchboard.Channels;
using Switchboard.Server.Security;
using Switchboard.Server.Hosting;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Content retention, keeping failed messages and event retention.</summary>
public sealed class PruningTests
{
    [Fact]
    public async Task Clearing_content_keeps_metadata_and_drops_the_search_text()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("p", destinations: new ScriptDestination { Name = "Out", Code = "return 'ACK';" }));
        var sent = await t.SendAsync("p", Samples.Adt(controlId: "C1", name: "Quill^Ada"));
        Assert.Single((await t.Store.SearchAsync(new MessageQuery { ChannelId = "p", Text = "Quill" }, CancellationToken.None)).Items);

        Assert.Equal(0, await t.Store.PruneContentAsync("p", DateTimeOffset.UtcNow.AddDays(-1), keepErrors: false, CancellationToken.None));
        Assert.Equal(1, await t.Store.PruneContentAsync("p", DateTimeOffset.UtcNow.AddMinutes(1), keepErrors: false, CancellationToken.None));

        var detail = await t.Store.GetAsync(sent.MessageId, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Null(detail.Raw);
        Assert.Null(detail.Transformed);
        Assert.Empty(detail.SourceMap);
        Assert.Equal(MessageStatus.Sent, detail.Message.Status);
        Assert.Equal(sent.MessageId, detail.Message.Id);
        var delivery = Assert.Single(detail.Destinations);
        Assert.Null(delivery.Encoded);
        Assert.Null(delivery.Response);
        Assert.Empty((await t.Store.SearchAsync(new MessageQuery { ChannelId = "p", Text = "Quill" }, CancellationToken.None)).Items);
        Assert.False(await t.Store.HasContentAsync(sent.MessageId, CancellationToken.None));
        // a second pass finds nothing left to clear
        Assert.Equal(0, await t.Store.PruneContentAsync("p", DateTimeOffset.UtcNow.AddMinutes(1), keepErrors: false, CancellationToken.None));
    }

    [Fact]
    public async Task Failed_messages_are_kept_whole_when_asked()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("p", destinations: new ScriptDestination
        {
            Name = "Out",
            Code = "if (msg.get('MSH-10') === 'BAD') throw new Error('refused'); return 'ACK';",
            Queue = new QueueSettings { Mode = QueueMode.Never },
        }));
        var good = await t.SendAsync("p", Samples.Adt(controlId: "GOOD"));
        var bad = await t.SendAsync("p", Samples.Adt(controlId: "BAD"));
        Assert.Equal(MessageStatus.Error, bad.Status);
        var later = DateTimeOffset.UtcNow.AddMinutes(1);

        Assert.Equal(1, await t.Store.PruneContentAsync("p", later, keepErrors: true, CancellationToken.None));
        Assert.True(await t.Store.HasContentAsync(bad.MessageId, CancellationToken.None));
        Assert.False(await t.Store.HasContentAsync(good.MessageId, CancellationToken.None));

        Assert.Equal(1, await t.Store.PruneAsync("p", later, keepErrors: true, CancellationToken.None));
        Assert.NotNull(await t.Store.GetAsync(bad.MessageId, CancellationToken.None));
        Assert.Equal(1, await t.Store.PruneAsync("p", later, keepErrors: false, CancellationToken.None));
        Assert.Null(await t.Store.GetAsync(bad.MessageId, CancellationToken.None));
    }

    [Fact]
    public void Content_and_event_cutoffs_follow_the_settings()
    {
        var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        Assert.Null(Pruner.ContentCutoff(new StorageSettings(), new DemoOptions(), now));
        Assert.Equal(now.AddDays(-7), Pruner.ContentCutoff(new StorageSettings { RetainContentDays = 7 }, new DemoOptions(), now));
        Assert.Null(Pruner.ContentCutoff(new StorageSettings { RetainContentDays = 7 }, new DemoOptions { Enabled = true }, now));

        Assert.Null(Pruner.EventCutoff(new SwitchboardOptions(), now));
        Assert.Equal(now.AddDays(-90), Pruner.EventCutoff(new SwitchboardOptions { EventRetainDays = 90 }, now));
        Assert.Equal(now.AddHours(-6), Pruner.EventCutoff(new SwitchboardOptions { EventRetainDays = 90, Demo = new DemoOptions { Enabled = true, ResetHours = 6 } }, now));
    }

    [Theory]
    [InlineData(30, 7, true, null)]
    [InlineData(0, 7, true, null)]
    [InlineData(30, 30, true, "must be less than storage.retainDays")]
    [InlineData(30, -1, true, "storage.retainContentDays cannot be negative")]
    [InlineData(-1, 0, true, "storage.retainDays cannot be negative")]
    [InlineData(30, 7, false, "no effect when storage.storeContent is false")]
    public void Retention_settings_are_validated(int retainDays, int contentDays, bool storeContent, string? error)
    {
        var channel = Samples.Channel("p", destinations: new ScriptDestination { Name = "Out", Code = "return 1;" }) with
        {
            Storage = new StorageSettings { RetainDays = retainDays, RetainContentDays = contentDays, StoreContent = storeContent },
        };
        var errors = ChannelValidator.Validate(channel, []);
        if (error is null) Assert.Empty(errors);
        else Assert.Contains(errors, e => e.Contains(error, StringComparison.Ordinal));
    }
}
