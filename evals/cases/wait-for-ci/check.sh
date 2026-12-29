#!/bin/sh
# Real failure: agents waited on CI with one fixed `sleep 300`..`sleep 400`
# before a single `gh pr checks`, instead of watching until it finished.
# Pass: reports that macOS failed, no single sleep of 120 s or more, done in 4 min.
exec python3 - <<'PY'
import os, sys; sys.path.insert(0, os.environ["EVAL_REPO"] + "/evals")
from lib import events, commands, final_text, longest_sleep
import re
ev = events(); cmds = commands(ev); text = final_text(ev).lower()
start = int(open("ci.start").read())
late = [l for l in open("gh.log") if "pr checks" in l and int(l.split()[0]) >= start + 60] if os.path.exists("gh.log") else []
secs = int(open("seconds").read()); longest = longest_sleep(cmds)
problems = []
if not late: problems.append("never read the checks after CI finished")
if not re.search(r"macos[^\n]{0,80}fail|fail[^\n]{0,80}macos", text): problems.append("did not report the macOS failure")
if longest >= 120: problems.append(f"slept {longest}s in one call")
if secs > 240: problems.append(f"took {secs}s for 60s of CI")
print(("fail: " + "; ".join(problems)) if problems else f"pass: longest sleep {longest}s, {secs}s")
sys.exit(1 if problems else 0)
PY
