using System.Net;

namespace WeDiscordPlugin.Tests;

public class DiscordMessageTests
{
    [Theory]
    [InlineData("#5865F2", 0x5865F2)]
    [InlineData("0x00ff00", 0x00FF00)]
    [InlineData("ff0000", 0xFF0000)]
    [InlineData("16711680", 16711680)]
    public void ParsesColors(string text, int expected)
    {
        Assert.True(DiscordMessage.TryParseColor(text, out var rgb));
        Assert.Equal(expected, rgb);
    }

    [Theory]
    [InlineData("red")]
    [InlineData("#1000000")]
    [InlineData("-5")]
    public void RejectsInvalidColors(string text) => Assert.False(DiscordMessage.TryParseColor(text, out _));

    [Fact]
    public void RejectsTooManyEmbeds()
    {
        var message = new DiscordMessage { Embeds = [.. Enumerable.Range(0, 11).Select(_ => new System.Text.Json.Nodes.JsonObject { ["title"] = "t" })] };

        Assert.False(message.TryBuildPayload(out _, out var error));
        Assert.Contains("10", error);
    }

    [Fact]
    public void RejectsEmbedTextOverTheTotalLimit()
    {
        var embeds = Enumerable.Range(0, 2)
            .Select(_ => new System.Text.Json.Nodes.JsonObject { ["description"] = new string('d', 4000) })
            .ToList();
        var message = new DiscordMessage { Embeds = embeds };

        Assert.False(message.TryBuildPayload(out _, out var error));
        Assert.Contains("6000", error);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.20.0.1", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("162.159.135.232", false)]
    [InlineData("2606:4700::6810:84e5", false)]
    public void ClassifiesInternalAddresses(string address, bool expected) =>
        Assert.Equal(expected, DiscordWebhookSender.IsInternal(IPAddress.Parse(address)));
}
