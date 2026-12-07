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
# gitignore     -> $XDG_CONFIG_HOME/git/ignore (~/.config/git/ignore when
#                  unset), read by git while core.excludesFile is unset; a
#                  symlinked folder is left alone
# skills/<n>    -> ~/.config/opencode/skills/<n>
# T3's Claude reviews load ~/.claude, so the rules and the subagent model cap
# stay linked there; skills belong to OpenCode, and links this repo put in
# ~/.claude/skills before are removed on rerun.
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
gitdir="${XDG_CONFIG_HOME:-$HOME/.config}/git"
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
# a symlinked git dir is left alone below, so its contents are none of ours
[ -L "$gitdir" ] || refuse "$gitdir/ignore"
for d in "$repo"/skills/*/; do
  n=$(basename -- "$d")
  [ -f "$d/SKILL.md" ] || continue
  # a linked skills folder is replaced wholesale by realdir; skip its contents
  if [ ! -L "$oc/skills" ]; then refuse "$oc/skills/$n"; fi
done
if [ -d "$HOME/.claude" ]; then refuse "$HOME/.claude/CLAUDE.md"; refuse "$HOME/.claude/settings.json"; fi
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

realdir "$oc"
link AGENTS.md "$oc/AGENTS.md"
link opencode.json "$oc/opencode.json"
link memory "$oc/memory"
skills_into "$oc/skills"

# The global excludes keep build output out of every repo; git reads
# $XDG_CONFIG_HOME/git/ignore (~/.config/git/ignore when unset) while
# core.excludesFile is unset. That folder is sometimes a symlink into stow or
# chezmoi, carrying git's config and credentials, so it is never moved: a link
# there is left alone instead.
if [ -L "$gitdir" ]; then
  echo "note: $gitdir is a symlink; leaving it, not linking gitignore there" >&2
else
  [ "$check" -eq 1 ] || mkdir -p "$gitdir"
  link gitignore "$gitdir/ignore"
  [ -z "$(git config --global --includes --get core.excludesFile 2>/dev/null || true)" ] \
    || echo "note: core.excludesFile is set; git may not read $gitdir/ignore" >&2
fi

if [ -d "$HOME/.claude" ]; then
  link AGENTS.md "$HOME/.claude/CLAUDE.md"
  link claude-settings.json "$HOME/.claude/settings.json"
  prune "$HOME/.claude/skills" all
fi

if [ "$check" -eq 1 ] && [ "$drift" -eq 1 ]; then
  exit 1
fi
echo "ok"
