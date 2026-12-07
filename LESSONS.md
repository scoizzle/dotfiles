# Lessons

One row per rule in `AGENTS.md`: why it exists, and what enforces it. A rule
with no enforcer is trust, not a guarantee.

| Rule | Why (evidence) | Enforced by |
| --- | --- | --- |
| At most 3 Go children and 2 Claude threads at once | Fan-out burns the shared Go allowance (weekly limit is 50% of monthly) and slows the machine; #62 first capped at 4 | trust: nothing counts concurrent children; the T3 thread list and the Go dashboard are checked by eye |
| Heavy T3 work launches on the Mac | 2026-11-25: T3 Code runs only on the Mac and the WSL2 desktop is not linked, so a child pointed at WSL2 cannot launch and would improvise | trust: nothing detects which OS a child launches on; T3 Code runs only on the Mac so the wrong choice fails visibly |
| No adversarial multi-model review except auth, secrets, migrations and public contracts | Multi-model panels multiply cost; `AGENTS.md` already reserves fresh-context cross-family review for those areas | trust: a manager can spawn a review panel and nothing counts models or families |
| No V4 Pro, Grok 4.7 or Kimi K3 on Go | Per-model monthly limits are small for these (e.g. about 98 requests per 5 hours on Kimi K3 vs 43,300 on DeepSeek V4.1 Flash, per Go docs estimates) | opencode.json pins Flash as default model |
| A manager thread settles its PR before it ends | #63 ended with a check still pending; #62 stopped watching once green and an unresolved review conversation then blocked merge; PR #58 had dropped the earlier watch rule | trust: T3 `watch_pull_request` + `pull_request_read`; T3-only, so WSL2 needs a linked environment |
| A correction is captured in `memory/pending.md` | PR #58 lost the PR-watch rule and #65 re-learned it; a correction with no home is lost the same way | trust: nothing appends the correction to the note; I must do it by hand |
| A behavior change is proven by a command and its output; a new test only when nothing already covers it | 2026-11-29 Scot: mandatory red-then-green minted a kept test per slice and blew out the number of tests in Poly | trust: the cheap verifier still re-runs the brief's acceptance commands |
| Invariants are guarded in the code; tests cover behavior | 2026-12-04 Scot: tests were being written to pin invariants, which only check the inputs they try and add to the test count | trust: a reviewer flags a test that only pins an invariant |
| .NET guards use built-in `ThrowIf*` helpers (toolkit `Guard` only where they fall short); broken internal state throws in every build | 2026-12-04 Scot: `Debug.Assert` vanishes in Release, so it cannot protect security, money or data-integrity invariants | per repo: CA1510–CA1513 at `warning` in `.editorconfig`; trust where a repo has not opted in |
| Every brief declares its allowed paths and a diff budget | A child given no boundary can change anything, and a reviewer cannot separate intended edits from drift | scripts/verify.sh |
| A dependency manifest change is named in the brief, never a side effect | 2026-12-02: a test tool was installed without asking; a manifest edit that arrives with unrelated work is a supply-chain change nobody reviewed | trust: verify.sh sees only the changed-file list, so it cannot tell a manifest from any other allowed path |
| Build output is never committed | 2026-12-03: `git add -A` committed 19 `bin/Debug` files to main via #78; build output is regenerable and bloats every clone and review | trust: nothing scans a diff for build output; the staging rule leaves it to the author |
