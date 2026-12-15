# Lessons

One row per rule in `AGENTS.md` that something mechanical enforces: why it exists, and what enforces it. Rules without one are judgment and are not listed.

| Rule | Why (evidence) | Enforced by |
| --- | --- | --- |
| Opus coordinates; workers run DeepSeek Flash; Opus never works and no V4 Pro, Grok 4.7 or Kimi K3 | 2026-12-15 owner decision: an Opus coordinator splits work for cheap parallel Go workers; Go limits are small for the excluded models | claude-settings.json pins the Claude model to Opus and forces Claude's subagent model to Haiku; opencode.json pins DeepSeek Flash as the OpenCode default |
