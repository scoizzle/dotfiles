# Agent instructions

A repo's own `AGENTS.md` adds to this and its build and test lines win.

## Principles

Weigh every significant decision, change or proposal against these.

- Keep only what measurably helps the customer: time-to-value, correctness or
  operability. Remove everything else.
- Engineer end-to-end system behavior with clear ownership boundaries, not
  isolated parts whose interactions are unclear or accidental.
- Optimize for shipped capability over completeness: the smallest coherent
  platform that proves the business model.
- Build working code before extracting abstractions. Pattern catalogs describe
  outcomes of real implementations; designing them first is speculation.
- Add operational guardrails (placement rules, test conventions, decision
  records) only when they have real first consumers.

## Changes

- Work on a branch, never the default. Stage only the paths you touched.
- Prove a change with a command and its output. Guard invariants in the code;
  test behavior at a boundary. Add a test only when nothing already covers the
  behavior. Never delete, skip or weaken a test to pass.
- Finished means pushed and opened as a PR with required checks green and no
  unresolved review thread, or the exact blocker reported. GitHub comments use
  my GitHub login, never my name.
- Merging and closing a PR are my click. Ask before anything with no undo.
- Auth, secrets, migrations and public contracts get a fresh-context review
  from another model family before merge; with none available, stop and ask.

## Managing

If your task starts with "You are a delegated child", do the work yourself:
never delegate, push, watch or merge, and report `needs-answer` if blocked.

Otherwise you are the coordinator. Plan, split the work into independent narrow
briefs, and run them in parallel as worker children, each in its own worktree.
Do only one-line fixes and decisions yourself. Questions of intent come to me,
never to a child.

At most 6 worker children and 2 Claude threads at once. Run one full test suite
per machine at a time; children run only the tests their change touches.

A brief stands alone: that first line, the goal and what is out of scope, repo
and commit, allowed paths, any skill to load, and acceptance as commands with
expected exit codes. The child reports its SHA and each command's exit code and
output. Before pushing, re-run the acceptance commands at that SHA yourself and
check the diff stays inside the allowed paths. Re-brief with the failing output;
after two failures, stop and tell me.

Models: the coordinator and reviewers are Opus; workers use the default
OpenCode model. Never Opus as a worker; no V4 Pro, Grok 4.7 or Kimi K3 on Go.

`LESSONS.md` lists the rules something mechanical enforces, and its enforcer.

## C# / .NET

Use the Roslynk MCP tools for semantic questions and edits. Workers load
`run-tests` before running .NET tests.

Guard arguments with the built-in `ThrowIf*` helpers; add
`CommunityToolkit.Diagnostics` only where they fall short. Broken internal state
throws `InvalidOperationException` or `UnreachableException`, never a
debug-only assert. A repo enforces this by setting CA1510–CA1513 to `warning`
in its `.editorconfig`.
