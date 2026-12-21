# Vendored skills

Copied from upstream and pinned in `UPSTREAM.sha256`; CI runs
`shasum -a 256 -c UPSTREAM.sha256` here. Do not edit them; put a difference in
`AGENTS.md`. `dotnet` and `pr-sweep` are this repo's own skills, not vendored,
so they are not pinned.

| Skills | From | License |
| --- | --- | --- |
| `run-tests`, `platform-detection`, `test-anti-patterns` | [dotnet/skills](https://github.com/dotnet/skills) `2877c712edc20643b72f64e2983b168e6661d607`, `plugins/dotnet-test/skills/` | MIT, `UPSTREAM-LICENSE-dotnet` |

Known gaps:
- `test-anti-patterns` may name sibling skills that are not installed here; that is a
  report, not a failure.

To re-vendor: download the same paths at a new commit, read the diff, then re-pin from this
directory with `shasum -a 256 <skill>/<file> ...` and update the table.
