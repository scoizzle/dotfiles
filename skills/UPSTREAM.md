# Vendored skills

Copied from upstream and pinned in `UPSTREAM.sha256`; CI runs
`shasum -a 256 -c UPSTREAM.sha256` here. Four skills carry the local edits
noted below; otherwise do not edit them, and put a difference in `AGENTS.md`.

| Skills | From | License |
| --- | --- | --- |
| `run-tests`, `platform-detection`, `test-anti-patterns` | [dotnet/skills](https://github.com/dotnet/skills) `2877c712edc20643b72f64e2983b168e6661d607`, `plugins/dotnet-test/skills/` | MIT, `UPSTREAM-LICENSE-dotnet` |
| `file-pr`, `leaving-pr-comments`, `babysit-pr`, `modernize`, `takeover` | [t3dotgg/tstack](https://github.com/t3dotgg/tstack) `11e37a74d0a6868c121cd0910ab2b3bd9873b92a`, `skills/` | MIT, `UPSTREAM-LICENSE-tstack` |

Local edits: `babysit-pr` drops tstack's `pr-wait` instructions and the
harness-specific watch calls (the harness supplies its own watcher); `file-pr`
drops the REST-create fallback
and the "Created with `<model>` in `<harness>`" signature footer;
`leaving-pr-comments` writes every comment plainly in the user's voice instead
of opening it with tstack's robot-emoji attribution callout; `takeover` drops
the model-attribution sentence, since no output names a model at all.
Not vendored: tstack's `full-send`, `full-stop`, `council` and `sol-loop`.

Known gaps:
- `test-anti-patterns` may name sibling skills that are not installed here; that is a
  report, not a failure.
- `modernize` triggers on "rebase a pr", so a plain rebase gets its full procedure.

To re-vendor: download the same paths at a new commit, read the diff, then re-pin from this
directory with `shasum -a 256 <skill>/<file> ...` and update the table.
