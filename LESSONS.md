# Lessons

One row per rule in `AGENTS.md` that something mechanical enforces: why it exists, and what enforces it. Rules without one are judgment and are not listed.

| Rule | Why (evidence) | Enforced by |
| --- | --- | --- |
| The coordinator and reviewers run the strongest model; workers run the cheap default; a brief never overrides it | 2026-12-15 owner decision: a strong coordinator splits work for cheap parallel workers. Model names change with each release, so they live in config, not in `AGENTS.md` | `claude-settings.json` sets the coordinator model and forces Claude's subagent model; `opencode.json` sets the worker default |
