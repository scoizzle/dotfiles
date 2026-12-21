# Review

What counts as a failure (always Important):

- Breaks install or sync on macOS, Linux, WSL, or Windows.
- Leaks secrets, tokens, or keys.
- Breaks agent or MCP configuration.
- Weakens CI or verification.

Rules:

- Every claim about behavior needs `file:line` evidence.
- If a bug is part of a pattern, name the pattern so all instances get fixed.
- Skip lockfiles, generated files, and anything CI already checks: shell
  syntax/lint on `install.sh`, vendored skill checksums, and the `notify-bot`
  build, install, and smoke tests (see `.github/workflows/ci.yml`).
- Style and naming are Nits; report at most 5 Nits.
- Cap PR review-and-fix loops at 3 rounds. If the PR is still not ready after
  round 3, stop and ask the owner for a decision.
