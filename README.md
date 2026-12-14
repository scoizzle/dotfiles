# dotfiles

My agent config for OpenCode, run through T3 Code.

| Path | What |
| --- | --- |
| `AGENTS.md` | The instructions every agent loads. |
| `LESSONS.md` | Rules that cost something to learn, with the evidence and what enforces them. |
| `memory/pending.md` | Corrections waiting to become rules: append-only, one line per correction. |
| `opencode.json` | OpenCode default/small models only; MCP servers come from T3 Code. |
| `tools/notify-bot/` | MCP server that reports agent progress to a Grok Bot webhook, with `0600` file or Windows Credential Manager storage for the credentials. |
| `tools/setup-dotnet.sh` | Installs the .NET SDK 10.0 and the Roslynk global tool, idempotently and without sudo. |
| `claude-settings.json` | Only the subagent model cap for T3's Claude reviews; T3 sets their model and effort per run. |
| `skills/` | Vendored skills, verbatim and pinned: see `skills/UPSTREAM.md`. |
| `install.sh` | Links into `~/.config/opencode` and, when Claude Code is installed, the rules and settings into `~/.claude`. |

```sh
git clone <remote> ~/dotfiles
~/dotfiles/install.sh --check   # what would change
~/dotfiles/install.sh           # link it
```

Also build the notify-bot binary once per machine with
`tools/notify-bot/install.sh` (or `install.ps1` on Windows); T3 Code launches
that binary. See `tools/notify-bot/README.md` for credentials and registration.

Rerun `install.sh` on each machine after pulling. On WSL2, inside the WSL2
shell:

```sh
git clone https://github.com/scoizzle/dotfiles ~/dotfiles && ~/dotfiles/install.sh
```

It makes `~/.claude/settings.json` a link to `claude-settings.json`, so move
personal settings into that file first.

Anything already at a destination, a link included, is moved to
`~/.config/dotfiles-backup-<stamp>/`, never deleted; dangling links into this
repo are removed (an existing `~/.claude/settings.json` is backed up and
replaced by the link). A real directory is the one exception: it is refused,
never moved, and install exits 4 (also under `FORCE=1` or `--check`). Only the
canonical checkout (`$DOTFILES_DIR`, default `~/dotfiles`) may install;
`FORCE=1` overrides that on purpose.

`install.sh` also removes the skill links an older version put in
`~/.claude/skills`; skills are linked for OpenCode only now.

## MCP servers

T3 Code owns the MCP servers for every harness, OpenCode and Claude Code
included, so this repo registers none of them. Register per machine with
`t3_mcp_server_update`:

- notify-bot: entry and platform paths in `tools/notify-bot/README.md` under
  "Register it"; build the binary first with `tools/notify-bot/install.sh`
  (or `install.ps1`).
- roslynk:

```json
{
  "name": "roslynk",
  "server": {
    "command": "/Users/you/.dotnet/tools/roslynk",
    "args": ["stdio"],
    "env": { "DOTNET_ROOT": "/Users/you/Library/Application Support/dotnetup/dotnet" }
  }
}
```

`tools/setup-dotnet.sh` installs the .NET SDK 10.0 and that Roslynk tool, then
prints this entry with the machine's real paths; rerun it after pulling, or
`--check` to see what is missing. The `env` line is required because T3 Code's
environment has no `dotnet` on `PATH`; on Linux the root is
`~/.local/share/dotnetup/dotnet`.

`install.sh` never touches MCP config. Standalone `opencode` and `claude`,
used outside T3, still need their own registration for any server they should
see.

Add something back only when you miss it, and say what happened that made you
miss it. The previous setup is in git history and the `v2-full-2026-11-24` tag.

Promote a line from `memory/pending.md` by moving it into `AGENTS.md`, adding a
`LESSONS.md` row and deleting the pending line; lines stay uncommitted in
`~/dotfiles` until promoted. `install.sh` links `memory/` to
`~/.config/opencode/memory/`; dossier can import it later as an index.
