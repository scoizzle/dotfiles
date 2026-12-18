# Review

What counts as a failure (always Important):

- Breaks install or sync on macOS, Linux, or WSL.
- Leaks secrets, tokens, or keys.
- Breaks agent or MCP configuration.
- Weakens CI or verification.

Rules:

- Every claim about behavior needs `file:line` evidence.
- If a bug is part of a pattern, name the pattern so all instances get fixed.
- Skip lockfiles, generated files, and anything CI already checks: shell syntax
  and install behavior in `install.sh`, vendored skill checksums, and the
  notify-bot build, install, and smoke tests (see `.github/workflows/ci.yml`).
- Style and naming are Nits; report at most 5 Nits.
