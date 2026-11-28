using System.Net;
using System.Text.Json;
using static WeDiscordPlugin.Tests.TestSupport;

namespace WeDiscordPlugin.Tests;

public class DiscordSendMessageElementHandlerTests
{
    [Fact]
    public void Metadata_TypeIsPrefixedWithPluginId()
    {
        var (handler, _, _) = CreateHandler();

        Assert.Equal("discord-send-message", handler.Type);
        Assert.StartsWith("discord-", handler.Type);
        Assert.Contains(handler.Metadata.Fields, f => f.Key == "webhookUrl" && f.Required);
    }

    [Fact]
    public async Task PostsContent_ToWebhookWithWait_AndReturnsMessageIds()
    {
        var (handler, http, _) = CreateHandler();
        http.Respond(HttpStatusCode.OK, MessageJson);
        var console = new TestConsole();

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = "Hello" }, console: console));

        Assert.True(result.Success, result.Error);
        Assert.Equal("111", result.Output!["messageId"]);
        Assert.Equal("222", result.Output["channelId"]);
        Assert.Equal(200, result.Output["statusCode"]);
        Assert.Equal(1, result.Output["attempts"]);

        var (request, body) = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"https://discord.com/api/v10/webhooks/123456789012345678/{Token}?wait=true", request.RequestUri!.ToString());

        using var json = JsonDocument.Parse(body);
        Assert.Equal("Hello", json.RootElement.GetProperty("content").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());

        Assert.DoesNotContain(console.Lines, l => l.Message.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolvesPlaceholders_FromEnvVariablesAndInputs()
    {
        var (handler, http, _) = CreateHandler();
        http.Respond(HttpStatusCode.OK, MessageJson);
        var variables = new Dictionary<string, object?>
        {
            ["env"] = new Dictionary<string, object?> { ["DiscordWebhookUrl"] = WebhookUrl },
            ["orderId"] = 42,
        };
        var inputs = new Dictionary<string, object?> { ["customer"] = new Dictionary<string, object?> { ["name"] = "Anna" } };

        var result = await handler.ExecuteAsync(Context(
            new() { ["webhookUrl"] = "{{env.DiscordWebhookUrl}}", ["content"] = "Order {{variables.orderId}} by {{inputs.customer.name}}", ["username"] = "{{prev.customer.name}}" },
            variables,
            inputs));

        Assert.True(result.Success, result.Error);
        using var json = JsonDocument.Parse(http.Requests[0].Body);
        Assert.Equal("Order 42 by Anna", json.RootElement.GetProperty("content").GetString());
        Assert.Equal("Anna", json.RootElement.GetProperty("username").GetString());
    }

    [Fact]
    public async Task BuildsEmbeds_FromSimpleFieldsAndJson()
    {
        var (handler, http, _) = CreateHandler();
        http.Respond(HttpStatusCode.OK, MessageJson);
        var variables = new Dictionary<string, object?> { ["color"] = 16711680, ["title"] = "He said \"hi\"" };

        var result = await handler.ExecuteAsync(Context(
            new()
            {
                ["webhookUrl"] = WebhookUrl,
                ["embeds"] = """[{ "title": "{{variables.title}}", "color": "{{variables.color}}" }]""",
                ["embedTitle"] = "Simple",
                ["embedDescription"] = "Body",
                ["embedColor"] = "#00ff00",
                ["embedFooter"] = "footer",
                ["embedImageUrl"] = "https://example.com/a.png",
            },
            variables));

        Assert.True(result.Success, result.Error);
        using var json = JsonDocument.Parse(http.Requests[0].Body);
        var embeds = json.RootElement.GetProperty("embeds");
        Assert.Equal(2, embeds.GetArrayLength());
        Assert.Equal("He said \"hi\"", embeds[0].GetProperty("title").GetString());
        Assert.Equal(16711680, embeds[0].GetProperty("color").GetInt32());
        Assert.Equal("Simple", embeds[1].GetProperty("title").GetString());
        Assert.Equal(0x00FF00, embeds[1].GetProperty("color").GetInt32());
        Assert.Equal("https://example.com/a.png", embeds[1].GetProperty("image").GetProperty("url").GetString());
        Assert.False(json.RootElement.TryGetProperty("content", out _));
    }

    [Theory]
    [InlineData("http://discord.com/api/webhooks/1/abc")]
    [InlineData("https://evil.example.com/api/webhooks/1/abc")]
    [InlineData("https://discord.com.evil.example/api/webhooks/1/abc")]
    [InlineData("https://169.254.169.254/api/webhooks/1/abc")]
    [InlineData("https://localhost/api/webhooks/1/abc")]
    [InlineData("https://discord.com:8443/api/webhooks/1/abc")]
    [InlineData("https://user:pass@discord.com/api/webhooks/1/abc")]
    [InlineData("https://discord.com/api/users/@me")]
    [InlineData("https://discord.com/api/webhooks/1/abc/messages/2")]
    [InlineData("https://discord.com/api/webhooks/../../users/1/abc")]
    [InlineData("not a url")]
    [InlineData("")]
    public async Task RefusesNonDiscordWebhookUrls_WithoutSendingAnything(string url)
    {
        var (handler, http, _) = CreateHandler();

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = url, ["content"] = "x" }));

        Assert.False(result.Success);
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/123/tok")]
    [InlineData("https://discordapp.com/api/webhooks/123/tok/")]
    [InlineData("https://canary.discord.com/api/v10/webhooks/123/tok?wait=false&x=1")]
    public void AcceptsDiscordWebhookUrls_AndRebuildsTheRequestUrl(string url)
    {
        Assert.True(DiscordWebhookUrl.TryParse(url, out var webhook, out var error), error);
        var uri = webhook!.ExecuteUri("999");

        Assert.Equal($"/api/v10/webhooks/123/tok", uri.AbsolutePath);
        Assert.Equal("?wait=true&thread_id=999", uri.Query);
        Assert.DoesNotContain("tok", webhook.Redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailsWithoutContentOrEmbed()
    {
        var (handler, http, _) = CreateHandler();

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = "  " }));

        Assert.False(result.Success);
        Assert.Contains("Nothing to send", result.Error);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task FailsWhenContentIsTooLong()
    {
        var (handler, http, _) = CreateHandler();

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = new string('a', 2001) }));

        Assert.False(result.Success);
        Assert.Contains("2000", result.Error);
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("My Discord Bot")]
    [InlineData("clyde")]
    public async Task FailsOnUsernamesDiscordRefuses(string username)
    {
        var (handler, http, _) = CreateHandler();

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = "x", ["username"] = username }));

        Assert.False(result.Success);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task FailsOnInvalidEmbedsJson()
    {
        var (handler, _, _) = CreateHandler();

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["embeds"] = "{ not json" }));

        Assert.False(result.Success);
        Assert.Contains("Embeds (JSON)", result.Error);
    }

    [Fact]
    public async Task FailsOnNonNumericThreadId()
    {
        var (handler, _, _) = CreateHandler();

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = "x", ["threadId"] = "12&wait=false" }));

        Assert.False(result.Success);
    }

    [Theory]
    [InlineData("users", new[] { "users" })]
    [InlineData("users and roles", new[] { "users", "roles" })]
    [InlineData("all", new[] { "users", "roles", "everyone" })]
    public async Task AllowedMentions_FollowTheSetting(string setting, string[] expected)
    {
        var (handler, http, _) = CreateHandler();
        http.Respond(HttpStatusCode.OK, MessageJson);

        await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = "@everyone", ["mentions"] = setting }));

        using var json = JsonDocument.Parse(http.Requests[0].Body);
        var parse = json.RootElement.GetProperty("allowed_mentions").GetProperty("parse").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(expected, parse);
    }

    [Fact]
    public async Task RetriesRateLimit_WaitingAsDiscordAsks()
    {
        var (handler, http, delays) = CreateHandler();
        http.Respond(HttpStatusCode.TooManyRequests, """{"message":"You are being rate limited.","retry_after":1.5,"global":false}""")
            .Respond(HttpStatusCode.OK, MessageJson);

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = "x" }));

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, result.Output!["attempts"]);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1.5) }, delays);
    }

    [Fact]
    public async Task RetriesServerErrorsAndNetworkErrors_ThenGivesUp()
    {
        var (handler, http, delays) = CreateHandler();
        http.Respond(HttpStatusCode.BadGateway)
            .Throw(new HttpRequestException($"connection reset while sending to /{Token}"))
            .Respond(HttpStatusCode.ServiceUnavailable);
        var console = new TestConsole();

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = "x", ["maxAttempts"] = 3 }, console: console));

        Assert.False(result.Success);
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, delays);
        Assert.Equal(503, result.Output!["statusCode"]);
        Assert.Contains("gave up after 3 attempts", result.Error);
        Assert.DoesNotContain(console.Lines, l => l.Message.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DoesNotRetryClientErrors_AndReportsDiscordsMessage()
    {
        var (handler, http, delays) = CreateHandler();
        http.Respond(HttpStatusCode.NotFound, """{"message":"Unknown Webhook","code":10015}""");

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = "x" }));

        Assert.False(result.Success);
        Assert.Single(http.Requests);
        Assert.Empty(delays);
        Assert.Contains("Unknown Webhook", result.Error);
        Assert.Contains("10015", result.Error);
    }

    [Fact]
    public async Task FailsWhenRateLimitIsLongerThanItWaits()
    {
        var (handler, http, delays) = CreateHandler();
        http.Respond(HttpStatusCode.TooManyRequests, """{"message":"You are being rate limited.","retry_after":120}""");

        var result = await handler.ExecuteAsync(Context(new() { ["webhookUrl"] = WebhookUrl, ["content"] = "x" }));

        Assert.False(result.Success);
        Assert.Single(http.Requests);
        Assert.Empty(delays);
    }
}
