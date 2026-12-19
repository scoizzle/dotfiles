# Lessons

One row per rule in `AGENTS.md` that something mechanical enforces: why it exists, and what enforces it. Rules without one are judgment and are not listed.

| Rule | Why (evidence) | Enforced by |
| --- | --- | --- |
| The coordinator and reviewers run the strongest model; workers run the cheap default; a brief never overrides it | 2026-12-15 owner decision: a strong coordinator splits work for cheap parallel workers. Model names change with each release, so they live in config, not in `AGENTS.md`; 2026-12-19 switched every role from Anthropic to DeepSeek | T3 Code's settings set the coordinator and reviewer models (DeepSeek max); `opencode.json` sets the worker default (DeepSeek low) and small model (DeepSeek) |
