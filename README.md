# dotfiles

My agent config for OpenCode, run through T3 Code.

| Path | What |
| --- | --- |
| `AGENTS.md` | The instructions every agent loads. |
| `LESSONS.md` | Rules that cost something to learn, with the evidence and what enforces them. |
| `memory/pending.md` | Corrections waiting to become rules: append-only, one line per correction. |
| `opencode.json` | The Roslynk and notify-bot MCP servers for OpenCode, plus its default and small models. |
| `tools/notify-bot/` | MCP server that reports agent progress to a Grok Bot webhook, with `0600` file or Windows Credential Manager storage for the credentials. |
| `claude-settings.json` | Only the subagent model cap for T3's Claude reviews; T3 sets their model and effort per run. |
| `gitignore` | Global git excludes (`bin/`, `obj/`, `.DS_Store`), linked to `~/.config/git/ignore`. |
| `skills/` | Vendored skills, verbatim and pinned: see `skills/UPSTREAM.md`. |
| `install.sh` | Links into `~/.config/opencode` and, when Claude Code is installed, the rules and settings into `~/.claude`. |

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

It makes `~/.claude/settings.json` a link to `claude-settings.json`, so move
personal settings into that file first.

Anything already at a destination, a link included, is moved to
`~/.config/dotfiles-backup-<stamp>/`, never deleted; dangling links into this
repo are removed (an existing `~/.claude/settings.json` is backed up and
replaced by the link). A real directory is the one exception: it is refused,
never moved, and install exits 4 (also under `FORCE=1` or `--check`). Only the
canonical checkout (`$DOTFILES_DIR`, default `~/dotfiles`) may install;
`FORCE=1` overrides that on purpose.

`install.sh` also links `gitignore` to `${XDG_CONFIG_HOME:-~/.config}/git/ignore`,
the excludes file git reads while `core.excludesFile` is unset, so `bin/`, `obj/`
and `.DS_Store` stay out of every repo. A `~/.config/git` that is a symlink
(stow, chezmoi) is left alone and reported instead of moved. A repo that tracks
files under `bin/` or `obj/` (e.g. `docker-images`) opts out with `!bin/` in its
own `.gitignore`.

`install.sh` also removes the skill links an older version put in
`~/.claude/skills`; skills are linked for OpenCode only now. Claude Code does
not read `opencode.json`, so OpenCode gets Roslynk and notify-bot from that file
and T3's Claude reviews use whatever user-scope MCP servers you registered
yourself. `install.sh` never touches Claude's MCP config.

Add something back only when you miss it, and say what happened that made you
miss it. The previous setup is in git history and the `v2-full-2026-11-24` tag.

Promote a line from `memory/pending.md` by moving it into `AGENTS.md`, adding a
`LESSONS.md` row and deleting the pending line; lines stay uncommitted in
`~/dotfiles` until promoted. `install.sh` links `memory/` to
`~/.config/opencode/memory/`; dossier can import it later as an index.
