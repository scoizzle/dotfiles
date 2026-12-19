# dotfiles

My agent config for OpenCode, run through T3 Code.

| Path | What |
| --- | --- |
| `AGENTS.md` | The instructions every agent loads. |
| `LESSONS.md` | Rules that cost something to learn, with the evidence and what enforces them. |
| `memory/pending.md` | Corrections waiting to become rules: append-only, one line per correction. |
| `opencode.json` | The Roslynk and notify-bot MCP servers for OpenCode, plus its default and small models (both DeepSeek). |
| `tools/notify-bot/` | MCP server that reports agent progress to a Grok Bot webhook, with `0600` file or Windows Credential Manager storage for the credentials. |
| `skills/` | Vendored skills, verbatim and pinned (see `skills/UPSTREAM.md`), plus this repo's own `dotnet` skill. |
| `install.sh` | Links into `~/.config/opencode` and retires old links this repo put in `~/.claude`. |

```sh
git clone <remote> ~/dotfiles
~/dotfiles/install.sh --check   # what would change
~/dotfiles/install.sh           # link it
```

Also build the notify-bot binary once per machine with
`tools/notify-bot/install.sh` (or `install.ps1` on Windows); OpenCode launches
that binary. See `tools/notify-bot/README.md` for credentials and registration.

Rerun `install.sh` on each machine after pulling. On WSL2, inside the WSL2
shell:

```sh
git clone https://github.com/scoizzle/dotfiles ~/dotfiles && ~/dotfiles/install.sh
```

Anything already at a destination, a link included, is moved to
`~/.config/dotfiles-backup-<stamp>/`, never deleted; dangling links into this
repo are removed. A real directory is the one exception: it is refused, never
moved, and install exits 4 (also under `FORCE=1` or `--check`). Only the
canonical checkout (`$DOTFILES_DIR`, default `~/dotfiles`) may install;
`FORCE=1` overrides that on purpose.

T3 Code selects its coordinator and reviewer models from its own settings;
this repo sets OpenCode's worker default and small model. `install.sh` no
longer manages Claude Code: links this repo previously placed in `~/.claude`
are moved to the backup, and unrelated files and links there are left alone.

Add something back only when you miss it, and say what happened that made you
miss it. The previous setup is in git history and the `v2-full-2026-11-24` tag.

Promote a line from `memory/pending.md` by moving it into `AGENTS.md`, adding a
`LESSONS.md` row and deleting the pending line; lines stay uncommitted in
`~/dotfiles` until promoted. `install.sh` links `memory/` to
`~/.config/opencode/memory/`; dossier can import it later as an index.
