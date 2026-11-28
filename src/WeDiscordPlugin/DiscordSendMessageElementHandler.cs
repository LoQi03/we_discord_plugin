using System.Globalization;
using System.Text.Json.Nodes;
using WorkflowEngine.Abstraction.Attributes;
using WorkflowEngine.Abstraction.Elements;

namespace WeDiscordPlugin;

/// <summary>
/// "Discord message" workflow element: posts a message to a Discord channel through a channel webhook
/// (Channel settings &gt; Integrations &gt; Webhooks). Every text field accepts <c>{{...}}</c> placeholders, the
/// same as the built-in elements, e.g. <c>{{env.DiscordWebhookUrl}}</c> for the webhook URL kept as a secret
/// tenant environment variable.
/// </summary>
[RegisterDI(typeof(IWorkflowElementHandler))]
public sealed class DiscordSendMessageElementHandler : IWorkflowElementHandler
{
    /// <summary>The element type key saved in workflows. Never change it: saved workflows refer to it.</summary>
    public const string ElementType = "discord-send-message";

    private readonly DiscordWebhookSender sender;

    /// <summary>Initializes a new instance of the <see cref="DiscordSendMessageElementHandler"/> class.</summary>
    public DiscordSendMessageElementHandler()
        : this(new DiscordWebhookSender())
    {
    }

    /// <summary>Initializes a new instance of the <see cref="DiscordSendMessageElementHandler"/> class with a custom sender (tests).</summary>
    /// <param name="sender">The sender.</param>
    internal DiscordSendMessageElementHandler(DiscordWebhookSender sender)
    {
        this.sender = sender;
    }

    /// <inheritdoc/>
    public string Type => ElementType;

    /// <inheritdoc/>
    public WorkflowElementMetadata Metadata => new(
        Category: "action",
        Label: "Discord Message",
        Icon: "message-circle",
        Description: "Post a message to a Discord channel through a channel webhook. Keep the webhook URL in a secret environment variable.",
        Fields:
        [
            new ElementFieldSchema("webhookUrl", "Webhook URL", ElementFieldKind.Text, Default: "{{env.DiscordWebhookUrl}}", Required: true),
            new ElementFieldSchema("content", "Content", ElementFieldKind.TextArea),
            new ElementFieldSchema("username", "Username (optional)", ElementFieldKind.Text),
            new ElementFieldSchema("avatarUrl", "Avatar URL (optional)", ElementFieldKind.Text),
            new ElementFieldSchema("embedTitle", "Embed Title", ElementFieldKind.Text),
            new ElementFieldSchema("embedDescription", "Embed Description", ElementFieldKind.TextArea),
            new ElementFieldSchema("embedUrl", "Embed Link URL", ElementFieldKind.Text),
            new ElementFieldSchema("embedColor", "Embed Color", ElementFieldKind.Text, Default: "#5865F2"),
            new ElementFieldSchema("embedImageUrl", "Embed Image URL", ElementFieldKind.Text),
            new ElementFieldSchema("embedFooter", "Embed Footer", ElementFieldKind.Text),
            new ElementFieldSchema("embeds", "Embeds (JSON, advanced)", ElementFieldKind.TextArea),
            new ElementFieldSchema("mentions", "Allowed Mentions", ElementFieldKind.Select, Options: DiscordMessage.MentionOptions, Default: "none"),
            new ElementFieldSchema("threadId", "Thread ID (optional)", ElementFieldKind.Text),
            new ElementFieldSchema("threadName", "New Forum Post Title (optional)", ElementFieldKind.Text),
            new ElementFieldSchema("tts", "Text-to-Speech", ElementFieldKind.Switch, Default: false),
            new ElementFieldSchema("maxAttempts", "Max Attempts", ElementFieldKind.Number, Default: 3),
            new ElementFieldSchema("timeoutMs", "Timeout per Attempt (ms)", ElementFieldKind.Number, Default: 15000),
        ],
        Outputs:
        [
            new ElementOutputSchema("messageId", "Message ID", "string", "Id of the posted Discord message."),
            new ElementOutputSchema("channelId", "Channel ID", "string", "Id of the channel or thread the message was posted to."),
            new ElementOutputSchema("statusCode", "Status Code", "number", "Discord's HTTP status code (0 when Discord could not be reached)."),
            new ElementOutputSchema("attempts", "Attempts", "number", "How many requests were sent, retries included."),
        ]);

    /// <inheritdoc/>
    public async Task<ElementExecutionResult> ExecuteAsync(ElementExecutionContext context, CancellationToken cancellationToken = default)
    {
        var variables = context.Variables as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>(context.Variables);
        string Field(string key) => TemplateResolver.Resolve(context.Config.GetValueOrDefault(key)?.ToString(), variables, context.Inputs);

        // The URL embeds the webhook's secret token: errors and console lines only ever show the redacted form.
        if (!DiscordWebhookUrl.TryParse(Field("webhookUrl"), out var webhook, out var urlError))
        {
            return Fail(context, urlError!);
        }

        var threadId = Field("threadId").Trim();
        if (threadId.Length > 0 && !threadId.All(char.IsAsciiDigit))
        {
            return Fail(context, "Thread ID must be a numeric Discord id.");
        }

        if (!DiscordMessage.TryParseEmbeds(
                context.Config.GetValueOrDefault("embeds")?.ToString(),
                text => TemplateResolver.Resolve(text, variables, context.Inputs),
                expression => TemplateResolver.ResolveExpression(expression, variables, context.Inputs),
                out var embeds,
                out var embedsError))
        {
            return Fail(context, embedsError!);
        }

        if (!DiscordMessage.TryBuildSimpleEmbed(
                Field("embedTitle"),
                Field("embedDescription"),
                Field("embedUrl"),
                Field("embedColor"),
                Field("embedImageUrl"),
                Field("embedFooter"),
                out var simpleEmbed,
                out var simpleError))
        {
            return Fail(context, simpleError!);
        }

        if (simpleEmbed is not null)
        {
            embeds.Add(simpleEmbed);
        }

        var message = new DiscordMessage
        {
            Content = Field("content"),
            Username = Field("username"),
            AvatarUrl = Field("avatarUrl"),
            ThreadName = Field("threadName"),
            Mentions = Field("mentions"),
            Tts = ToBool(context.Config.GetValueOrDefault("tts")),
            Embeds = embeds,
        };

        if (!message.TryBuildPayload(out JsonObject payload, out var payloadError))
        {
            return Fail(context, payloadError!);
        }

        var maxAttempts = Math.Clamp(ToInt(context.Config.GetValueOrDefault("maxAttempts"), 3), 1, 10);
        var timeoutMs = Math.Clamp(ToInt(context.Config.GetValueOrDefault("timeoutMs"), 15000), 1000, 120000);

        var result = await this.sender.SendAsync(
            webhook!,
            threadId.Length > 0 ? threadId : null,
            payload,
            maxAttempts,
            TimeSpan.FromMilliseconds(timeoutMs),
            context.Log,
            cancellationToken);

        var output = new Dictionary<string, object?>
        {
            ["messageId"] = result.MessageId,
            ["channelId"] = result.ChannelId,
            ["statusCode"] = result.StatusCode,
            ["attempts"] = result.Attempts,
        };

        if (!result.Success)
        {
            context.Log("Error", $"Discord message to {webhook!.Redacted} failed: {result.Error}");
            return new ElementExecutionResult(false, output, Error: result.Error);
        }

        context.Log("Info", $"Discord message {result.MessageId} posted via {webhook!.Redacted} ({result.StatusCode}{(result.Attempts > 1 ? $", attempt {result.Attempts}" : string.Empty)}).");
        return ElementExecutionResult.Ok(output);
    }

    private static ElementExecutionResult Fail(ElementExecutionContext context, string error)
    {
        context.Log("Error", error);
        return ElementExecutionResult.Fail(error);
    }

    private static int ToInt(object? value, int fallback) =>
        value is not null && double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? (int)parsed : fallback;

    private static bool ToBool(object? value) =>
        value is bool b ? b : bool.TryParse(value?.ToString(), out var parsed) && parsed;
}
