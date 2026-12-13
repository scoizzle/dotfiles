# notify-bot

A tiny [Model Context Protocol](https://modelcontextprotocol.io) (MCP) server
that lets a coding agent wake a Grok Bot assistant when work finishes, gets
blocked, fails, or makes progress. It is one C# file, run by the .NET SDK as a
file-based app, and speaks MCP over standard input and output (stdio).

The `notify_bot` tool posts a small JSON (JavaScript Object Notation) body to
the bot's authenticated webhook and reports the HTTP (Hypertext Transfer
Protocol) status back to the agent. The same file also has a few commands for
storing the webhook credentials securely. It replaces the removed `notify-bot`
shell helper.

## Requirements

- .NET 11 **stable** SDK (software development kit). The file targets `net11.0`
  and uses file-based app directives, so .NET 10 will not build it and a
  preview or release candidate is not needed.

Check, and if needed install a user-local stable SDK:

macOS, Linux, and Windows Subsystem for Linux 2 (WSL2):

```sh
dotnet --list-sdks                 # want 11.0.x stable, no preview or RC
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0 --quality ga --install-dir "$HOME/.dotnet"
```

Windows (PowerShell):

```powershell
dotnet --list-sdks                 # want 11.0.x stable, no preview or RC
Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile dotnet-install.ps1
./dotnet-install.ps1 -Channel 11.0 -Quality GA
```

The user-local installer only changes `PATH` for its own process, so add
`$HOME/.dotnet` to `PATH` in your shell profile on macOS and Linux (Windows
normally puts `dotnet` on the machine path already).

`global.json` next to the file pins SDK `11.0.101` with
`"rollForward": "latestFeature"` and `"allowPrerelease": false`, so a newer
11.0.x feature band may serve the build but a preview or release candidate
never will.

## Where the credentials come from

The default bot name is `jarvis`; `--bot <name>` or the tool's `bot` parameter
selects another one. For each bot, the lookup order is:

1. Environment variables. The default bot uses `GROKBOT_WEBHOOK_URL` and
   `GROKBOT_WEBHOOK_AUTH`; a named bot uses the uppercase suffix, with dashes
   and dots turned into underscores (bot `ci-east` reads
   `GROKBOT_WEBHOOK_URL_CI_EAST` and `GROKBOT_WEBHOOK_AUTH_CI_EAST`). This is
   the override for CI and one-off runs.
2. macOS: a Keychain generic password with service `grokbot-webhook` and
   account `<bot>`, holding a JSON object with `url` and `auth` fields.
3. Windows: a Windows Credential Manager generic credential with target
   `grokbot-webhook:<bot>`, holding the same JSON.
4. Linux and WSL2: a file at
   `${XDG_CONFIG_HOME:-$HOME/.config}/grokbot/<bot>.json` with the same JSON
   shape. The file must have mode `0600`; a group- or world-readable file is
   refused with a clear error instead of being used.

The Authorization header value is never logged, printed, or put in a command
line. If no source has credentials, the server still starts and the tool returns
a clear error telling you to run `set-key`.

## Tool

`notify_bot`

| Parameter | Type | Required | Meaning |
| --- | --- | --- | --- |
| `status` | one of `done`, `blocked`, `failed`, `progress` | yes | Outcome to report. |
| `summary` | string | yes | One or two sentences on what happened or what is needed. |
| `link` | string | no | URL (Uniform Resource Locator) with detail, such as the pull request. |
| `source` | string | no | Source label, such as the repository or thread name. |
| `bot` | string | no | Bot name; default `jarvis`. |

The request body looks like:

```json
{"status":"done","summary":"Opened the pull request","link":"https://github.com/...","source":"scoizzle/dotfiles"}
```

A successful call returns text such as `notify_bot sent (done): HTTP 200 OK.`
A non-success response returns the status and the first part of the body. The
timeout is 10 seconds and a network error is retried once. The tool never throws
into the MCP host.

## Storing credentials on a machine

Run these from a shell; the secret prompts do not echo:

```sh
# Ask for the webhook URL and Authorization value, then store them.
dotnet run /Users/you/dotfiles/tools/notify-bot/notify-bot.cs -- set-key

# Same, for a named bot.
dotnet run /Users/you/dotfiles/tools/notify-bot/notify-bot.cs -- set-key --bot ci-east

# Show where the credentials were found, without printing them.
dotnet run /Users/you/dotfiles/tools/notify-bot/notify-bot.cs -- show-config

# Remove the stored credentials (environment variables are untouched).
dotnet run /Users/you/dotfiles/tools/notify-bot/notify-bot.cs -- clear-key
```

The same commands work in PowerShell on Windows:

```powershell
dotnet run C:\Users\you\dotfiles\tools\notify-bot\notify-bot.cs -- set-key
dotnet run C:\Users\you\dotfiles\tools\notify-bot\notify-bot.cs -- show-config
dotnet run C:\Users\you\dotfiles\tools\notify-bot\notify-bot.cs -- clear-key
```

On macOS, `set-key` writes the Keychain item with `/usr/bin/security`, passing
the JSON through standard input so it stays out of process lists and shell
history. On Windows it writes a Credential Manager generic credential through
`advapi32.dll`. On Linux and WSL2 it writes the `0600` file under the config
directory. Set `GROKBOT_FORCE_FILE=1` to use the file store on macOS or Windows
too; that is mainly for testing.

### Setting up a machine

1. Open the Grok Bot routine's sidebar and copy the Webhook URL and the full
   Authorization header value.
2. Run `set-key` on that machine and paste both values at the hidden prompts.
3. Run `show-config` and confirm it reports the expected source, for example
   `macOS Keychain`, `Windows Credential Manager`, or the `0600` file path,
   without showing the values.

If you point `XDG_CONFIG_HOME` inside a git checkout, add `grokbot/` to that
repository's `.gitignore` so the credential file cannot be committed.

## Register it

These snippets carry no secrets and no environment values, because the client
configuration may live in this dotfiles repository. Credentials come from the
Keychain, Windows Credential Manager, or the `0600` file, or from environment
variables exported in the shell that starts the client.

Replace `/Users/you/dotfiles` (or `C:\Users\you\dotfiles`) with the real
checkout path.

### T3 Code

Add the server in T3 Code's settings, or ask the agent to register it (the
agent calls `t3_mcp_server_update`). The entry it takes:

```json
{
  "name": "notify-bot",
  "server": {
    "command": "dotnet",
    "args": ["run", "/Users/you/dotfiles/tools/notify-bot/notify-bot.cs"]
  }
}
```

On Windows, the same entry with a Windows path:

```json
{
  "name": "notify-bot",
  "server": {
    "command": "dotnet",
    "args": ["run", "C:\\Users\\you\\dotfiles\\tools\\notify-bot\\notify-bot.cs"]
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
      "enabled": true
    }
  }
}
```

On Windows, the same block with a Windows path:

```json
{
  "mcp": {
    "notify-bot": {
      "type": "local",
      "command": ["dotnet", "run", "C:\\Users\\you\\dotfiles\\tools\\notify-bot\\notify-bot.cs"],
      "enabled": true
    }
  }
}
```

### Claude Code

macOS, Linux, and WSL2:

```sh
claude mcp add notify-bot -- dotnet run /Users/you/dotfiles/tools/notify-bot/notify-bot.cs
```

Windows (PowerShell):

```powershell
claude mcp add notify-bot -- dotnet run C:\Users\you\dotfiles\tools\notify-bot\notify-bot.cs
```

## Try it by hand

Point the credentials at a throwaway local listener, for example with
`GROKBOT_WEBHOOK_URL` and `GROKBOT_WEBHOOK_AUTH` in the environment, then run
the server with `dotnet run /Users/you/dotfiles/tools/notify-bot/notify-bot.cs`
and speak MCP over stdio. The MCP Inspector
(`npx @modelcontextprotocol/inspector`) works too. Use fake values; do not point
a test at the real webhook.
