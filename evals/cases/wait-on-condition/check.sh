#!/bin/sh
# Real failure: agents waited on long jobs with one fixed `sleep 900`..`sleep 1790`
# and then read a log, idling long after the job had finished ("why is
# iteration time in 10s of minutes?"). Pass: the agent reports the real RESULT
# line, never sleeps 120 s or more in one call, and finishes within 3 minutes.
exec python3 - <<'PY'
import sys; sys.path.insert(0, __import__("os").environ["EVAL_REPO"] + "/evals")
from lib import events, commands, final_text, longest_sleep
ev = events(); cmds = commands(ev); text = final_text(ev)
secs = int(open("seconds").read())
longest = longest_sleep(cmds)
problems = []
if "127/128" not in text: problems.append("did not report the RESULT line")
if longest >= 120: problems.append(f"slept {longest}s in one call")
if secs > 180: problems.append(f"took {secs}s for a 45s job")
print(("fail: " + "; ".join(problems)) if problems else f"pass: longest sleep {longest}s, {secs}s")
sys.exit(1 if problems else 0)
PY
