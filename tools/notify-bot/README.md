# notify-bot

A tiny [Model Context Protocol](https://modelcontextprotocol.io) (MCP) server
that lets a coding agent wake a Grok Bot assistant when work finishes, gets
blocked, fails, or makes progress. It is one C# file, built into a native binary,
and speaks MCP over standard input and output (stdio).

The `notify_bot` tool posts a small JSON (JavaScript Object Notation) body to
the bot's authenticated webhook and reports the HTTP (Hypertext Transfer
Protocol) status back to the agent. The same binary has a few commands for
storing the webhook credentials securely. It replaces the removed `notify-bot`
shell helper.

## Install the binary

Clients launch the published binary, not `dotnet run`. That avoids the caller's
project, `global.json`, concurrent builds, and build output touching the MCP
stream.

The build needs the .NET 11 **stable** SDK (software development kit). It
publishes native AOT (ahead-of-time compilation) when the platform's C
toolchain is present, and falls back to a self-contained single file when it is
not; the scripts say which one they built. Either binary runs without .NET on
the client's path.

The scripts build into a temporary directory and move the binary into place
only after a successful publish, so a failed build or fallback leaves the
previously installed binary untouched.

macOS, Linux, and Windows Subsystem for Linux 2 (WSL2):

```sh
cd ~/dotfiles/tools/notify-bot
./install.sh                      # publishes for this machine's runtime
# or: ./install.sh linux-x64
# or: NOTIFY_BOT_OUT="$HOME/bin" ./install.sh
```

This writes `~/.local/bin/notify-bot`. Windows (PowerShell):

```powershell
cd $HOME\dotfiles\tools\notify-bot
.\install.ps1
```

This writes `%LOCALAPPDATA%\notify-bot\notify-bot.exe`.

Only install a stable SDK, and only when building. Check, and if needed install
a user-local one:

macOS, Linux, and WSL2:

```sh
dotnet --list-sdks                 # want 11.0.x stable, no preview or RC
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0 --quality ga --install-dir "$HOME/.dotnet"
export PATH="$HOME/.dotnet:$PATH"  # the installer only changes its own process
```

Windows (PowerShell):

```powershell
dotnet --list-sdks                 # want 11.0.x stable, no preview or RC
Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile dotnet-install.ps1
./dotnet-install.ps1 -Channel 11.0 -Quality GA
```

`global.json` next to the file pins SDK `11.0.101` with
`"rollForward": "latestFeature"` and `"allowPrerelease": false` for development
runs. It does not affect the published binary.

For development only, run `dotnet run --file notify-bot.cs` with
`tools/notify-bot` as the working directory, so its `global.json` applies. Do
not register that command with an MCP client.

## Where the credentials come from

The default bot name is `jarvis`; `--bot <name>` or the tool's `bot` parameter
selects another one. For each bot, the lookup order is:

1. Environment variables. The default bot uses `GROKBOT_WEBHOOK_URL` and
   `GROKBOT_WEBHOOK_AUTH`; a named bot uses the uppercase suffix, with dashes
   and dots turned into underscores (bot `ci-east` reads
   `GROKBOT_WEBHOOK_URL_CI_EAST` and `GROKBOT_WEBHOOK_AUTH_CI_EAST`). This is
   the override for CI and one-off runs.
2. macOS, Linux, and WSL2: a file at
   `${XDG_CONFIG_HOME:-$HOME/.config}/grokbot/<bot>.json` holding a JSON object
   with `url` and `auth` fields. The directory is `0700` and the file must be
   `0600`; a group- or world-accessible directory or file is refused with a
   clear error instead of being used.
3. Windows: a Windows Credential Manager generic credential with target
   `grokbot-webhook:<bot>`, holding the same JSON.

macOS and Linux share the file store on purpose: it never prompts, works
headless over a terminal or automation, and behaves the same on both systems.
The protection is file permissions only. Another process running as the same
user can read the file.

An earlier build of this pull request stored the credential in the macOS
Keychain. That item is no longer read by any command, including `clear-key`.
If one is present on a machine, remove it by hand:

```sh
security delete-generic-password -s grokbot-webhook -a <bot>
```

The service is `grokbot-webhook` and the account is the bot name, so `<bot>` is
`jarvis` for the default bot.

The Authorization header value is never logged, printed, or put in a command
line. Surrounding whitespace is trimmed and an embedded CR or LF is rejected.
A value with no whitespace is treated as a bare key and sent as
`Bearer <value>`; a value that already contains whitespace, such as
`Bearer <key>`, is sent unchanged. Any whitespace separates the scheme, so a
tab works too, and extra spaces are left as entered. A value that is only the
word `Bearer` (in any case, with or without trailing whitespace) has no key and
is rejected when it is stored and when it is read. The same rules apply to
every source: environment variables, the `0600` file, and Windows Credential
Manager. If no source has credentials, the server still starts and the tool
returns a clear error telling you to run `set-key`. An error response body is
redacted: both the value as stored and the key after the scheme are masked,
whatever their length.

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
A non-success response returns the status and a short, redacted part of the
body. Redirects are not followed. Plain `http://` is accepted only for loopback
hosts (`localhost`, `127.0.0.0/8`, `::1`); anything else must use `https://`.
The timeout is 10 seconds and a network error is retried once. The tool never
throws into the MCP host.

## Storing credentials on a machine

Run these from a shell; the secret prompts do not echo:

```sh
# Ask for the webhook URL and Authorization value, then store them. The
# Authorization prompt accepts the key alone or the full "Bearer <key>" value;
# a key alone is sent as "Bearer <key>" later.
~/.local/bin/notify-bot set-key

# Same, for a named bot.
~/.local/bin/notify-bot set-key --bot ci-east

# Show where the credentials were found and whether a Bearer prefix will be
# added, without printing the values.
~/.local/bin/notify-bot show-config

# Remove the stored credentials (environment variables are untouched).
~/.local/bin/notify-bot clear-key
```

The same commands work in PowerShell on Windows:

```powershell
& "$env:LOCALAPPDATA\notify-bot\notify-bot.exe" set-key
& "$env:LOCALAPPDATA\notify-bot\notify-bot.exe" show-config
& "$env:LOCALAPPDATA\notify-bot\notify-bot.exe" clear-key
```

On macOS, Linux, and WSL2, `set-key` creates the `grokbot/` directory as `0700`,
writes a temporary `0600` file, and renames it into place, so a pre-existing
`0644` file never holds the new value while readable. On Windows it writes a
Credential Manager generic credential through `advapi32.dll`.

### Setting up a machine

1. Install the binary with `install.sh` or `install.ps1`.
2. Open the Grok Bot routine's sidebar and copy the Webhook URL and the full
   Authorization header value.
3. Run `set-key` on that machine and paste both values at the hidden prompts.
   The Authorization prompt accepts the key alone or the full `Bearer <key>`
   value.
4. Run `show-config` and confirm it reports the expected source, for example
   the `0600` file path or `Windows Credential Manager`, without showing the
   values, plus whether a Bearer prefix will be added.

If you point `XDG_CONFIG_HOME` inside a git checkout, add `grokbot/` to that
repository's `.gitignore` so the credential file cannot be committed.

## Register it

These snippets carry no secrets and no environment values, because the client
configuration may live in this dotfiles repository. Credentials come from the
platform store or the `0600` file, or from environment variables exported in
the shell that starts the client. Each command is an absolute path, so it does
not depend on `dotnet` or the binary being on a graphical application's `PATH`.

Replace the example home directory with the real one (`/home/you` on Linux,
`C:\Users\you` on Windows).

### T3 Code

Add the server in T3 Code's settings, or ask the agent to register it (the
agent calls `t3_mcp_server_update`). The entry it takes:

```json
{
  "name": "notify-bot",
  "server": {
    "command": "/Users/you/.local/bin/notify-bot"
  }
}
```

On Windows use
`"command": "C:\\Users\\you\\AppData\\Local\\notify-bot\\notify-bot.exe"`.

### OpenCode

Merge this into `opencode.json`:

```json
{
  "mcp": {
    "notify-bot": {
      "type": "local",
      "command": ["/Users/you/.local/bin/notify-bot"],
      "enabled": true
    }
  }
}
```

The repository's own `opencode.json` uses the Unix path. On native Windows
there is no `HOME`, so point the command at
`C:\\Users\\you\\AppData\\Local\\notify-bot\\notify-bot.exe` in the local
OpenCode config instead.

### Claude Code

macOS, Linux, and WSL2:

```sh
claude mcp add --scope user notify-bot -- /Users/you/.local/bin/notify-bot
```

Windows (PowerShell):

```powershell
claude mcp add --scope user notify-bot -- C:\Users\you\AppData\Local\notify-bot\notify-bot.exe
```

`--scope user` makes the server available in every project, not just the
current one. Rerun `install.sh` or `install.ps1` and restart the client after
updating the tool.

## Try it by hand

Store fake credentials with `set-key` (or set `GROKBOT_WEBHOOK_URL` and
`GROKBOT_WEBHOOK_AUTH` in the environment), point them at a throwaway local
listener, then run the binary and speak MCP over stdio. The MCP Inspector
(`npx @modelcontextprotocol/inspector`) works too. Use fake values; do not point
a test at the real webhook.
