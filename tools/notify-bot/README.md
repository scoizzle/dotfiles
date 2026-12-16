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

The repo's root `global.json` pins SDK `11.0.101` with
`"rollForward": "latestFeature"` and `"allowPrerelease": false` for every .NET
tool built here, and CI installs the SDK from it. It does not affect the
published binary.

For development only, run `dotnet run --file notify-bot.cs` from inside the
repo, so the root `global.json` applies. Do not register that command with an
MCP client.

## Choosing the bot

When a command or tool call does not name a bot, the bot is chosen in this
order:

1. An explicit bot: the MCP tool's `bot` parameter, or `--bot <name>`.
2. `GROKBOT_BOT`, validated like any bot name. An invalid value fails with a
   clear error instead of falling back.
3. The configured default bot, stored non-secret. `set-default <name>` writes
   it and `clear-default` removes it; `set-default` rejects a name with no
   stored credentials. On macOS, Linux, and WSL2 it is the file
   `${XDG_CONFIG_HOME:-$HOME/.config}/grokbot/default`; the directory is `0700`
   and the file `0600`. On Windows it is the Credential Manager generic
   credential with target `grokbot-webhook-default`, holding only the name. The
   first `set-key` on a machine with no stored bots sets it automatically. When
   a second bot is added to a machine that had exactly one bot and no usable
   default, `set-key` pins that previous only bot so bare calls keep going to
   it. A configured default that names a bot with no stored credentials is
   ignored, and `show-config` says so.
4. The only configured bot, when exactly one bot has stored credentials.
5. The machine-level environment variables `GROKBOT_WEBHOOK_URL` and
   `GROKBOT_WEBHOOK_AUTH`, when no bot name selected one. This path needs no bot
   name. An empty `GROKBOT_BOT` counts as unset.

"Configured" means a stored credential file with a bot name, or on Windows a
Credential Manager target `grokbot-webhook:<bot>`. Dotfiles, temporary files,
and backup names such as `ci.bak.json` are ignored. The file's contents are
checked when that bot is selected, so a corrupt or unreadable file fails closed
with its path instead of disappearing and letting another bot take over.
`set-key` and `set-default` reject names that the listing ignores: names
starting with `.` and names ending in `.bak`.

If none of those selects a bot, the command fails closed and lists the
configured bot names only, never URLs or keys, for example:

```text
no bot selected: 2 bots are configured (alpha, beta). Pass bot / --bot <name>, set GROKBOT_BOT=<name>, or run "notify-bot set-default <name>".
```

With no bots configured and no environment credentials, the error says no bots
are configured and tells you to run `notify-bot set-key --bot <name>`.

## Where the credentials come from

For the selected bot, the lookup order is:

1. That bot's own suffixed environment variables, using the uppercase name with
   dashes and dots turned into underscores (bot `ci-east` reads
   `GROKBOT_WEBHOOK_URL_CI_EAST` and `GROKBOT_WEBHOOK_AUTH_CI_EAST`). This is the
   override for CI and one-off runs, and it always wins over the stored value.
2. The machine-level variables `GROKBOT_WEBHOOK_URL` and `GROKBOT_WEBHOOK_AUTH`,
   but only when the selected bot is the machine's resolved default (the
   configured default or the only configured bot), or when no bots are stored at
   all. When `GROKBOT_BOT` or `--bot` selects a non-default bot while other bots
   are stored, these variables are not used for it. With no bot name at all, they
   are the only source.
3. macOS, Linux, and WSL2: a file at
   `${XDG_CONFIG_HOME:-$HOME/.config}/grokbot/<bot>.json` holding a JSON object
   with `url` and `auth` fields, and a `labelStripped` marker when `set-key`
   removed a pasted label. The directory is `0700` and the file must be `0600`;
   a group- or world-accessible directory or file is refused with a clear error
   instead of being used.
4. Windows: a Windows Credential Manager generic credential with target
   `grokbot-webhook:<bot>`, holding the same JSON.

The suffixed and machine-level pairs are checked independently: for each pair,
either both variables are set or neither is. A half-set pair is an error. If the
selected bot's stored credential is unreadable or invalid, the call fails with
that file's error and never falls through to another bot.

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

The service is `grokbot-webhook` and the account is the bot name, so use the
name you stored.

## Migrating from a single default bot

A machine that already stores exactly one bot needs nothing: rule 4 selects it
when no bot is named. To choose among several bots, set `GROKBOT_BOT` for one
run, or store a preference with `notify-bot set-default <name>`. `clear-default`
removes the preference again.


The Authorization header value is never logged, printed, or put in a command
line. It is cleaned the same way at `set-key` time and every time it is read or
sent, so an already-stored value or an environment variable also works. The
exact rules, applied in order:

1. Surrounding whitespace is trimmed, and an embedded CR or LF is rejected.
2. A leading `Authorization:` label is removed in any case, with optional
   whitespace before the colon (`Authorization:`, `authorization:`,
   `AUTHORIZATION :`). Whitespace after the colon is trimmed.
3. One pair of surrounding single or double quotes is removed from the value
   that remains, and what was inside is trimmed. If the value has a scheme,
   one pair of quotes around the key is removed too (`Bearer "FAKE-KEY"`
   becomes `Bearer FAKE-KEY`). Nested or unmatched quotes are left in place and
   fail the next step.
4. After cleaning, only two shapes are accepted: a bare key, or exactly one
   scheme and one key separated by whitespace (`<scheme> <key>`). No quotes may
   remain, and the scheme may use only letters, digits, `-`, `_`, and `.`, with
   no `:`. The scheme and key are stored and sent with a single space; extra
   whitespace and tabs are collapsed.
5. A bare key is sent as `Bearer <key>`. A value that is empty after cleaning,
   only the word `Bearer` (in any case), or any other shape is an error. That
   includes three or more tokens, leftover quotes, a doubled label, and a
   command fragment such as `-H "Authorization: ..."`. The error is the same
   whether the value is stored or read, and it never includes the value.

So all of these clean to `FAKE-KEY` or `Bearer FAKE-KEY`:

```text
FAKE-KEY
"FAKE-KEY"
Bearer FAKE-KEY
Bearer "FAKE-KEY"
Authorization: FAKE-KEY
Authorization: Bearer FAKE-KEY
authorization:FAKE-KEY
AUTHORIZATION : "Bearer FAKE-KEY"
```

`set-key` stores the cleaned value, not the pasted label, quotes, or extra
whitespace. `show-config` adds `Authorization: label stripped` when a label was
removed, next to the Bearer-prefix line, and never shows the value.

These rules apply to every source: environment variables, the `0600` file, and
Windows Credential Manager. If no source has credentials, the server still
starts and the tool returns a clear error telling you to run `set-key`. An error
response body is redacted: the value as stored, the value as sent, and every
whitespace-separated token with quotes, commas, colons, and semicolons trimmed
are masked, at any length. So an echoed key or echoed pasted header still
cannot leak.

## Tool

`notify_bot`

| Parameter | Type | Required | Meaning |
| --- | --- | --- | --- |
| `status` | one of `done`, `blocked`, `failed`, `progress` | yes | Outcome to report. |
| `summary` | string | yes | One or two sentences on what happened or what is needed. |
| `link` | string | no | URL (Uniform Resource Locator) with detail, such as the pull request. |
| `source` | string | no | Source label, such as the repository or thread name. |
| `bot` | string | no | Bot name. When omitted: `GROKBOT_BOT`, the configured default, the only configured bot, then machine-level environment variables. |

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
# Ask for the webhook URL and Authorization value, then store them. With no
# --bot, a terminal prompts for the bot name; redirected input must pass
# --bot <name>. The Authorization prompt accepts the key alone, the full
# "Bearer <key>" value, or the whole pasted "Authorization: ..." header line;
# a key alone is sent as "Bearer <key>" later.
~/.local/bin/notify-bot set-key

# Same, for a named bot.
~/.local/bin/notify-bot set-key --bot ci-east

# Show where the credentials were found, which bot was selected and why,
# whether a label was stripped, and whether a Bearer prefix will be added,
# without printing the values.
~/.local/bin/notify-bot show-config

# Choose the bot used when no bot is named, or remove that preference.
~/.local/bin/notify-bot set-default ci-east
~/.local/bin/notify-bot clear-default

# Remove the stored credentials for the selected bot (environment variables
# are untouched).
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
3. Run `set-key --bot <name>` on that machine and paste both values at the
   hidden prompts. On a terminal, `set-key` without `--bot` asks for the name
   instead. The Authorization prompt accepts the key alone, the full
   `Bearer <key>` value, or the whole pasted `Authorization: <key>` header line.
   The first bot stored on a machine also becomes its configured default.
4. Run `show-config` and confirm it reports the selected bot, why it was
   selected, the expected source, for example the `0600` file path or
   `Windows Credential Manager`, without showing the values, whether a label
   was stripped, and whether a Bearer prefix will be added.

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
