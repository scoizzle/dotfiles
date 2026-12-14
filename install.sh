#!/bin/sh
# Link this repo's agent config into OpenCode, and the rules into Claude Code.
#
#   ./install.sh          link (a file or link already there is moved to a backup)
#   ./install.sh --check  show what would change; exit 1 if anything would,
#                         4 if a real directory sits at a destination
#
# AGENTS.md     -> ~/.config/opencode/AGENTS.md and ~/.claude/CLAUDE.md
# opencode.json -> ~/.config/opencode/opencode.json
# memory/       -> ~/.config/opencode/memory
# claude-settings.json -> ~/.claude/settings.json
# skills/<n>    -> ~/.config/opencode/skills/<n>
# subagents/opencode/<n>.md -> ~/.config/opencode/agents/<n>.md
# subagents/claude/<n>.md   -> ~/.claude/agents/<n>.md (when ~/.claude exists)
# T3's Claude reviews load ~/.claude, so the rules, the subagent model cap and
# Claude's worker agent stay linked there; skills belong to OpenCode, and links
# this repo put in ~/.claude/skills before are removed on rerun.
# ~/.claude is used only when it exists (Claude Code is installed).
# A real directory at a destination is never moved; install refuses (exit 4).
set -eu

check=0
case "${1:-}" in
  "") ;;
  --check) check=1 ;;
  *) echo "usage: $0 [--check]" >&2; exit 2 ;;
esac

repo=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd -P)
# Links point at the checkout that runs this, so only the canonical one may
# apply (2026-11-20: a feature worktree's install held for 32 hours).
canonical=$(CDPATH='' cd -- "${DOTFILES_DIR:-$HOME/dotfiles}" 2>/dev/null && pwd -P || echo "")
if [ "$check" -eq 0 ] && [ "$repo" != "$canonical" ] && [ "${FORCE:-0}" != 1 ]; then
  echo "refusing: $repo is not ${DOTFILES_DIR:-$HOME/dotfiles}; run that checkout's install.sh, or FORCE=1" >&2
  exit 3
fi
oc="$HOME/.config/opencode"
refused=0
refuse() { # a real folder at $1 is never moved out of the way
  if [ -d "$1" ] && [ ! -L "$1" ]; then
    if [ "$check" -eq 1 ]; then
      echo "would refuse: $1 is a real directory" >&2
    else
      echo "refusing: $1 is a real directory; move it yourself, then rerun" >&2
    fi
    refused=1
  fi
}
refuse "$oc/AGENTS.md"
refuse "$oc/opencode.json"
refuse "$oc/memory"
for d in "$repo"/skills/*/; do
  n=$(basename -- "$d")
  [ -f "$d/SKILL.md" ] || continue
  # a linked skills folder is replaced wholesale by realdir; skip its contents
  if [ ! -L "$oc/skills" ]; then refuse "$oc/skills/$n"; fi
done
for f in "$repo"/subagents/opencode/*.md; do
  [ -f "$f" ] || continue
  n=$(basename -- "$f")
  if [ ! -L "$oc/agents" ]; then refuse "$oc/agents/$n"; fi
done
if [ -d "$HOME/.claude" ]; then
  refuse "$HOME/.claude/CLAUDE.md"; refuse "$HOME/.claude/settings.json"
  for f in "$repo"/subagents/claude/*.md; do
    [ -f "$f" ] || continue
    n=$(basename -- "$f")
    if [ ! -L "$HOME/.claude/agents" ]; then refuse "$HOME/.claude/agents/$n"; fi
  done
fi
[ "$refused" -eq 0 ] || exit 4

backup="$HOME/.config/dotfiles-backup-$(date +%Y%m%d-%H%M%S)"
drift=0

save() { # move whatever is at $1 (file or link) into the backup
  if [ -d "$1" ] && [ ! -L "$1" ]; then # backstop; the preflight above should catch it first
    echo "refusing: $1 is a real directory; move it yourself, then rerun" >&2
    exit 4
  fi
  mkdir -p "$backup$(dirname -- "${1#"$HOME"}")"
  mv -- "$1" "$backup${1#"$HOME"}"
  echo "saved  $1 -> $backup${1#"$HOME"}"
}

realdir() { # make $1 a real folder; a link there (e.g. a whole skills/ link) is saved
  if [ -L "$1" ]; then
    drift=1
    if [ "$check" -eq 1 ]; then echo "would replace the link $1 with a folder"; return; fi
    save "$1"
  fi
  [ "$check" -eq 1 ] || mkdir -p "$1"
}

link() { # link <repo path> <destination>
  src="$repo/$1" dst=$2
  if [ -L "$dst" ] && [ "$(readlink "$dst")" = "$src" ] && [ ! -L "$(dirname -- "$dst")" ]; then
    return
  fi
  drift=1
  if [ "$check" -eq 1 ]; then echo "would link $dst -> $src"; return; fi
  if [ -e "$dst" ] || [ -L "$dst" ]; then save "$dst"; fi
  ln -s "$src" "$dst"
  echo "linked $dst"
}

prune() { # remove links in folder $1 that point into this repo at something gone,
          # or every such link when $2 is all
  [ -d "$1" ] || return 0
  for l in "$1"/*; do
    [ -L "$l" ] || continue
    case "$(readlink "$l")" in "$repo"/*) ;; *) continue ;; esac
    [ "${2:-}" = all ] || [ ! -e "$l" ] || continue
    drift=1
    if [ "$check" -eq 1 ]; then echo "would remove the link $l"; else rm -- "$l"; echo "removed $l"; fi
  done
}

skills_into() { # skills_into <skills folder>
  realdir "$1"
  for d in "$repo"/skills/*/; do
    n=$(basename -- "$d")
    [ -f "$d/SKILL.md" ] || continue
    link "skills/$n" "$1/$n"
  done
  prune "$1"
}

agents_into() { # agents_into <repo relative dir> <destination folder>
  realdir "$2"
  for f in "$repo/$1"/*.md; do
    [ -f "$f" ] || continue
    n=$(basename -- "$f")
    link "$1/$n" "$2/$n"
  done
  prune "$2"
}

realdir "$oc"
link AGENTS.md "$oc/AGENTS.md"
link opencode.json "$oc/opencode.json"
link memory "$oc/memory"
skills_into "$oc/skills"
agents_into subagents/opencode "$oc/agents"

if [ -d "$HOME/.claude" ]; then
  link AGENTS.md "$HOME/.claude/CLAUDE.md"
  link claude-settings.json "$HOME/.claude/settings.json"
  agents_into subagents/claude "$HOME/.claude/agents"
  prune "$HOME/.claude/skills" all
fi

if [ "$check" -eq 1 ] && [ "$drift" -eq 1 ]; then
  exit 1
fi
echo "ok"
