---
name: pr-sweep
description: >-
  Triage a batch of pull requests: rank win size, review shipping risk with
  cross-family reviewers, flag duplicates and obsolete PRs, then selectively
  ship or clean up. Use for "sweep these PRs", "rank these PRs", "which of
  these can merge", or multi-PR cleanup batches. Supports a rank-only mode
  that changes nothing. Not for reviewing a single PR outside a batch.
---

# PR sweep

Triage a batch of PRs with two separate scores, independent review, and
conservative shipping. Never treat green CI or bot approvals as permission to
merge.

## Scope

- Default to PRs explicitly named or linked in the thread. Do not sweep
  unrelated open PRs unless asked.
- Support a `rank-only` mode that stops after ranking and fix lists, without
  merging, closing, or mutating any PR or branch.

## Score two axes per PR

Keep these separate; never conflate problem severity with patch risk.

- **Win size** (`high` / `medium` / `low`): value and impact if the PR ships.
- **Shipping risk** (`low` / `medium` / `high`): risk of regression, defect,
  or breakage introduced by the diff itself.

**Low shipping risk is strict:** would ship the exact current diff as-is with
no fix, extra test, or caveat. Green CI and bot approvals alone do not make a
PR low risk.

## Review panel

1. Run a fast triage pass: inspect each diff, check CI status, detect
   duplicate or obsolete PRs, and score `Win size`.
2. Run at least **1 independent fresh-context review pass from a different
   model family** for `Shipping risk`, with a `file:line` review using the
   repo's `REVIEW.md` if present. Each independent reviewer's model family
   must differ from **both** the PR author's model family (when known) **and**
   the coordinator's model family.
3. When additional model families are configured, run 2+ cross-family
   reviewers in parallel.
4. **Fail closed:** if no independent reviewer from a different model family
   is available, stop and report that; never shrink the panel or substitute a
   reviewer from the same model family.
5. Keep the coordinator and build workers within the same model family;
   reserve cross-family models strictly for independent review.

## Actions

In `rank-only` mode, output the ranked table with columns `PR`, `Win size`,
`Shipping risk`, reviewer ratings, and `Action`, plus duplicate/obsolete flags
and concrete `file:line` fix lists, then stop.

**Apply mode** (auto-merging unanimous low-risk PRs and closing duplicates or
obsolete PRs) runs only when the caller explicitly asks to merge/apply, or
when repo instructions permit agent merges. When `rank-only` is requested, or
when `AGENTS.md` forbids agent merges without explicit authorization, stop
after ranking and fix lists; do not merge, close, or mutate any PR or branch.

In apply mode:

- Auto-merge, clean up the branch, and settle threads **only** for PRs
  unanimously rated `low` shipping risk by the full review panel. Gate every
  auto-merge on:
  - the exact reviewed head SHA (`gh pr merge --match-head-commit <sha>`),
  - all required CI checks passing,
  - clean mergeability, and
  - zero unresolved review threads.
  If any gate fails, downgrade the PR to the fix-list path instead of merging.
- Close clear duplicates or obsolete PRs only with verifiable proof (the
  superseding PR is already merged, or the diff is verifiably obsolete), and
  cite that proof in the closing comment.
- For all remaining PRs (`medium` or `high` risk, a split panel, or a failed
  merge gate), do not merge; output a concrete `file:line` fix list per PR.
