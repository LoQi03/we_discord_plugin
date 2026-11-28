using System.Text.RegularExpressions;

namespace WeDiscordPlugin;

/// <summary>
/// A validated Discord channel webhook URL. This is the plugin's SSRF guard: only <c>https</c> URLs on Discord's
/// own hosts with the <c>/api/webhooks/{id}/{token}</c> path are accepted, so a workflow (or data flowing into
/// one) can never point the request at another host, an internal address or another Discord API route. The
/// request URL is rebuilt from the parsed id and token, so nothing else from the input (user info, port, query,
/// fragment) is ever sent.
/// </summary>
internal sealed partial class DiscordWebhookUrl
{
    /// <summary>Hosts that serve Discord's webhook API.</summary>
    public static readonly IReadOnlySet<string> AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "discord.com",
        "ptb.discord.com",
        "canary.discord.com",
        "discordapp.com",
        "ptb.discordapp.com",
        "canary.discordapp.com",
    };

    private DiscordWebhookUrl(string host, string webhookId, string token)
    {
        this.Host = host;
        this.WebhookId = webhookId;
        this.Token = token;
    }

    /// <summary>Gets the Discord host (lower case).</summary>
    public string Host { get; }

    /// <summary>Gets the webhook's numeric id.</summary>
    public string WebhookId { get; }

    /// <summary>Gets the webhook token. Secret: never log it.</summary>
    public string Token { get; }

    /// <summary>Gets a form that is safe for logs and error messages (no token).</summary>
    public string Redacted => $"https://{this.Host}/api/webhooks/{this.WebhookId}/***";

    [GeneratedRegex(@"^/api(?:/v\d{1,2})?/webhooks/(\d{1,25})/([A-Za-z0-9_\-]{1,200})/?$")]
    private static partial Regex PathRegex();

    /// <summary>Parses and validates a webhook URL.</summary>
    /// <param name="value">The URL as configured (after template resolution).</param>
    /// <param name="url">The parsed URL when valid.</param>
    /// <param name="error">A user-facing reason when invalid. Never contains the token.</param>
    /// <returns><see langword="true"/> when the URL is a Discord webhook URL.</returns>
    public static bool TryParse(string? value, out DiscordWebhookUrl? url, out string? error)
    {
        url = null;
        value = value?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            error = "Webhook URL is empty. Set it, e.g. to {{env.DiscordWebhookUrl}} with the URL stored as a secret environment variable.";
            return false;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            error = "Webhook URL is not an absolute URL.";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            error = $"Webhook URL must use https (got '{uri.Scheme}').";
            return false;
        }

        var host = uri.IdnHost.TrimEnd('.');
        if (!AllowedHosts.Contains(host))
        {
            error = $"Webhook URL must point to discord.com (got '{host}'). Other hosts are refused.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
        {
            error = "Webhook URL must not contain credentials or a port.";
            return false;
        }

        var match = PathRegex().Match(uri.AbsolutePath);
        if (!match.Success)
        {
            error = "Webhook URL must look like https://discord.com/api/webhooks/<id>/<token>.";
            return false;
        }

        url = new DiscordWebhookUrl(host.ToLowerInvariant(), match.Groups[1].Value, match.Groups[2].Value);
        error = null;
        return true;
    }

    /// <summary>Builds the request URL for "execute webhook".</summary>
    /// <param name="threadId">Optional thread to post into (numeric id).</param>
    /// <returns>The URL, with <c>wait=true</c> so Discord returns the created message.</returns>
    public Uri ExecuteUri(string? threadId)
    {
        var query = "wait=true";
        if (!string.IsNullOrEmpty(threadId))
        {
            query += "&thread_id=" + Uri.EscapeDataString(threadId);
        }

        return new Uri($"https://{this.Host}/api/v10/webhooks/{this.WebhookId}/{this.Token}?{query}");
    }
}
