using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeDiscordPlugin;

/// <summary>
/// The already template-resolved values of one "send message" element, turned into Discord's
/// <c>execute webhook</c> JSON body by <see cref="TryBuildPayload"/>, which also enforces Discord's limits so a
/// bad message fails with a clear error instead of a bare HTTP 400.
/// </summary>
internal sealed record DiscordMessage
{
    /// <summary>Discord's limit for <c>content</c>.</summary>
    public const int MaxContentLength = 2000;

    /// <summary>Discord's limit for the webhook name override.</summary>
    public const int MaxUsernameLength = 80;

    /// <summary>Discord's limit on embeds per message.</summary>
    public const int MaxEmbeds = 10;

    /// <summary>Discord's limit on the combined text of all embeds.</summary>
    public const int MaxEmbedTotalChars = 6000;

    /// <summary>Mention handling choices, as shown in the editor.</summary>
    public static readonly IReadOnlyList<string> MentionOptions = ["none", "users", "users and roles", "all"];

    /// <summary>Gets the message text.</summary>
    public string? Content { get; init; }

    /// <summary>Gets the name to post as, overriding the webhook's name.</summary>
    public string? Username { get; init; }

    /// <summary>Gets the avatar image URL to post with, overriding the webhook's avatar.</summary>
    public string? AvatarUrl { get; init; }

    /// <summary>Gets a forum/media channel thread name: posting creates a new post with this title.</summary>
    public string? ThreadName { get; init; }

    /// <summary>Gets which mentions in the text may ping (one of <see cref="MentionOptions"/>).</summary>
    public string? Mentions { get; init; }

    /// <summary>Gets a value indicating whether the message is read aloud (text-to-speech).</summary>
    public bool Tts { get; init; }

    /// <summary>Gets the embeds: everything from the JSON field followed by the one from the simple fields.</summary>
    public IReadOnlyList<JsonObject> Embeds { get; init; } = [];

    /// <summary>Builds and validates the JSON body.</summary>
    /// <param name="payload">The body when valid.</param>
    /// <param name="error">Why it is invalid.</param>
    /// <returns><see langword="true"/> when the message can be sent.</returns>
    public bool TryBuildPayload(out JsonObject payload, out string? error)
    {
        payload = [];
        error = null;

        var content = this.Content?.Trim();
        if (string.IsNullOrEmpty(content) && this.Embeds.Count == 0)
        {
            error = "Nothing to send: set Content or an embed.";
            return false;
        }

        if (content is { Length: > MaxContentLength })
        {
            error = $"Content is {content.Length} characters; Discord allows at most {MaxContentLength}.";
            return false;
        }

        if (!string.IsNullOrEmpty(content))
        {
            payload["content"] = content;
        }

        var username = this.Username?.Trim();
        if (!string.IsNullOrEmpty(username))
        {
            if (username.Length > MaxUsernameLength)
            {
                error = $"Username is {username.Length} characters; Discord allows at most {MaxUsernameLength}.";
                return false;
            }

            if (username.Contains("discord", StringComparison.OrdinalIgnoreCase) || username.Contains("clyde", StringComparison.OrdinalIgnoreCase))
            {
                error = "Username must not contain \"discord\" or \"clyde\" (Discord refuses such webhook names).";
                return false;
            }

            payload["username"] = username;
        }

        var avatar = this.AvatarUrl?.Trim();
        if (!string.IsNullOrEmpty(avatar))
        {
            if (!IsHttpUrl(avatar))
            {
                error = "Avatar URL must be an absolute http(s) URL.";
                return false;
            }

            payload["avatar_url"] = avatar;
        }

        var threadName = this.ThreadName?.Trim();
        if (!string.IsNullOrEmpty(threadName))
        {
            if (threadName.Length > 100)
            {
                error = "Thread name may be at most 100 characters.";
                return false;
            }

            payload["thread_name"] = threadName;
        }

        if (this.Tts)
        {
            payload["tts"] = true;
        }

        if (this.Embeds.Count > MaxEmbeds)
        {
            error = $"{this.Embeds.Count} embeds; Discord allows at most {MaxEmbeds} per message.";
            return false;
        }

        if (this.Embeds.Count > 0)
        {
            var total = 0;
            for (var i = 0; i < this.Embeds.Count; i++)
            {
                if (ValidateEmbed(this.Embeds[i], i + 1, ref total) is { } embedError)
                {
                    error = embedError;
                    return false;
                }
            }

            if (total > MaxEmbedTotalChars)
            {
                error = $"The embeds hold {total} characters of text; Discord allows at most {MaxEmbedTotalChars} in total.";
                return false;
            }

            payload["embeds"] = new JsonArray([.. this.Embeds.Select(e => (JsonNode)e.DeepClone())]);
        }

        payload["allowed_mentions"] = (this.Mentions?.Trim().ToLowerInvariant()) switch
        {
            "all" => new JsonObject { ["parse"] = new JsonArray("users", "roles", "everyone") },
            "users and roles" => new JsonObject { ["parse"] = new JsonArray("users", "roles") },
            "users" => new JsonObject { ["parse"] = new JsonArray("users") },
            _ => new JsonObject { ["parse"] = new JsonArray() },
        };

        return true;
    }

    /// <summary>
    /// Parses the "Embeds (JSON)" field: one embed object or an array of them. Placeholders inside JSON strings
    /// are resolved after parsing, so a value containing quotes can't break the JSON; a string that is exactly
    /// one placeholder resolving to a number or boolean becomes that number or boolean (e.g. <c>"color": "{{variables.color}}"</c>).
    /// If the raw text isn't valid JSON (e.g. a placeholder used unquoted), it is resolved as text first and then parsed.
    /// </summary>
    /// <param name="json">The raw field value.</param>
    /// <param name="resolve">Resolves a whole string's placeholders.</param>
    /// <param name="resolveSingle">Resolves a single placeholder expression to its raw value.</param>
    /// <param name="embeds">The embeds.</param>
    /// <param name="error">Why the JSON is invalid.</param>
    /// <returns><see langword="true"/> on success.</returns>
    public static bool TryParseEmbeds(
        string? json,
        Func<string, string> resolve,
        Func<string, object?> resolveSingle,
        out List<JsonObject> embeds,
        out string? error)
    {
        embeds = [];
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return true;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
            ResolveStrings(root, resolve, resolveSingle);
        }
        catch (JsonException)
        {
            try
            {
                root = JsonNode.Parse(resolve(json));
            }
            catch (JsonException ex)
            {
                error = $"Embeds (JSON) is not valid JSON: {ex.Message}";
                return false;
            }
        }

        switch (root)
        {
            case JsonObject single:
                embeds.Add(single);
                return true;
            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is not JsonObject embed)
                    {
                        error = "Embeds (JSON) must be an embed object or an array of embed objects.";
                        return false;
                    }

                    embeds.Add((JsonObject)embed.DeepClone());
                }

                return true;
            case null:
                return true;
            default:
                error = "Embeds (JSON) must be an embed object or an array of embed objects.";
                return false;
        }
    }

    /// <summary>Builds an embed from the simple fields, or <see langword="null"/> when they're all empty.</summary>
    /// <param name="title">Title.</param>
    /// <param name="description">Description.</param>
    /// <param name="url">Link of the title.</param>
    /// <param name="color">Colour: <c>#5865F2</c>, <c>0x5865F2</c>, <c>5865F2</c> or a decimal number.</param>
    /// <param name="imageUrl">Large image.</param>
    /// <param name="footer">Footer text.</param>
    /// <param name="embed">The embed, or <see langword="null"/>.</param>
    /// <param name="error">Why a value is invalid.</param>
    /// <returns><see langword="true"/> on success.</returns>
    public static bool TryBuildSimpleEmbed(
        string? title,
        string? description,
        string? url,
        string? color,
        string? imageUrl,
        string? footer,
        out JsonObject? embed,
        out string? error)
    {
        embed = null;
        error = null;
        title = title?.Trim();
        description = description?.Trim();
        footer = footer?.Trim();
        url = url?.Trim();
        imageUrl = imageUrl?.Trim();
        if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(description) && string.IsNullOrEmpty(imageUrl) && string.IsNullOrEmpty(footer))
        {
            return true;
        }

        var result = new JsonObject();
        if (!string.IsNullOrEmpty(title))
        {
            result["title"] = title;
        }

        if (!string.IsNullOrEmpty(description))
        {
            result["description"] = description;
        }

        if (!string.IsNullOrEmpty(url))
        {
            if (!IsHttpUrl(url))
            {
                error = "Embed URL must be an absolute http(s) URL.";
                return false;
            }

            result["url"] = url;
        }

        if (!string.IsNullOrWhiteSpace(color))
        {
            if (!TryParseColor(color, out var rgb))
            {
                error = $"Embed colour '{color.Trim()}' is not a colour; use e.g. #5865F2.";
                return false;
            }

            result["color"] = rgb;
        }

        if (!string.IsNullOrEmpty(imageUrl))
        {
            if (!IsHttpUrl(imageUrl))
            {
                error = "Embed image URL must be an absolute http(s) URL.";
                return false;
            }

            result["image"] = new JsonObject { ["url"] = imageUrl };
        }

        if (!string.IsNullOrEmpty(footer))
        {
            result["footer"] = new JsonObject { ["text"] = footer };
        }

        embed = result;
        return true;
    }

    /// <summary>Parses a colour as Discord's 24-bit integer.</summary>
    /// <param name="value">The colour text.</param>
    /// <param name="rgb">The colour.</param>
    /// <returns><see langword="true"/> on success.</returns>
    public static bool TryParseColor(string value, out int rgb)
    {
        var text = value.Trim();
        var isHex = false;
        if (text.StartsWith('#'))
        {
            text = text[1..];
            isHex = true;
        }
        else if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
            isHex = true;
        }
        else if (text.Length == 6 && text.Any(char.IsAsciiLetter))
        {
            isHex = true;
        }

        var ok = isHex
            ? int.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb)
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out rgb);
        return ok && rgb is >= 0 and <= 0xFFFFFF;
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>Resolves placeholders in every string inside <paramref name="node"/>, in place.</summary>
    private static void ResolveStrings(JsonNode? node, Func<string, string> resolve, Func<string, object?> resolveSingle)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (obj[key] is JsonValue leaf)
                    {
                        if (ResolveLeaf(leaf, resolve, resolveSingle) is { } replacement)
                        {
                            obj[key] = replacement;
                        }
                    }
                    else
                    {
                        ResolveStrings(obj[key], resolve, resolveSingle);
                    }
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue leaf)
                    {
                        if (ResolveLeaf(leaf, resolve, resolveSingle) is { } replacement)
                        {
                            array[i] = replacement;
                        }
                    }
                    else
                    {
                        ResolveStrings(array[i], resolve, resolveSingle);
                    }
                }

                break;
        }
    }

    /// <summary>Returns the resolved replacement for a string leaf with placeholders, or <see langword="null"/> to keep it.</summary>
    private static JsonNode? ResolveLeaf(JsonValue value, Func<string, string> resolve, Func<string, object?> resolveSingle)
    {
        if (!value.TryGetValue<string>(out var text) || !text.Contains("{{", StringComparison.Ordinal))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith("{{", StringComparison.Ordinal) && trimmed.EndsWith("}}", StringComparison.Ordinal)
            && trimmed.IndexOf("{{", 2, StringComparison.Ordinal) < 0)
        {
            switch (resolveSingle(trimmed[2..^2].Trim()))
            {
                case var number when number is int or long or short or byte or double or float or decimal:
                    return JsonValue.Create(Convert.ToDecimal(number, CultureInfo.InvariantCulture));
                case bool b:
                    return JsonValue.Create(b);
                case JsonElement { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } element:
                    return JsonNode.Parse(element.GetRawText());
            }
        }

        return JsonValue.Create(resolve(text));
    }

    private static string? ValidateEmbed(JsonObject embed, int number, ref int total)
    {
        string? Check(string? text, int max, string what)
        {
            if (text is null)
            {
                return null;
            }

            return text.Length > max ? $"Embed {number}: {what} is {text.Length} characters; Discord allows at most {max}." : null;
        }

        var title = Text(embed["title"]);
        var description = Text(embed["description"]);
        var footer = Text((embed["footer"] as JsonObject)?["text"]);
        var author = Text((embed["author"] as JsonObject)?["name"]);
        total += (title?.Length ?? 0) + (description?.Length ?? 0) + (footer?.Length ?? 0) + (author?.Length ?? 0);

        var problem = Check(title, 256, "the title")
            ?? Check(description, 4096, "the description")
            ?? Check(footer, 2048, "the footer")
            ?? Check(author, 256, "the author name");
        if (problem is not null)
        {
            return problem;
        }

        if (embed["fields"] is JsonArray fields)
        {
            if (fields.Count > 25)
            {
                return $"Embed {number} has {fields.Count} fields; Discord allows at most 25.";
            }

            foreach (var field in fields.OfType<JsonObject>())
            {
                var name = Text(field["name"]);
                var value = Text(field["value"]);
                total += (name?.Length ?? 0) + (value?.Length ?? 0);
                problem = Check(name, 256, "a field name") ?? Check(value, 1024, "a field value");
                if (problem is not null)
                {
                    return problem;
                }
            }
        }

        return null;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
