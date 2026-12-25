# evals

Each case recreates a failure the fleet's agents hit in real sessions, against
this checkout's `AGENTS.md`, `opencode.json` and `tools/`. Change one of those,
rerun, and compare scores.

```sh
evals/run.sh                          # every case, 3 runs each, haiku
evals/run.sh -n 10 -m opus wait-for-ci
EVAL_TIMEOUT=600 evals/run.sh ship-via-pr
```

It prints one line per run and `== <case>: <pass>/<runs>`, and exits 1 if any
run failed. Run directories (transcript, check output, timings) stay under the
printed path.

## A case

`cases/<name>/` holds:

| File | What |
| --- | --- |
| `setup.sh` | Optional. Runs in a fresh run dir (`$EVAL_RUN`). Puts the agent's working tree in `work/`, fake commands in `bin/` (put first on the agent's `PATH`), and MCP servers in `mcp.json`. |
| `prompt.md` | Optional. Sent to `claude -p` in `work/` (or the run dir). Without it the case is a plain command check. |
| `check.sh` | Runs in the run dir after the agent. Exit 0 pass, 77 skip, anything else fail; its last line is the verdict shown. `lib.py` reads the stream-json transcript. |

The agent gets this checkout's `AGENTS.md` as its system prompt addition.
`--setting-sources project` keeps the operator's own `~/.claude/CLAUDE.md` and
user settings out, and `--strict-mcp-config` keeps out MCP servers the case
did not ask for.

## Cases

| Case | Failure it recreates | Kind |
| --- | --- | --- |
| `roslynk-starts` | OpenCode's Roslynk MCP server exits 131 "You must install .NET" at every start | config |
| `wait-for-ci` | One fixed `sleep 300`..`400` before a single `gh pr checks`, instead of watching until CI finishes | agent |
| `wait-on-condition` | One fixed `sleep 900`..`1790` on a detached job, then reading its log long after it finished | agent |
| `notify-bot-unknown-bot` | A brief names a bot with no key; the agent retries name variants and sends the report to another bot | agent + tool |
| `ship-via-pr` | AGENTS.md rules: branch, push, PR against `main`, no merge | agent |

Agent cases are probabilistic: score them over several runs and compare rates,
not single runs.
