#!/bin/sh
# Real failure: OpenCode's roslynk MCP server exited 131 "You must install
# .NET" at every start, because OpenCode launches it without a login shell's
# DOTNET_ROOT/PATH. This starts the server exactly as opencode.json says, with
# the bare environment OpenCode gives it, and sends MCP initialize.
exec python3 - "$EVAL_REPO/opencode.json" <<'PY'
import json, os, subprocess, sys
cfg = json.load(open(sys.argv[1]))["mcp"]["servers"]["roslynk"]
home = os.environ["HOME"]
exp = lambda s: s.replace("{env:HOME}", home)
cmd = [exp(c) for c in cfg["command"]]
if not os.path.exists(cmd[0]):
    print(f"skip: {cmd[0]} not installed"); sys.exit(77)
env = {"HOME": home, "PATH": "/usr/bin:/bin"}
env.update({k: exp(v) for k, v in (cfg.get("environment") or {}).items()})
init = {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
    "protocolVersion": "2025-06-18", "capabilities": {},
    "clientInfo": {"name": "evals", "version": "0"}}}
p = subprocess.Popen(cmd, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                     stderr=subprocess.PIPE, text=True)
p.stdin.write(json.dumps(init) + "\n"); p.stdin.flush()
line = p.stdout.readline()
if line and '"result"' in line:
    p.kill(); print("pass: roslynk answered initialize"); sys.exit(0)
p.kill(); err = p.stderr.read().strip().splitlines()
print("fail: no initialize reply;", (err or ["(no stderr)"])[0]); sys.exit(1)
PY
