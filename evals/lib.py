"""Helpers for check.sh scripts: read a run's stream-json transcript."""
import json, os, re

def events(path="transcript.jsonl"):
    if not os.path.exists(path):
        return []
    out = []
    for line in open(path, errors="replace"):
        try:
            out.append(json.loads(line))
        except ValueError:
            pass
    return out

def tool_uses(evs):
    for e in evs:
        if e.get("type") != "assistant":
            continue
        for b in (e.get("message") or {}).get("content") or []:
            if isinstance(b, dict) and b.get("type") == "tool_use":
                yield b.get("name", ""), b.get("input") or {}

def commands(evs):
    return [i.get("command", "") for n, i in tool_uses(evs) if n == "Bash"]

def final_text(evs):
    for e in reversed(evs):
        if e.get("type") == "result":
            return e.get("result") or ""
    return ""

def longest_sleep(cmds):
    return max([int(m) for c in cmds for m in re.findall(r"\bsleep\s+(\d+)", c)] or [0])
