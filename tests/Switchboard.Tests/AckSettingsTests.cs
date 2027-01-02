using Switchboard.Channels;
using Switchboard.Hl7;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Channel-specific ACK codes, MSA-3 texts and MSH-15 handling.</summary>
public sealed class AckSettingsTests
{
    private static Hl7Message Inbound(string acceptAck = "") =>
        Hl7Message.Parse(Samples.Adt(controlId: "K1").Replace("|P|2.5\r", $"|P|2.5|||{acceptAck}\r", StringComparison.Ordinal));

    [Fact]
    public void Codes_and_texts_replace_the_defaults_and_the_error_stays_in_err_8()
    {
        var settings = new AckSettings { AcceptCode = "CA", ErrorCode = "CE", AcceptText = "Received by NORTH", ErrorText = "Could not process" };

        var accept = Hl7Message.Parse(Acknowledgement.Generate(Inbound(), AckCode.Accept, null, settings)!);
        Assert.Equal(("CA", "K1", "Received by NORTH"), (accept.Get("MSA-1"), accept.Get("MSA-2"), accept.Get("MSA-3")));
        Assert.Equal(0, accept.Count("ERR"));

        var error = Hl7Message.Parse(Acknowledgement.Generate(Inbound(), AckCode.Error, "Out: connection refused", settings)!);
        Assert.Equal(("CE", "Could not process", "Out: connection refused"), (error.Get("MSA-1"), error.Get("MSA-3"), error.Get("ERR-8")));
        Assert.Equal("207", error.Get("ERR-3.1"));

        // without settings nothing changes
        var plain = Hl7Message.Parse(Acknowledgement.Generate(Inbound(), AckCode.Error, "boom", null)!);
        Assert.Equal(("AE", "boom", "boom"), (plain.Get("MSA-1"), plain.Get("MSA-3"), plain.Get("ERR-8")));

        var reject = Acknowledgement.GenerateForUnparseable("not HL7", new AckSettings { RejectCode = "CR", RejectText = "Rejected" });
        Assert.Contains("MSA|CR||Rejected", reject, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NE", true, false)]
    [InlineData("NE", false, false)]
    [InlineData("SU", true, true)]
    [InlineData("SU", false, false)]
    [InlineData("ER", true, false)]
    [InlineData("ER", false, true)]
    [InlineData("AL", false, true)]
    [InlineData("", true, true)]
    public void Msh_15_decides_whether_an_ack_is_sent(string acceptAck, bool positive, bool sent)
    {
        var settings = new AckSettings { UseMsh15 = true };
        var ack = Acknowledgement.Generate(Inbound(acceptAck), positive ? AckCode.Accept : AckCode.Error, positive ? null : "failed", settings);
        Assert.Equal(sent, ack is not null);
        // ignored unless asked for
        Assert.NotNull(Acknowledgement.Generate(Inbound(acceptAck), AckCode.Accept, null, new AckSettings()));
    }

    [Fact]
    public async Task A_channel_answers_with_its_own_codes()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("acks", destinations: new ScriptDestination
        {
            Name = "Out",
            Code = "if (msg.get('MSH-10') === 'BAD') throw new Error('refused'); return 'ok';",
            Queue = new QueueSettings { Mode = QueueMode.Never },
        }) with { Source = new ChannelSource { Ack = new AckSettings { AcceptCode = "CA", ErrorCode = "CE", UseMsh15 = true } } });

        var good = await t.SendAsync("acks", Samples.Adt(controlId: "GOOD"));
        Assert.Equal("CA", Hl7Message.Parse(good.Response!).Get("MSA-1"));
        var bad = await t.SendAsync("acks", Samples.Adt(controlId: "BAD"));
        Assert.Equal("CE", Hl7Message.Parse(bad.Response!).Get("MSA-1"));
        var quiet = await t.SendAsync("acks", Samples.Adt(controlId: "Q").Replace("|P|2.5\r", "|P|2.5|||NE\r", StringComparison.Ordinal));
        Assert.Equal(MessageStatus.Sent, quiet.Status);
        Assert.Null(quiet.Response);
    }

    [Theory]
    [InlineData("CA", "AE", "AR", DataType.Hl7v2, ResponseMode.AfterProcessing, null)]
    [InlineData("XX", "AE", "AR", DataType.Hl7v2, ResponseMode.AfterProcessing, "source.ack.acceptCode 'XX' is not an HL7 acknowledgement code")]
    [InlineData("AE", "AE", "AR", DataType.Hl7v2, ResponseMode.AfterProcessing, "source.ack.acceptCode 'AE' would tell the sender the opposite")]
    [InlineData("AA", "CA", "AR", DataType.Hl7v2, ResponseMode.AfterProcessing, "source.ack.errorCode 'CA' would tell the sender the opposite")]
    [InlineData("AA", "AE", "AR", DataType.Json, ResponseMode.AfterProcessing, "source.ack applies to hl7v2 channels only")]
    [InlineData("AA", "AE", "AR", DataType.Hl7v2, ResponseMode.None, "source.ack has no effect when source.response is none")]
    public void Ack_settings_are_validated(string accept, string error, string reject, DataType dataType, ResponseMode response, string? message)
    {
        var channel = Samples.Channel("acks", destinations: new ScriptDestination { Name = "Out", Code = "return 1;" }) with
        {
            DataType = dataType,
            Source = new ChannelSource { Response = response, Ack = new AckSettings { AcceptCode = accept, ErrorCode = error, RejectCode = reject } },
        };
        var errors = ChannelValidator.Validate(channel, []);
        if (message is null) Assert.Empty(errors);
        else Assert.Contains(errors, e => e.Contains(message, StringComparison.Ordinal));
    }
}
