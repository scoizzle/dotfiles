# notify-bot

A tiny [Model Context Protocol](https://modelcontextprotocol.io) (MCP) server
that lets a coding agent wake a Grok Bot assistant when work finishes, gets
blocked, fails, or makes progress. It is one C# file, run by the .NET SDK as a file-based
app, and speaks MCP over standard input and output (stdio).

The tool posts a small JSON (JavaScript Object Notation) body to the bot's
authenticated webhook and reports the HTTP (Hypertext Transfer Protocol) status
back to the agent. It is the replacement for the removed `notify-bot` shell
helper.

## Requirements

- .NET 11 **stable** SDK (software development kit). The file targets `net11.0`
  and uses file-based app directives, so .NET 10 will not build it and a
  preview or release candidate is not needed.

Check, and if needed install a user-local stable SDK:

```sh
dotnet --list-sdks                 # want 11.0.x stable, no preview or RC
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0 --quality ga --install-dir "$HOME/.dotnet"
```

`global.json` next to the file pins SDK `11.0.101` with
`"rollForward": "latestFeature"` and `"allowPrerelease": false`, so a newer
11.0.x feature band may serve the build but a preview or release candidate
never will.

The first run restores the two NuGet packages and can take a few seconds. Build
output is kept off stdout so it cannot corrupt the MCP stream.

## Configuration

Everything comes from the environment of the process that starts the server.
Nothing is read from files, and the Authorization value is never logged or
returned.

| Variable | Required | Meaning |
| --- | --- | --- |
| `GROKBOT_WEBHOOK_URL` | yes | Absolute `http(s)` URL of the Grok Bot webhook routine. |
| `GROKBOT_WEBHOOK_AUTH` | yes | The whole `Authorization` header value, for example `Bearer <token>`. |

For more than one bot, append an uppercase name to both variables, for example
`GROKBOT_WEBHOOK_URL_CI` and `GROKBOT_WEBHOOK_AUTH_CI`, and pass `bot: "ci"`.
The unnamed pair is the default.

If a variable is missing, the server still starts; the tool returns a clear
error naming the missing variable.

## Tool

`notify_bot`

| Parameter | Type | Required | Meaning |
| --- | --- | --- | --- |
| `status` | one of `done`, `blocked`, `failed`, `progress` | yes | Outcome to report. |
| `summary` | string | yes | One or two sentences on what happened or what is needed. |
| `link` | string | no | URL (Uniform Resource Locator) with detail, such as the pull request. |
| `source` | string | no | Source label, such as the repository or thread name. |
| `bot` | string | no | Named bot suffix: reads `GROKBOT_WEBHOOK_URL_<NAME>` and `GROKBOT_WEBHOOK_AUTH_<NAME>`. |

The request body looks like:

```json
{"status":"done","summary":"Opened the pull request","link":"https://github.com/...","source":"scoizzle/dotfiles"}
```

A successful call returns text such as `notify_bot sent (done): HTTP 200 OK.`
A non-success response returns the status and the first part of the body. The
timeout is 10 seconds and a network error is retried once. The tool never throws
into the MCP host.

## Register it

Replace `/Users/you/dotfiles` with the real checkout path, and the URL and
Authorization with real values. Keep secrets out of git.

### T3 Code

Add the server in T3 Code's settings, or ask the agent to register it (the
agent calls `t3_mcp_server_update`). The entry it takes:

```json
{
  "name": "notify-bot",
  "server": {
    "command": "dotnet",
    "args": ["run", "/Users/you/dotfiles/tools/notify-bot/notify-bot.cs"],
    "env": {
      "GROKBOT_WEBHOOK_URL": "https://grok.example/webhook",
      "GROKBOT_WEBHOOK_AUTH": "Bearer replace-me"
    }
  }
}
```

### OpenCode

Merge this into `opencode.json`:

```json
{
  "mcp": {
    "notify-bot": {
      "type": "local",
      "command": ["dotnet", "run", "/Users/you/dotfiles/tools/notify-bot/notify-bot.cs"],
      "environment": {
        "GROKBOT_WEBHOOK_URL": "https://grok.example/webhook",
        "GROKBOT_WEBHOOK_AUTH": "Bearer replace-me"
      },
      "enabled": true
    }
  }
}
```

### Claude Code

```sh
claude mcp add notify-bot \
  --env GROKBOT_WEBHOOK_URL=https://grok.example/webhook \
  --env GROKBOT_WEBHOOK_AUTH='Bearer replace-me' \
  -- dotnet run /Users/you/dotfiles/tools/notify-bot/notify-bot.cs
```

## Try it by hand

Point the variables at a throwaway local listener, then run the server with
`dotnet run /Users/you/dotfiles/tools/notify-bot/notify-bot.cs` and speak MCP
over stdio. The MCP Inspector (`npx @modelcontextprotocol/inspector`) works too.
Do not point it at the real webhook while testing.
