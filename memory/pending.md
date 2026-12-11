# Pending corrections: append one line per correction, 140 chars max.
# Format: date · project · what went wrong · rule
# Promote: move the line to AGENTS.md, add a LESSONS.md row, delete it here.
2026-12-10 · runtime · called four build-tool segfaults transient and retried; another task was overwriting the shared SDK through a symlink · investigate the first crash; a retry that succeeds is not an explanation
2026-12-10 · runtime · copied a shared toolchain with cp -a from a path that may be a symlink, so writes hit the shared SDK · shared toolchains are read-only; a private copy is a real directory, never cp -a of a possible symlink
2026-12-10 · runtime · held one shared lock around a loop of short runs, starving other work · take the shared lock per run, never one lock around the loop
2026-12-10 · runtime · after resolving a merge conflict in a macro list, left a broken line continuation · check line continuations after resolving a macro-list conflict
