using Switchboard.Alerts;
using Switchboard.Channels;

namespace Switchboard.Tests;

/// <summary>The sample configuration is the first thing people run: it must always deploy cleanly.</summary>
public class SampleConfigTests
{
    private static string SamplesDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "samples", "config"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("samples/config not found above the test output."), "samples", "config");
    }

    [Fact]
    public void Every_sample_channel_and_alert_rule_is_valid()
    {
        var repo = new ChannelRepository(SamplesDirectory());
        var (channels, errors) = repo.LoadChannels();

        Assert.Empty(errors);
        Assert.True(channels.Count >= 6);
        foreach (var c in channels) Assert.Empty(ChannelValidator.Validate(c, channels));

        var alerts = AlertJson.Deserialize(repo.LoadAlertsText()!);
        Assert.NotEmpty(alerts.Alerts);
        Assert.Empty(AlertJson.Validate(alerts, channels.Select(c => c.Id), smtpConfigured: false));
    }
}
