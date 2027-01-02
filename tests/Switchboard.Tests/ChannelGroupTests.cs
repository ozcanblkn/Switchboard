using System.Text.Json;
using System.Xml.Linq;
using Switchboard.Channels;
using Switchboard.Migration;

namespace Switchboard.Tests;

public sealed class ChannelGroupTests
{
    [Fact]
    public void The_group_is_read_from_channel_json_and_validated()
    {
        var channel = ChannelJson.Deserialize("""{ "id": "lab-in", "name": "Lab in", "group": "Laboratory", "source": { "type": "mllp", "port": 6690 } }""");
        Assert.Equal("Laboratory", channel.Group);
        Assert.Empty(ChannelValidator.Validate(channel, []));

        foreach (var bad in new[] { "", " Laboratory", "Laboratory ", new string('x', 65), "Lab\nResults" })
            Assert.Contains(ChannelValidator.Validate(channel with { Group = bad }, []), e => e.StartsWith("group:", StringComparison.Ordinal));
        Assert.DoesNotContain(ChannelValidator.Validate(channel with { Group = null }, []), e => e.StartsWith("group:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_channel_status_carries_the_group_for_the_console()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("grouped", null, Samples.Capture()) with { Group = "Radiology" });
        await t.DeployAsync(Samples.Channel("loose", null, Samples.Capture()));

        var status = await t.Engine.StatusAsync(CancellationToken.None);
        Assert.Equal("Radiology", status.Single(s => s.Id == "grouped").Group);
        Assert.Null(status.Single(s => s.Id == "loose").Group);
        // the API omits nulls, so an ungrouped channel simply has no group property
        Assert.Contains("\"group\":\"Radiology\"", JsonSerializer.Serialize(status.Single(s => s.Id == "grouped"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public void A_server_export_maps_group_membership_by_id()
    {
        var result = MirthImporter.Import(MirthImportTests.Fixture("mirth-server-export.xml"));
        Assert.Equal("Laboratory", result.Channels.Single(c => c.Id == "lab-results-router").Definition!.Group);
        Assert.Equal("Laboratory", result.Channels.Single(c => c.Id == "lab-archive").Definition!.Group);
        Assert.Null(result.Channels.Single(c => c.Id == "outbox-poller").Definition!.Group);
    }

    [Fact]
    public void A_group_export_puts_its_channels_in_the_group_and_the_default_group_maps_to_none()
    {
        var channel = XDocument.Parse(MirthImportTests.Fixture("mirth-adt-channel.xml")).Root!;
        XDocument Group(string id, string name) => new(new XElement("channelGroup",
            new XElement("id", id), new XElement("name", name), new XElement("channels", new XElement(channel))));

        var grouped = MirthImporter.Import(Group("3f0e0000-0000-4000-8000-00000000bb01", "  Admissions (NORTH)  "));
        Assert.Equal("Admissions (NORTH)", Assert.Single(grouped.Channels).Definition!.Group);
        var definition = grouped.Channels[0].Definition!;
        Assert.DoesNotContain(ChannelValidator.Validate(definition, []), e => e.StartsWith("group:", StringComparison.Ordinal));

        var loose = MirthImporter.Import(Group("Default Group", "[Default Group]"));
        Assert.Null(Assert.Single(loose.Channels).Definition!.Group);
    }
}
