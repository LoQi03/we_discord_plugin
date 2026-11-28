# Discord plugin for WorkflowEngine

Adds a **Discord Message** element (`discord-send-message`) to WorkflowEngine: it posts a message to a Discord
channel through a [channel webhook](https://support.discord.com/hc/en-us/articles/228383668), with optional
username and avatar override, embeds, thread/forum support and retries.

| | |
| --- | --- |
| Plugin id | `discord` |
| Element types | `discord-send-message` |
| Plugin SDK | `WorkflowEngine.Abstraction` 1.1.0 (works on hosts with SDK 1.1.0 or newer) |

## Use it in a workflow

1. In Discord: *Channel settings > Integrations > Webhooks > New Webhook*, then **Copy Webhook URL**.
2. In WorkflowEngine: *Tenant settings > Environment variables*, add `DiscordWebhookUrl` with that URL and mark it
   **secret**. The URL contains the webhook's token: anyone who has it can post to the channel.
3. Enable the plugin for the tenant (*Tenant settings > Plugins*), drop **Discord Message** onto the canvas. The
   *Webhook URL* field already says `{{env.DiscordWebhookUrl}}`.

Every text field accepts the usual placeholders: `{{variables.x}}`, `{{inputs.x}}` / `{{prev.x}}`,
`{{nodes.<id>.x}}`, `{{env.Name}}`, `{{properties.Name}}`.

| Field | Meaning |
| --- | --- |
| Webhook URL | `https://discord.com/api/webhooks/<id>/<token>` (also `discordapp.com`, `ptb.`/`canary.`). Anything else is refused. |
| Content | Message text, up to 2000 characters. Markdown works. |
| Username / Avatar URL | Override the webhook's name and picture for this message. Discord refuses names containing "discord" or "clyde". |
| Embed Title / Description / Link URL / Color / Image URL / Footer | A simple embed. It is sent when title, description, image or footer is set. Color: `#5865F2`, `0x5865F2` or a decimal number. |
| Embeds (JSON, advanced) | One [embed object](https://discord.com/developers/docs/resources/message#embed-object) or an array of them (fields, author, thumbnail...). Placeholders inside JSON strings are filled in after parsing, so quotes in the data can't break the JSON; `"color": "{{variables.color}}"` becomes a number if the variable is one. Sent before the simple embed. |
| Allowed Mentions | `none` (default): `@everyone`, role and user mentions in the text don't ping anyone; `users`; `users and roles`; `all`. Keep `none` when the text comes from outside data. |
| Thread ID | Post into an existing thread of the channel. |
| New Forum Post Title | For a forum/media channel webhook: creates a new post with this title. |
| Text-to-Speech | Read the message aloud. |
| Max Attempts | Total tries (1-10, default 3), see below. |
| Timeout per Attempt (ms) | Default 15000. |

Outputs: `messageId`, `channelId`, `statusCode` (0 if Discord couldn't be reached), `attempts`.

A message needs Content or at least one embed. Discord's limits (2000 characters of content, 10 embeds, 6000
characters of embed text, 256-character titles, 4096-character descriptions, 25 fields...) are checked before
sending, so the step fails with a clear message instead of a bare HTTP 400.

### Errors and retries

- **429 rate limited**: waits as long as Discord says (`retry_after`) and tries again; a wait longer than 30 s fails
  the step instead of blocking the run.
- **500/502/503/504 and network errors/timeouts**: tries again after 1 s, 2 s, 4 s... (at most 10 s).
  Discord may very rarely have posted the message before failing, so a retry can post it twice; set
  *Max Attempts* to 1 if a duplicate is worse than a missed message.
- **Other 4xx** (wrong or deleted webhook, invalid embed, no access to the thread): fails at once with Discord's
  error message and code.

The engine's own per-element `maxRetries` still applies on top of this.

### Security

- Requests only go to Discord's hosts over HTTPS, to the `/api/webhooks/<id>/<token>` route. The request URL is
  rebuilt from the parsed id and token, so nothing else from the field (port, user info, query) is sent.
  Redirects are not followed, and the connection is refused if the Discord host name resolves to a loopback,
  private or link-local address.
- The webhook token never appears in the run console or in error messages (it is shown as `***`).
- Mentions are off by default, so data flowing into the message can't ping `@everyone`.

## Build

Needs the .NET 10 SDK and read access to the `WorkflowEngine.Abstraction` package on GitHub Packages (see
`nuget.config`):

```bash
export GITHUB_USER=<your GitHub username>
export GITHUB_TOKEN=<PAT (classic) with read:packages>

dotnet test WeDiscordPlugin.slnx
dotnet publish src/WeDiscordPlugin -c Release -o out/discord
```

`out/discord` is the complete plugin folder (`plugin.json`, `WeDiscordPlugin.dll`, `icon.svg`). Copy it to the
host's `plugins/` folder and restart, or pack it:

```bash
dotnet wfe-plugin pack out/discord -o artifacts --readme README.md --changelog CHANGELOG.md   # artifacts/discord.1.0.0.wfplugin
dotnet wfe-plugin verify artifacts/discord.1.0.0.wfplugin
```

The `.wfplugin` can be uploaded on the WorkflowEngine **Plugins** page (with `AllowUnsignedUploads`) or pushed to
a plugin server.

## Release

`.github/workflows/plugin.yml` builds, tests, packs and verifies on every push and pull request, and uploads the
`.wfplugin` as a build artifact. To publish:

1. Bump `<Version>` in `src/WeDiscordPlugin/WeDiscordPlugin.csproj` and add a `CHANGELOG.md` entry.
2. Tag the merged commit: `git tag v1.0.1 && git push origin v1.0.1`.

Repository settings it needs (*Settings > Secrets and variables > Actions*):

| Name | Kind | Value |
| --- | --- | --- |
| `WFE_TOKEN` | secret | PAT (classic) with `read:packages` and `repo`: restores the SDK and builds the `wfe-plugin` tool from `LoQi03/workflow-engine` (the tool is not on a package feed yet). |
| `WFE_PLUGIN_API_KEY` | secret | Publisher key (`wfp_...`) from the plugin server, with a scope that covers `discord`. |
| `WFE_PLUGIN_SOURCE` | variable | Plugin server URL, e.g. `https://plugins.example.com`. |

Published versions are immutable: pushing an existing version fails with 409.

## License

MIT
