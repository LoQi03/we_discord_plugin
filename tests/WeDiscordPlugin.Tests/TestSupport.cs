using System.Net;
using System.Text;
using WorkflowEngine.Abstraction.Elements;

namespace WeDiscordPlugin.Tests;

/// <summary>Answers requests from a queue and records what was sent.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> responses = new();

    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    public FakeHandler Respond(HttpStatusCode status, string body = "", Action<HttpResponseMessage>? configure = null)
    {
        this.responses.Enqueue(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            configure?.Invoke(response);
            return response;
        });
        return this;
    }

    public FakeHandler Throw(Exception exception)
    {
        this.responses.Enqueue(_ => throw exception);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        this.Requests.Add((request, body));
        if (this.responses.Count == 0)
        {
            throw new InvalidOperationException("No more fake responses queued.");
        }

        return this.responses.Dequeue()(request);
    }
}

/// <summary>Collects console lines.</summary>
internal sealed class TestConsole : IExecutionConsole
{
    public List<(string Level, string Message)> Lines { get; } = [];

    public void Log(Guid runId, bool broadcastLive, string elementId, string level, string message) => this.Lines.Add((level, message));

    public IReadOnlyList<ConsoleLogEntry> DrainBuffer(Guid runId) => [];
}

internal static class TestSupport
{
    public const string WebhookUrl = "https://discord.com/api/webhooks/123456789012345678/AbC-def_GhI123";

    public const string Token = "AbC-def_GhI123";

    public const string MessageJson = """{"id":"111","channel_id":"222","content":"hi"}""";

    public static (DiscordSendMessageElementHandler Handler, FakeHandler Http, List<TimeSpan> Delays) CreateHandler()
    {
        var http = new FakeHandler();
        var delays = new List<TimeSpan>();
        var sender = new DiscordWebhookSender(new HttpClient(http), (d, _) =>
        {
            delays.Add(d);
            return Task.CompletedTask;
        });
        return (new DiscordSendMessageElementHandler(sender), http, delays);
    }

    public static ElementExecutionContext Context(
        Dictionary<string, object?> config,
        Dictionary<string, object?>? variables = null,
        Dictionary<string, object?>? inputs = null,
        TestConsole? console = null) =>
        new("discord-1", config, variables ?? [], inputs ?? [], Console: console);
}
