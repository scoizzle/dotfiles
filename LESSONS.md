# Lessons

One row per rule in `AGENTS.md`: why it exists, and what enforces it. A rule
with no enforcer is trust, not a guarantee.

| Rule | Why (evidence) | Enforced by |
| --- | --- | --- |
| At most 3 Go children and 2 Claude threads at once | Fan-out burns the shared Go allowance (weekly limit is 50% of monthly) and slows the machine; #62 first capped at 4 | none yet |
| Heavy T3 work launches on the Mac | 2026-11-25: T3 Code runs only on the Mac and the WSL2 desktop is not linked, so a child pointed at WSL2 cannot launch and would improvise | none yet |
| No adversarial multi-model review except auth, secrets, migrations and public contracts | Multi-model panels multiply cost; `AGENTS.md` already reserves fresh-context cross-family review for those areas | none yet |
| No V4 Pro, Grok 4.7 or Kimi K3 on Go | Per-model monthly limits are small for these (e.g. about 98 requests per 5 hours on Kimi K3 vs 43,300 on DeepSeek V4.1 Flash, per Go docs estimates) | opencode.json pins Flash as default model |
| A manager thread settles its PR before it ends | #63 ended with a check still pending; #62 stopped watching once green and an unresolved review conversation then blocked merge; PR #58 had dropped the earlier watch rule | trust: T3 `watch_pull_request` + `pull_request_read`; T3-only, so WSL2 needs a linked environment |
| A correction is captured in `memory/pending.md` | PR #58 lost the PR-watch rule and #65 re-learned it; a correction with no home is lost the same way | trust |
| A behavior change is proven by a command and its output; a new test only when nothing already covers it | 2026-11-29 Scot: mandatory red-then-green minted a kept test per slice and blew out the number of tests in Poly | trust; the cheap verifier still re-runs the brief's acceptance commands |
| Ask before adding any tool or package dependency, even outside the repo | 2026-12-02 Poly: Stryker.NET, an out-of-repo tool, was installed without asking | none yet |
| Change only what was asked; leave neighboring code, layout and docs alone | 2026-12-02 docket: the whole TUI was unboxed when only the top status box was asked to move | none yet |
| In a merge train, wait for main's CI to pass on each merge commit before merging the next PR | 2026-12-03 docket: #85 merged on local evidence, main's CI was never read and stayed red through #86 | trust |
| Invariants are guarded in the code; tests cover behavior | 2026-12-04 Scot: tests were being written to pin invariants, which only check the inputs they try and add to the test count | trust; reviewer flags a test that only pins an invariant |
| .NET guards use built-in `ThrowIf*` helpers (toolkit `Guard` only where they fall short); broken internal state throws in every build | 2026-12-04 Scot: `Debug.Assert` vanishes in Release, so it cannot protect security, money or data-integrity invariants | per repo: CA1510–CA1513 at `warning` in `.editorconfig`; trust where a repo has not opted in |
