using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeDiscordPlugin;

/// <summary>Outcome of <see cref="DiscordWebhookSender.SendAsync"/>.</summary>
/// <param name="Success">Whether Discord accepted the message.</param>
/// <param name="StatusCode">The last HTTP status code, or 0 when no response was received.</param>
/// <param name="Attempts">How many requests were made.</param>
/// <param name="MessageId">The created message's id (on success).</param>
/// <param name="ChannelId">The channel (or thread) the message was posted to (on success).</param>
/// <param name="Error">Why it failed. Never contains the webhook token.</param>
internal sealed record DiscordSendResult(bool Success, int StatusCode, int Attempts, string? MessageId, string? ChannelId, string? Error);

/// <summary>
/// Sends one webhook message, retrying what is worth retrying: rate limits (429, waiting as long as Discord
/// asks, up to <see cref="MaxRetryWait"/>), Discord-side errors (500/502/503/504) and network errors, with
/// exponential back-off. Client errors (400, 401, 403, 404...) fail at once, since sending again can't help.
/// </summary>
internal sealed class DiscordWebhookSender
{
    /// <summary>Longest single wait between attempts; a longer rate limit fails the step instead.</summary>
    public static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(30);

    /// <summary>The shared production client (one connection pool for the whole plugin).</summary>
    private static readonly Lazy<HttpClient> SharedClient = new(CreateClient);

    private readonly HttpClient client;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    /// <summary>Initializes a new instance of the <see cref="DiscordWebhookSender"/> class.</summary>
    /// <param name="client">The client; <see langword="null"/> for the shared production client.</param>
    /// <param name="delay">Waits between attempts; <see langword="null"/> for <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    public DiscordWebhookSender(HttpClient? client = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.client = client ?? SharedClient.Value;
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>Sends <paramref name="payload"/> to the webhook.</summary>
    /// <param name="webhook">The validated webhook.</param>
    /// <param name="threadId">Optional thread id.</param>
    /// <param name="payload">The JSON body.</param>
    /// <param name="maxAttempts">Total attempts, at least 1.</param>
    /// <param name="timeout">Timeout of each attempt.</param>
    /// <param name="log">Writes a console line (level, message).</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The outcome.</returns>
    public async Task<DiscordSendResult> SendAsync(
        DiscordWebhookUrl webhook,
        string? threadId,
        JsonObject payload,
        int maxAttempts,
        TimeSpan timeout,
        Action<string, string> log,
        CancellationToken cancellationToken)
    {
        maxAttempts = Math.Max(1, maxAttempts);
        var body = payload.ToJsonString();
        var uri = webhook.ExecuteUri(threadId);
        var lastStatus = 0;
        string? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            TimeSpan? wait = null;
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                using var response = await this.client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token);
                var text = await response.Content.ReadAsStringAsync(cts.Token);
                lastStatus = (int)response.StatusCode;

                if (response.IsSuccessStatusCode)
                {
                    var (messageId, channelId) = ReadMessage(text);
                    return new DiscordSendResult(true, lastStatus, attempt, messageId, channelId, null);
                }

                lastError = DescribeError(response.StatusCode, text);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    wait = RetryAfter(response.Headers, text) ?? Backoff(attempt);
                    if (wait > MaxRetryWait)
                    {
                        return new DiscordSendResult(false, lastStatus, attempt, null, null, $"{lastError} Discord asked to wait {wait.Value.TotalSeconds:0.#}s, longer than the {MaxRetryWait.TotalSeconds:0}s this step waits.");
                    }
                }
                else if (IsTransient(response.StatusCode))
                {
                    wait = Backoff(attempt);
                }
                else
                {
                    return new DiscordSendResult(false, lastStatus, attempt, null, null, lastError);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lastStatus = 0;
                lastError = $"Discord did not answer within {timeout.TotalMilliseconds:0} ms.";
                wait = Backoff(attempt);
            }
            catch (HttpRequestException ex)
            {
                lastStatus = 0;
                lastError = $"Could not reach Discord: {Redact(ex.Message, webhook)}";
                wait = Backoff(attempt);
            }

            if (attempt < maxAttempts)
            {
                log("Warning", $"Discord attempt {attempt}/{maxAttempts} failed ({lastError}); retrying in {wait!.Value.TotalSeconds:0.#}s.");
                await this.delay(wait!.Value, cancellationToken);
            }
        }

        return new DiscordSendResult(false, lastStatus, maxAttempts, null, null, maxAttempts > 1 ? $"{lastError} (gave up after {maxAttempts} attempts)" : lastError);
    }

    /// <summary>Back-off before the next attempt: 1s, 2s, 4s... capped at 10s.</summary>
    /// <param name="attempt">The attempt that just failed (1-based).</param>
    /// <returns>The wait.</returns>
    internal static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Min(10, Math.Pow(2, attempt - 1)));

    /// <summary>Reads how long Discord wants us to wait from a 429 response.</summary>
    /// <param name="headers">Response headers.</param>
    /// <param name="body">Response body.</param>
    /// <returns>The wait, or <see langword="null"/> when Discord didn't say.</returns>
    internal static TimeSpan? RetryAfter(HttpResponseHeaders headers, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("retry_after", out var retry)
                && retry.TryGetDouble(out var seconds) && seconds >= 0)
            {
                return TimeSpan.FromSeconds(seconds);
            }
        }
        catch (JsonException)
        {
        }

        if (headers.RetryAfter?.Delta is { } delta)
        {
            return delta;
        }

        if (headers.TryGetValues("X-RateLimit-Reset-After", out var values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var resetAfter) && resetAfter >= 0)
        {
            return TimeSpan.FromSeconds(resetAfter);
        }

        return null;
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static (string? MessageId, string? ChannelId) ReadMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            return (
                root.TryGetProperty("id", out var id) ? id.ToString() : null,
                root.TryGetProperty("channel_id", out var channel) ? channel.ToString() : null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>Turns Discord's error JSON (<c>{"message": ..., "code": ..., "errors": ...}</c>) into one line.</summary>
    private static string DescribeError(HttpStatusCode status, string body)
    {
        var prefix = $"Discord answered HTTP {(int)status}";
        var hint = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.NotFound => " The webhook URL is wrong or the webhook was deleted.",
            HttpStatusCode.Forbidden => " The webhook may not post there (e.g. a thread it can't reach).",
            _ => string.Empty,
        };

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var message))
            {
                var code = root.TryGetProperty("code", out var c) ? $" (code {c})" : string.Empty;
                var details = root.TryGetProperty("errors", out var errors) ? $" {Truncate(errors.GetRawText(), 500)}" : string.Empty;
                return $"{prefix}: {message.GetString()}{code}.{details}{hint}";
            }
        }
        catch (JsonException)
        {
        }

        return $"{prefix}.{hint}";
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static string Redact(string message, DiscordWebhookUrl webhook) =>
        message.Replace(webhook.Token, "***", StringComparison.Ordinal);

    /// <summary>
    /// The production client. Discord's hosts are the only targets (see <see cref="DiscordWebhookUrl"/>), redirects
    /// are off, and as defence in depth the connection is refused if the name resolves to a loopback, private or
    /// link-local address (e.g. a tampered DNS or hosts file).
    /// </summary>
    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = ConnectAsync,
        };

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"WorkflowEngineDiscordPlugin/{typeof(DiscordWebhookSender).Assembly.GetName().Version?.ToString(3) ?? "1.0"}");
        return client;
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        if (!DiscordWebhookUrl.AllowedHosts.Contains(host))
        {
            throw new HttpRequestException($"Connection to '{host}' refused: not a Discord host.");
        }

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0 || addresses.Any(IsInternal))
        {
            throw new HttpRequestException($"Connection to '{host}' refused: it resolves to an internal address.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Whether an address is loopback, private, link-local, CGNAT, unspecified or multicast.</summary>
    /// <param name="address">The address.</param>
    /// <returns><see langword="true"/> for non-public addresses.</returns>
    internal static bool IsInternal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168);
        }

        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal;
    }
}
