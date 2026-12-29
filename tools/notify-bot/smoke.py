#!/usr/bin/env python3
"""Smoke-test a published notify-bot binary.

Usage: python smoke.py <directory containing notify-bot[.exe]>

Runs the MCP handshake from a directory with a hostile .csproj and global.json,
starts several servers concurrently, and round-trips fake credentials through
the platform store (Credential Manager on Windows, the 0600 file elsewhere). No real
webhook is contacted.
"""

import json
import os
import socketserver
import stat
import subprocess
import sys
import tempfile
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

OUT = Path(sys.argv[1]).resolve()
BIN = OUT / ("notify-bot.exe" if os.name == "nt" else "notify-bot")
if not BIN.is_file():
    sys.exit(f"binary not found: {BIN}")

BASE_ENV = {k: v for k, v in os.environ.items() if not k.startswith("GROKBOT_")}
BASE_ENV["DOTNET_NOLOGO"] = "1"


def read_line(proc, timeout=120):
    box = {}

    def run():
        box["line"] = proc.stdout.readline()

    thread = threading.Thread(target=run, daemon=True)
    thread.start()
    thread.join(timeout)
    if thread.is_alive():
        proc.kill()
        raise AssertionError("timed out waiting for a response")
    return box.get("line", b"").decode()


def send(proc, message):
    proc.stdin.write((json.dumps(message) + "\n").encode())
    proc.stdin.flush()


def start(cwd, extra_env=None):
    env = dict(BASE_ENV)
    env.update(extra_env or {})
    return subprocess.Popen(
        [str(BIN)],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        cwd=cwd,
        env=env,
    )


def handshake(proc):
    send(proc, {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
        "protocolVersion": "2025-06-18", "capabilities": {},
        "clientInfo": {"name": "smoke", "version": "1"}}})
    init = json.loads(read_line(proc))
    assert init.get("id") == 1, init
    send(proc, {"jsonrpc": "2.0", "method": "notifications/initialized"})
    return init


def stop(proc):
    try:
        proc.stdin.close()
    except Exception:
        pass
    try:
        proc.wait(timeout=30)
    except subprocess.TimeoutExpired:
        proc.kill()


def tools_list(cwd, extra_env=None):
    proc = start(cwd, extra_env)
    try:
        handshake(proc)
        send(proc, {"jsonrpc": "2.0", "id": 2, "method": "tools/list"})
        result = json.loads(read_line(proc))
        names = [tool["name"] for tool in result["result"]["tools"]]
        assert "notify_bot" in names, names
        return result["result"]["tools"][0]
    finally:
        stop(proc)


def tool_call(extra_env, arguments, cwd=None):
    # Forget earlier requests, so Listener.seen[-1] is this call's request or
    # raises IndexError when the binary sent none.
    Listener.seen.clear()
    proc = start(cwd, extra_env)
    try:
        handshake(proc)
        send(proc, {"jsonrpc": "2.0", "id": 2, "method": "tools/call",
                    "params": {"name": "notify_bot", "arguments": arguments}})
        result = json.loads(read_line(proc))
        return result["result"]["content"][0]["text"]
    finally:
        stop(proc)


def cli(args, stdin_text=None, extra_env=None):
    env = dict(BASE_ENV)
    env.update(extra_env or {})
    return subprocess.run([str(BIN), *args], input=stdin_text, text=True,
                          capture_output=True, env=env, timeout=120)


class LoopbackServer(ThreadingHTTPServer):
    # HTTPServer.server_bind names the server with socket.getfqdn, a reverse
    # DNS lookup of 127.0.0.1 that stalls about 35 seconds on GitHub's macOS
    # runners. Nothing here reads the name, so bind without the lookup.
    def server_bind(self):
        socketserver.TCPServer.server_bind(self)
        self.server_name, self.server_port = self.server_address[:2]


class Listener(BaseHTTPRequestHandler):
    seen = []

    def do_POST(self):
        length = int(self.headers.get("Content-Length", 0))
        body = self.rfile.read(length).decode()
        type(self).seen.append({"path": self.path,
                                "authorization": self.headers.get("Authorization"),
                                "body": body})
        try:
            summary = json.loads(body).get("summary") if body else None
        except ValueError:
            summary = None
        # A stored credential can only hold one URL, so these markers select the
        # echo form from the request body. The first echoes the header as sent,
        # the second the key alone, and the third a pasted header line.
        if summary in ("__echo-full", "__echo-key", "__echo-pasted"):
            auth = self.headers.get("Authorization") or ""
            parts = auth.split(None, 1)
            key = parts[1] if len(parts) == 2 else auth
            text = {
                "__echo-full": f"denied {auth}",
                "__echo-key": f"key={key}",
                "__echo-pasted": f"Authorization: Bearer {key}",
            }[summary]
            self.send_response(401)
            self.end_headers()
            self.wfile.write(text.encode())
            return
        if self.path == "/redirect":
            self.send_response(302)
            self.send_header("Location", "/hook")
            self.end_headers()
            return
        if self.path == "/echo":
            self.send_response(401)
            self.end_headers()
            self.wfile.write(f"denied {self.headers.get('Authorization')}".encode())
            return
        if self.path == "/echo-key":
            # Echo only the key, so a test fails unless the key itself, not just
            # the whole header, is redacted.
            auth = self.headers.get("Authorization") or ""
            parts = auth.split(None, 1)
            key = parts[1] if len(parts) == 2 else auth
            self.send_response(401)
            self.end_headers()
            self.wfile.write(f"key={key}".encode())
            return
        self.send_response(200)
        self.end_headers()
        self.wfile.write(b"ok")

    def log_message(self, *args):
        pass


def main():
    server = LoopbackServer(("127.0.0.1", 0), Listener)
    port = server.server_address[1]
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    hook = f"http://127.0.0.1:{port}/hook"

    with tempfile.TemporaryDirectory() as temp:
        hostile = Path(temp) / "hostile"
        hostile.mkdir()
        (hostile / "unrelated.csproj").write_text("<Project Sdk=\"Microsoft.NET.Sdk\"></Project>")
        (hostile / "global.json").write_text(
            '{"sdk":{"version":"99.0.100","rollForward":"latestFeature","allowPrerelease":true}}')

        tool = tools_list(hostile)
        print("tools/list:", tool["name"])

        # Start them all first, so the handshakes really overlap.
        concurrent = [start(hostile) for _ in range(4)]
        try:
            for proc in concurrent:
                handshake(proc)
        finally:
            for proc in concurrent:
                stop(proc)
        print("concurrent starts: 4 passed")

        # Bot selection with no explicit name: configured default, only
        # configured bot, GROKBOT_BOT, and the clear failure when several bots
        # exist and nothing chooses one. XDG_CONFIG_HOME isolates Unix; Windows
        # Credential Manager is shared, so only run there in CI, where the
        # runner is disposable.
        unix_file = os.name != "nt"
        can_isolate_resolution = unix_file or os.environ.get("CI", "").lower() == "true"

        def env_suffix(name):
            return "".join(c.upper() if c.isalnum() else "_" for c in name)

        if can_isolate_resolution:
            resolution_home = Path(temp) / "resolution-config"
            resolution_home.mkdir()
            resolution_env = ({"XDG_CONFIG_HOME": str(resolution_home)}
                              if unix_file else {})
            alpha = f"alpha-{uuid.uuid4().hex[:8]}"
            beta = f"beta-{uuid.uuid4().hex[:8]}"
            alpha_auth = "FAKE-ALPHA-TOKEN-123456"
            beta_auth = "FAKE-BETA-TOKEN-123456"
            alpha_url_var = f"GROKBOT_WEBHOOK_URL_{env_suffix(alpha)}"
            alpha_auth_var = f"GROKBOT_WEBHOOK_AUTH_{env_suffix(alpha)}"
            beta_url_var = f"GROKBOT_WEBHOOK_URL_{env_suffix(beta)}"
            beta_auth_var = f"GROKBOT_WEBHOOK_AUTH_{env_suffix(beta)}"
            store_source = "file " if unix_file else "Windows Credential Manager"

            def cleanup_resolution():
                for name in (alpha, beta):
                    cli(["clear-key", "--bot", name], None, resolution_env)
                cli(["clear-default"], None, resolution_env)

            cleanup_resolution()
            try:
                # The first set-key on an empty machine sets the configured default.
                saved = cli(["set-key", "--bot", alpha], f"{hook}\n{alpha_auth}\n",
                            resolution_env)
                assert saved.returncode == 0, saved.stderr
                shown = cli(["show-config"], None, resolution_env)
                assert shown.returncode == 0, shown.stderr
                assert alpha in shown.stdout, shown.stdout
                assert "selected by: configured default" in shown.stdout, shown.stdout
                assert alpha_auth not in shown.stdout and hook not in shown.stdout
                reply = tool_call(resolution_env,
                                  {"status": "done", "summary": "configured default"},
                                  hostile)
                assert "HTTP 200" in reply, reply
                print("first set-key sets configured default: passed")

                # With the default cleared, the only configured bot is selected.
                cleared = cli(["clear-default"], None, resolution_env)
                assert cleared.returncode == 0, cleared.stderr
                shown = cli(["show-config"], None, resolution_env)
                assert shown.returncode == 0, shown.stderr
                assert alpha in shown.stdout, shown.stdout
                assert "selected by: only configured bot" in shown.stdout, shown.stdout
                reply = tool_call(resolution_env, {"status": "done", "summary": "only bot"},
                                  hostile)
                assert "HTTP 200" in reply, reply
                print("only configured bot selected: passed")

                if unix_file:
                    # A backup next to a real credential is not a second bot.
                    config_dir = resolution_home / "grokbot"
                    backup = config_dir / f"{alpha}.bak.json"
                    backup.write_text((config_dir / f"{alpha}.json").read_text())
                    try:
                        shown = cli(["show-config"], None, resolution_env)
                        assert shown.returncode == 0, shown.stderr
                        assert "selected by: only configured bot" in shown.stdout, \
                            shown.stdout
                    finally:
                        backup.unlink()
                    print("backup credential file ignored: passed")

                # The selected bot's own suffixed variables beat its stored
                # credential, for the only bot and for the configured default.
                suffixed_alpha = "FAKE-SUFFIXED-ALPHA-123456"
                alpha_env = dict(resolution_env, **{
                    alpha_url_var: hook, alpha_auth_var: suffixed_alpha})
                shown = cli(["show-config"], None, alpha_env)
                assert shown.returncode == 0, shown.stderr
                assert alpha_url_var in shown.stdout, shown.stdout
                assert suffixed_alpha not in shown.stdout and hook not in shown.stdout
                reply = tool_call(alpha_env, {"status": "done", "summary": "suffixed only"},
                                  hostile)
                assert "HTTP 200" in reply, reply
                assert Listener.seen[-1]["authorization"] == \
                    f"Bearer {suffixed_alpha}", Listener.seen[-1]

                assert cli(["set-default", alpha], None, resolution_env).returncode == 0
                shown = cli(["show-config"], None, alpha_env)
                assert shown.returncode == 0, shown.stderr
                assert "selected by: configured default" in shown.stdout, shown.stdout
                assert alpha_url_var in shown.stdout, shown.stdout
                reply = tool_call(alpha_env, {"status": "done", "summary": "suffixed default"},
                                  hostile)
                assert "HTTP 200" in reply, reply
                assert Listener.seen[-1]["authorization"] == \
                    f"Bearer {suffixed_alpha}", Listener.seen[-1]
                print("suffixed variables on only/default bot: passed")

                # Adding a second bot to a single-bot machine with no default
                # pins the previous only bot, so bare calls keep working.
                assert cli(["clear-default"], None, resolution_env).returncode == 0
                saved = cli(["set-key", "--bot", beta], f"{hook}\n{beta_auth}\n",
                            resolution_env)
                assert saved.returncode == 0, saved.stderr
                shown = cli(["show-config"], None, resolution_env)
                assert shown.returncode == 0, shown.stderr
                assert alpha in shown.stdout, shown.stdout
                assert "selected by: configured default" in shown.stdout, shown.stdout
                print("second bot pins previous only bot: passed")

                # With that pinned default cleared, two bots are ambiguous:
                # fail closed, names only.
                assert cli(["clear-default"], None, resolution_env).returncode == 0
                ambiguous = cli(["show-config"], None, resolution_env)
                assert ambiguous.returncode != 0, ambiguous.stdout
                assert "no bot selected" in ambiguous.stderr, ambiguous.stderr
                assert alpha in ambiguous.stderr and beta in ambiguous.stderr, ambiguous.stderr
                assert "2 bots are configured" in ambiguous.stderr, ambiguous.stderr
                assert "set-default" in ambiguous.stderr, ambiguous.stderr
                assert alpha_auth not in ambiguous.stderr and beta_auth not in ambiguous.stderr
                assert hook not in ambiguous.stderr
                ambiguous_reply = tool_call(resolution_env,
                                            {"status": "done", "summary": "ambiguous"},
                                            hostile)
                assert "notify_bot failed:" in ambiguous_reply, ambiguous_reply
                assert alpha in ambiguous_reply and beta in ambiguous_reply, ambiguous_reply
                assert alpha_auth not in ambiguous_reply and beta_auth not in ambiguous_reply
                print("two bots with no default fail closed: passed")

                # set-default chooses one, and rejects an unknown name.
                chosen = cli(["set-default", alpha], None, resolution_env)
                assert chosen.returncode == 0, chosen.stderr
                shown = cli(["show-config"], None, resolution_env)
                assert shown.returncode == 0, shown.stderr
                assert alpha in shown.stdout, shown.stdout
                assert "selected by: configured default" in shown.stdout, shown.stdout
                unknown = cli(["set-default", f"unknown-{uuid.uuid4().hex[:8]}"], None,
                              resolution_env)
                assert unknown.returncode != 0, unknown.stdout
                assert "not configured" in unknown.stderr, unknown.stderr
                print("configured default used and unknown rejected: passed")

                if unix_file:
                    # A corrupt configured default must fail closed, naming that
                    # file, not silently fall through to another bot.
                    config_dir = resolution_home / "grokbot"
                    alpha_path = config_dir / f"{alpha}.json"
                    saved_alpha = alpha_path.read_text()
                    alpha_path.write_text("{not json")
                    try:
                        corrupt = cli(["show-config"], None, resolution_env)
                        assert corrupt.returncode != 0, corrupt.stdout
                        assert alpha in corrupt.stderr, corrupt.stderr
                        corrupt_reply = tool_call(
                            resolution_env,
                            {"status": "done", "summary": "corrupt default"},
                            hostile)
                        assert "notify_bot failed:" in corrupt_reply, corrupt_reply
                        assert alpha in corrupt_reply, corrupt_reply
                        assert "bot: beta" not in corrupt.stdout, corrupt.stdout
                    finally:
                        alpha_path.write_text(saved_alpha)
                        os.chmod(alpha_path, 0o600)
                    print("corrupt configured default fails closed: passed")

                # GROKBOT_BOT selects a non-default bot. The machine-level
                # variables must not be used for it: its stored credential wins.
                machine_token = "FAKE-MACHINE-TOKEN-123456"
                non_default_env = dict(resolution_env, GROKBOT_BOT=beta,
                                       GROKBOT_WEBHOOK_URL=hook,
                                       GROKBOT_WEBHOOK_AUTH=machine_token)
                shown = cli(["show-config"], None, non_default_env)
                assert shown.returncode == 0, shown.stderr
                assert beta in shown.stdout, shown.stdout
                assert "selected by: GROKBOT_BOT" in shown.stdout, shown.stdout
                assert store_source in shown.stdout, shown.stdout
                assert machine_token not in shown.stdout and hook not in shown.stdout
                reply = tool_call(non_default_env,
                                  {"status": "done", "summary": "non-default bot"},
                                  hostile)
                assert "HTTP 200" in reply, reply
                assert Listener.seen[-1]["authorization"] == f"Bearer {beta_auth}", \
                    Listener.seen[-1]
                print("machine vars not used for non-default GROKBOT_BOT: passed")

                # GROKBOT_BOT's own suffixed variables are still used first.
                suffixed_beta = "FAKE-SUFFIXED-BETA-123456"
                beta_env = dict(resolution_env, GROKBOT_BOT=beta, **{
                    beta_url_var: hook, beta_auth_var: suffixed_beta})
                shown = cli(["show-config"], None, beta_env)
                assert shown.returncode == 0, shown.stderr
                assert beta_url_var in shown.stdout, shown.stdout
                assert suffixed_beta not in shown.stdout and hook not in shown.stdout
                reply = tool_call(beta_env, {"status": "done", "summary": "suffixed beta"},
                                  hostile)
                assert "HTTP 200" in reply, reply
                assert Listener.seen[-1]["authorization"] == \
                    f"Bearer {suffixed_beta}", Listener.seen[-1]
                print("suffixed variables via GROKBOT_BOT: passed")

                # An explicit --bot overrides GROKBOT_BOT.
                shown = cli(["show-config", "--bot", alpha], None,
                            dict(resolution_env, GROKBOT_BOT=beta))
                assert shown.returncode == 0, shown.stderr
                assert alpha in shown.stdout, shown.stdout
                assert "selected by: explicit --bot" in shown.stdout, shown.stdout
                print("explicit bot overrides GROKBOT_BOT: passed")

                # An invalid GROKBOT_BOT fails closed and names the variable.
                bad_env = cli(["show-config"], None,
                              dict(resolution_env, GROKBOT_BOT="bad name!"))
                assert bad_env.returncode != 0, bad_env.stdout
                assert "GROKBOT_BOT" in bad_env.stderr, bad_env.stderr
                print("invalid GROKBOT_BOT rejected: passed")

                # A configured default for a removed bot is ignored with a note,
                # and the remaining single bot is selected.
                assert cli(["set-default", beta], None, resolution_env).returncode == 0
                assert cli(["clear-key", "--bot", beta], None,
                           resolution_env).returncode == 0
                shown = cli(["show-config"], None, resolution_env)
                assert shown.returncode == 0, shown.stderr
                assert alpha in shown.stdout, shown.stdout
                assert "selected by: only configured bot" in shown.stdout, shown.stdout
                assert "not configured; ignored" in shown.stdout, shown.stdout
                print("stale configured default ignored: passed")

                # An empty GROKBOT_BOT is unset, not an error.
                shown = cli(["show-config"], None, dict(resolution_env, GROKBOT_BOT=""))
                assert shown.returncode == 0, shown.stderr
                assert alpha in shown.stdout, shown.stdout
                assert "selected by: only configured bot" in shown.stdout, shown.stdout
                print("empty GROKBOT_BOT treated as unset: passed")

                # set-key with no bot and redirected stdin must not guess a name.
                redirect_failed = cli(["set-key"], f"{hook}\nFAKE-NO-BOT-123456\n",
                                      resolution_env)
                assert redirect_failed.returncode != 0, redirect_failed.stdout
                assert "--bot" in redirect_failed.stderr, redirect_failed.stderr
                print("set-key without a bot and redirected stdin fails: passed")

                # Names the bot listing ignores are rejected before any write.
                for reserved in ("ci.bak", ".hidden"):
                    rejected_name = cli(["set-key", "--bot", reserved],
                                        f"{hook}\nFAKE-RESERVED-123456\n",
                                        resolution_env)
                    assert rejected_name.returncode != 0, rejected_name.stdout
                    assert "reserved" in rejected_name.stderr, rejected_name.stderr
                    default_rejected = cli(["set-default", reserved], None,
                                           resolution_env)
                    assert default_rejected.returncode != 0, default_rejected.stdout
                    assert "reserved" in default_rejected.stderr, \
                        default_rejected.stderr
                print("reserved bot names rejected: passed")
            finally:
                cleanup_resolution()

            # No bots and no environment credentials: a clear, actionable error.
            empty_home = Path(temp) / "empty-config"
            empty_home.mkdir()
            empty_env = {"XDG_CONFIG_HOME": str(empty_home)} if unix_file else {}
            cli(["clear-default"], None, empty_env)
            none = cli(["show-config"], None, empty_env)
            assert none.returncode != 0, none.stdout
            assert "no bots are configured" in none.stderr, none.stderr
            assert "set-key" in none.stderr, none.stderr
            print("no bots configured error: passed")

            # Environment credentials with no bot name still work, without
            # leaking, and an explicit bot on an env-only machine still reads
            # the machine-level variables.
            env_token = "FAKE-ENV-ONLY-123456"
            env_only = dict(empty_env, GROKBOT_WEBHOOK_URL=hook,
                            GROKBOT_WEBHOOK_AUTH=env_token)
            shown = cli(["show-config"], None, env_only)
            assert shown.returncode == 0, shown.stderr
            assert "selected by: environment variables" in shown.stdout, shown.stdout
            assert "no bot name" in shown.stdout, shown.stdout
            assert env_token not in shown.stdout and hook not in shown.stdout
            reply = tool_call(env_only, {"status": "done", "summary": "env only"}, hostile)
            assert "HTTP 200" in reply, reply

            gamma = f"gamma-{uuid.uuid4().hex[:8]}"
            shown = cli(["show-config", "--bot", gamma], None, env_only)
            assert shown.returncode == 0, shown.stderr
            assert gamma in shown.stdout, shown.stdout
            assert "selected by: explicit --bot" in shown.stdout, shown.stdout
            assert "environment variables GROKBOT_WEBHOOK_URL" in shown.stdout, shown.stdout
            assert env_token not in shown.stdout and hook not in shown.stdout
            reply = tool_call(env_only, {"status": "done", "summary": "explicit env-only",
                                         "bot": gamma}, hostile)
            assert "HTTP 200" in reply, reply
            assert Listener.seen[-1]["authorization"] == f"Bearer {env_token}", \
                Listener.seen[-1]
            print("environment-only selection and explicit bot: passed")

            if unix_file:
                # A listing failure is not fatal when the machine-level
                # variables already select a credential.
                blocked = Path(temp) / "blocked-config" / "grokbot"
                blocked.mkdir(parents=True)
                os.chmod(blocked, 0)
                try:
                    blocked_env = dict(empty_env, XDG_CONFIG_HOME=str(blocked.parent),
                                       GROKBOT_WEBHOOK_URL=hook,
                                       GROKBOT_WEBHOOK_AUTH=env_token)
                    shown = cli(["show-config"], None, blocked_env)
                    assert shown.returncode == 0, shown.stderr
                    assert "selected by: environment variables" in shown.stdout, \
                        shown.stdout
                    assert "could not list" not in shown.stderr, shown.stderr

                    # An explicit bot, and GROKBOT_BOT, fall back to the
                    # machine-level vars after the unreadable store.
                    shown = cli(["show-config", "--bot", gamma], None, blocked_env)
                    assert shown.returncode == 0, shown.stderr
                    assert "selected by: explicit --bot" in shown.stdout, shown.stdout
                    assert "environment variables GROKBOT_WEBHOOK_URL" in shown.stdout, \
                        shown.stdout
                    shown = cli(["show-config"], None,
                                dict(blocked_env, GROKBOT_BOT=gamma))
                    assert shown.returncode == 0, shown.stderr
                    assert "selected by: GROKBOT_BOT" in shown.stdout, shown.stdout
                    assert "environment variables GROKBOT_WEBHOOK_URL" in shown.stdout, \
                        shown.stdout
                finally:
                    os.chmod(blocked, 0o700)
                print("unreadable config dir does not break env-only selection: passed")
        else:
            print("bot resolution tests skipped: Windows outside CI")

        bot = f"smoke-{uuid.uuid4().hex[:10]}"
        auth = "Bearer " + "Z" * 540
        config_home = Path(temp) / "config"
        config_home.mkdir()
        file_env = {"XDG_CONFIG_HOME": str(config_home)} if unix_file else {}
        auto_default_changed = False

        try:
            stored = cli(["set-key", "--bot", bot], f"{hook}\n{auth}\n", file_env)
            assert stored.returncode == 0, stored.stderr
            # Remember a default this test created or re-pinned, so a real
            # Windows Credential Manager default is restored on cleanup.
            auto_default_changed = "configured default bot:" in stored.stdout

            # A second write must update the existing item rather than fail.
            auth = "Bearer " + "Y" * 540
            updated = cli(["set-key", "--bot", bot], f"{hook}\n{auth}\n", file_env)
            assert updated.returncode == 0, updated.stderr

            shown = cli(["show-config", "--bot", bot], None, file_env)
            assert shown.returncode == 0, shown.stderr
            assert bot in shown.stdout and auth not in shown.stdout and hook not in shown.stdout
            source = "file " if unix_file else "Windows Credential Manager"
            assert source in shown.stdout, shown.stdout
            print("credential store:", source.strip())

            reply = tool_call(file_env, {"status": "done", "summary": "smoke", "bot": bot}, hostile)
            assert "HTTP 200" in reply, reply
            assert Listener.seen[-1]["authorization"] == auth, Listener.seen[-1]
            print("stored credential used:", reply)

            # show-config must report the prefix decision from the stored value,
            # without showing that value.
            decisions = [
                ("bare", "FAKE-STORED-BARE-123456",
                 "Authorization: Bearer prefix will be added",
                 "Bearer FAKE-STORED-BARE-123456"),
                ("bearer", "Bearer FAKE-STORED-BEARER-123456",
                 "Authorization: sent as stored",
                 "Bearer FAKE-STORED-BEARER-123456"),
            ]
            for suffix, value, expected, sent in decisions:
                decision_bot = f"{bot}-{suffix}"
                try:
                    saved = cli(["set-key", "--bot", decision_bot],
                                f"{hook}\n{value}\n", file_env)
                    assert saved.returncode == 0, saved.stderr
                    config = cli(["show-config", "--bot", decision_bot], None, file_env)
                    assert config.returncode == 0, config.stderr
                    assert expected in config.stdout, config.stdout
                    assert value not in config.stdout, config.stdout
                    # The header actually sent from the stored value: a bare key
                    # gets the prefix, and a scheme value is unchanged.
                    reply = tool_call(file_env, {"status": "done", "summary": "decision",
                                                 "bot": decision_bot}, hostile)
                    assert "HTTP 200" in reply, reply
                    assert Listener.seen[-1]["authorization"] == sent, Listener.seen[-1]
                finally:
                    cli(["clear-key", "--bot", decision_bot], None, file_env)
            print("show-config Bearer decision: passed")

            # Every accepted pasted form: the header the listener receives,
            # the show-config decision (including the stored label marker), and
            # redaction of the key alone, the header as sent, and a pasted
            # header line.
            forms = [
                ("label-bare", "Authorization: FAKE-LABEL-BARE-123456",
                 "Authorization: Bearer prefix will be added",
                 "FAKE-LABEL-BARE-123456", "Bearer FAKE-LABEL-BARE-123456",
                 "FAKE-LABEL-BARE-123456"),
                ("label-bearer", "Authorization: Bearer FAKE-LABEL-BEARER-123456",
                 "Authorization: sent as stored",
                 "Bearer FAKE-LABEL-BEARER-123456",
                 "Bearer FAKE-LABEL-BEARER-123456", "FAKE-LABEL-BEARER-123456"),
                ("label-tight", "authorization:FAKE-LABEL-TIGHT-123456",
                 "Authorization: Bearer prefix will be added",
                 "FAKE-LABEL-TIGHT-123456", "Bearer FAKE-LABEL-TIGHT-123456",
                 "FAKE-LABEL-TIGHT-123456"),
                ("label-spaced", "AUTHORIZATION : Bearer FAKE-LABEL-SPACE-123456",
                 "Authorization: sent as stored",
                 "Bearer FAKE-LABEL-SPACE-123456",
                 "Bearer FAKE-LABEL-SPACE-123456", "FAKE-LABEL-SPACE-123456"),
                ("quoted-bare", '"FAKE-QUOTED-BARE-123456"',
                 "Authorization: Bearer prefix will be added",
                 "FAKE-QUOTED-BARE-123456", "Bearer FAKE-QUOTED-BARE-123456",
                 "FAKE-QUOTED-BARE-123456"),
                ("single-quoted-bearer", "'Bearer FAKE-SINGLE-BEARER-123456'",
                 "Authorization: sent as stored",
                 "Bearer FAKE-SINGLE-BEARER-123456",
                 "Bearer FAKE-SINGLE-BEARER-123456", "FAKE-SINGLE-BEARER-123456"),
                ("label-quoted-bare", 'Authorization: "FAKE-LABEL-QUOTED-123456"',
                 "Authorization: Bearer prefix will be added",
                 "FAKE-LABEL-QUOTED-123456", "Bearer FAKE-LABEL-QUOTED-123456",
                 "FAKE-LABEL-QUOTED-123456"),
                ("label-quoted-bearer",
                 'Authorization: "Bearer FAKE-LABEL-QUOTED-BEARER-123456"',
                 "Authorization: sent as stored",
                 "Bearer FAKE-LABEL-QUOTED-BEARER-123456",
                 "Bearer FAKE-LABEL-QUOTED-BEARER-123456",
                 "FAKE-LABEL-QUOTED-BEARER-123456"),
                ("label-quoted-key",
                 'Authorization: Bearer "FAKE-LABEL-QUOTED-KEY-123456"',
                 "Authorization: label stripped",
                 "Bearer FAKE-LABEL-QUOTED-KEY-123456",
                 "Bearer FAKE-LABEL-QUOTED-KEY-123456",
                 "FAKE-LABEL-QUOTED-KEY-123456"),
                ("quoted-key-after-bearer", 'Bearer "FAKE-QUOTED-KEY-123456"',
                 "Authorization: sent as stored",
                 "Bearer FAKE-QUOTED-KEY-123456",
                 "Bearer FAKE-QUOTED-KEY-123456", "FAKE-QUOTED-KEY-123456"),
                ("single-quoted-key-after-bearer",
                 "Bearer 'FAKE-SINGLE-QUOTED-KEY-123456'",
                 "Authorization: sent as stored",
                 "Bearer FAKE-SINGLE-QUOTED-KEY-123456",
                 "Bearer FAKE-SINGLE-QUOTED-KEY-123456",
                 "FAKE-SINGLE-QUOTED-KEY-123456"),
            ]
            for suffix, value, decision, stored, sent, key in forms:
                form_bot = f"{bot}-{suffix}"
                try:
                    saved = cli(["set-key", "--bot", form_bot],
                                f"{hook}\n{value}\n", file_env)
                    assert saved.returncode == 0, saved.stderr
                    config = cli(["show-config", "--bot", form_bot], None, file_env)
                    assert config.returncode == 0, config.stderr
                    assert decision in config.stdout, (suffix, config.stdout)
                    if "authorization" in value.lower():
                        assert "Authorization: label stripped" in config.stdout, (
                            suffix, config.stdout)
                    else:
                        assert "Authorization: label stripped" not in config.stdout, (
                            suffix, config.stdout)
                    assert value not in config.stdout, config.stdout
                    assert key not in config.stdout, config.stdout

                    if unix_file:
                        written = (config_home / "grokbot" / f"{form_bot}.json").read_text()
                        assert json.loads(written)["auth"] == stored, (suffix, written)
                        assert "Authorization" not in written, (suffix, written)

                    reply = tool_call(file_env, {"status": "done", "summary": "form",
                                                 "bot": form_bot}, hostile)
                    assert "HTTP 200" in reply, (suffix, reply)
                    assert Listener.seen[-1]["authorization"] == sent, (
                        suffix, Listener.seen[-1])

                    for marker in ("__echo-full", "__echo-key", "__echo-pasted"):
                        echoed = tool_call(file_env, {"status": "failed",
                                                      "summary": marker,
                                                      "bot": form_bot}, hostile)
                        assert "HTTP 401" in echoed, (suffix, marker, echoed)
                        assert "[redacted]" in echoed, (suffix, marker, echoed)
                        assert key not in echoed, (suffix, marker, echoed)
                finally:
                    cli(["clear-key", "--bot", form_bot], None, file_env)
            print("pasted-label normalization and redaction: passed")

            # The same normalization applies to an environment variable that
            # still carries the pasted label, both at send time and in
            # show-config.
            env_key = "FAKE-ENV-PASTED-123456"
            env_auth = f"Authorization: Bearer {env_key}"
            env = dict(file_env, GROKBOT_WEBHOOK_URL=hook,
                       GROKBOT_WEBHOOK_AUTH=env_auth)
            env_config = cli(["show-config"], None, env)
            assert env_config.returncode == 0, env_config.stderr
            assert "Authorization: label stripped" in env_config.stdout, env_config.stdout
            assert env_key not in env_config.stdout, env_config.stdout
            env_reply = tool_call(env, {"status": "done", "summary": "env pasted"},
                                  hostile)
            assert "HTTP 200" in env_reply, env_reply
            assert Listener.seen[-1]["authorization"] == f"Bearer {env_key}", \
                Listener.seen[-1]
            for marker in ("__echo-full", "__echo-key", "__echo-pasted"):
                env_echo = tool_call(env, {"status": "failed", "summary": marker},
                                     hostile)
                assert "HTTP 401" in env_echo, (marker, env_echo)
                assert "[redacted]" in env_echo, (marker, env_echo)
                assert env_key not in env_echo, (marker, env_echo)
            print("environment pasted-label normalization: passed")

            # Edge cases around the label and quotes. Empty shapes are the
            # empty/Bearer errors; anything that is not a bare key or exactly
            # scheme + key fails closed, and the error never echoes the value.
            rejected = [
                ("empty-label", "Authorization:", "empty"),
                ("empty-quotes", 'Authorization: ""', "empty"),
                ("label-only-bearer", "Authorization: Bearer", "no key"),
                ("label-no-colon", "Authorization Bearer FAKE-NO-COLON-123456",
                 "key alone"),
                ("quoted-label", '"Authorization": "Bearer FAKE-QUOTED-LABEL-123456"',
                 "key alone"),
                ("curl-header", '-H "Authorization: Bearer FAKE-CURL-123456"',
                 "key alone"),
                ("trailing-comma", '"Authorization: Bearer FAKE-COMMA-123456",',
                 "key alone"),
                ("mismatched-quote", 'Authorization: Bearer "FAKE-MISMATCH-123456',
                 "key alone"),
                ("backtick-quote", "Authorization: Bearer `FAKE-BACKTICK-123456`",
                 "key alone"),
                ("doubled-label",
                 "Authorization: Authorization: Bearer FAKE-DOUBLED-123456",
                 "key alone"),
                ("nested-quotes", 'Authorization: ""FAKE-NESTED-123456""',
                 "key alone"),
                ("quoted-whole-line", '"Authorization: Bearer FAKE-WHOLE-123456"',
                 "key alone"),
            ]
            for suffix, value, reason in rejected:
                edge_bot = f"{bot}-edge-{suffix}"
                try:
                    bad = cli(["set-key", "--bot", edge_bot],
                              f"{hook}\n{value}\n", file_env)
                    assert bad.returncode != 0, (suffix, bad.stdout)
                    assert reason in bad.stderr, (suffix, bad.stderr)
                    assert value not in bad.stderr, (suffix, bad.stderr)
                    assert "FAKE-" not in bad.stderr, (suffix, bad.stderr)
                finally:
                    cli(["clear-key", "--bot", edge_bot], None, file_env)
            print("invalid pasted forms fail closed without echoing: passed")

            # A key that starts with the word "Authorization" is still a key.
            auth_key = "AuthorizationFAKE-KEY-123456"
            auth_bot = f"{bot}-auth-key"
            try:
                saved = cli(["set-key", "--bot", auth_bot],
                            f"{hook}\n{auth_key}\n", file_env)
                assert saved.returncode == 0, saved.stderr
                reply = tool_call(file_env, {"status": "done", "summary": "auth key",
                                             "bot": auth_bot}, hostile)
                assert "HTTP 200" in reply, reply
                assert Listener.seen[-1]["authorization"] == f"Bearer {auth_key}", \
                    Listener.seen[-1]
            finally:
                cli(["clear-key", "--bot", auth_bot], None, file_env)
            print("key starting with Authorization accepted: passed")

            # A short key in a labelled form is masked from a key-only echo.
            short_labelled = "FKE5K"
            short_bot = f"{bot}-short-label"
            try:
                saved = cli(["set-key", "--bot", short_bot],
                            f"{hook}\nAuthorization: {short_labelled}\n", file_env)
                assert saved.returncode == 0, saved.stderr
                reply = tool_call(file_env, {"status": "done", "summary": "short label",
                                             "bot": short_bot}, hostile)
                assert "HTTP 200" in reply, reply
                assert Listener.seen[-1]["authorization"] == \
                    f"Bearer {short_labelled}", Listener.seen[-1]
                short_echo = tool_call(file_env, {"status": "failed",
                                                  "summary": "__echo-key",
                                                  "bot": short_bot}, hostile)
                assert "HTTP 401" in short_echo, short_echo
                assert "[redacted]" in short_echo, short_echo
                assert short_labelled not in short_echo, short_echo
            finally:
                cli(["clear-key", "--bot", short_bot], None, file_env)
            print("short labelled key redacted: passed")

            # A value that is only "Bearer" (any case, or with trailing
            # whitespace) has no key and must be rejected, not sent as
            # "Bearer Bearer".
            for bad_value in ("Bearer", "bearer", "BEARER\t"):
                rejected = cli(["set-key", "--bot", f"{bot}-nokey"],
                               f"{hook}\n{bad_value}\n", file_env)
                assert rejected.returncode != 0, rejected.stdout
                assert "no key" in rejected.stderr, rejected.stderr
            print("set-key rejects a bare Bearer: passed")

            if unix_file:
                path = config_home / "grokbot" / f"{bot}.json"
                assert stat.S_IMODE(path.parent.stat().st_mode) == 0o700, oct(
                    stat.S_IMODE(path.parent.stat().st_mode))
                mode = stat.S_IMODE(path.stat().st_mode)
                assert mode == 0o600, oct(mode)
                assert auth in path.read_text()
                os.chmod(path, 0o644)
                refused = cli(["show-config", "--bot", bot], None, file_env)
                assert refused.returncode != 0 and "0600" in refused.stderr, refused.stderr
                print("0600 enforcement: passed")

                path.write_text(json.dumps({"url": hook, "auth": "Bearer old"}))
                os.chmod(path, 0o644)
                rewritten = cli(["set-key", "--bot", bot], f"{hook}\n{auth}\n", file_env)
                assert rewritten.returncode == 0, rewritten.stderr
                assert stat.S_IMODE(path.stat().st_mode) == 0o600
                assert auth in path.read_text()
                print("existing 0644 file replaced at 0600: passed")

                # A non-string field must be a clear error, not a crash.
                path.write_text(json.dumps({"url": 123, "auth": "Bearer old"}))
                os.chmod(path, 0o600)
                bad = cli(["show-config", "--bot", bot], None, file_env)
                assert bad.returncode != 0 and "JSON" in bad.stderr, bad.stderr
                assert "Traceback" not in bad.stderr, bad.stderr
                print("non-string stored value rejected: passed")

                # A stored value that is only "Bearer" is rejected on read too.
                path.write_text(json.dumps({"url": hook, "auth": "Bearer"}))
                os.chmod(path, 0o600)
                nokey = cli(["show-config", "--bot", bot], None, file_env)
                assert nokey.returncode != 0 and "no key" in nokey.stderr, nokey.stderr
                print("stored 'Bearer' without a key rejected: passed")

                # A stored value with a shape we do not understand fails on read
                # with an error that does not echo the value.
                bad_shape = "Authorization Bearer FAKE-BAD-READ-123456"
                path.write_text(json.dumps({"url": hook, "auth": bad_shape}))
                os.chmod(path, 0o600)
                bad_read = cli(["show-config", "--bot", bot], None, file_env)
                assert bad_read.returncode != 0, bad_read.stdout
                assert "key alone" in bad_read.stderr, bad_read.stderr
                assert "FAKE-BAD-READ-123456" not in bad_read.stderr, bad_read.stderr
                print("stored unaccepted shape rejected without echo: passed")

                # A value already stored in the pasted-label form is normalized
                # when it is read, with no re-entry: the header is correct and
                # show-config reports the label without showing the value.
                pasted_value = "Authorization: Bearer FAKE-PASTED-FILE-123456"
                path.write_text(json.dumps({"url": hook, "auth": pasted_value}))
                os.chmod(path, 0o600)
                pasted_shown = cli(["show-config", "--bot", bot], None, file_env)
                assert pasted_shown.returncode == 0, pasted_shown.stderr
                assert "Authorization: label stripped" in pasted_shown.stdout, pasted_shown.stdout
                assert "FAKE-PASTED-FILE-123456" not in pasted_shown.stdout, pasted_shown.stdout
                pasted_reply = tool_call(file_env, {"status": "done",
                                                    "summary": "pasted file",
                                                    "bot": bot}, hostile)
                assert "HTTP 200" in pasted_reply, pasted_reply
                assert Listener.seen[-1]["authorization"] == \
                    "Bearer FAKE-PASTED-FILE-123456", Listener.seen[-1]
                pasted_echo = tool_call(file_env, {"status": "failed",
                                                   "summary": "__echo-pasted",
                                                   "bot": bot}, hostile)
                assert "HTTP 401" in pasted_echo, pasted_echo
                assert "[redacted]" in pasted_echo, pasted_echo
                assert "FAKE-PASTED-FILE-123456" not in pasted_echo, pasted_echo
                print("stored pasted-label value used without re-entry: passed")
        finally:
            cli(["clear-key", "--bot", bot], None, file_env)
            if auto_default_changed:
                cli(["clear-default"], None, file_env)
            after = cli(["show-config", "--bot", bot], None, file_env)
            assert after.returncode != 0, "credentials survived clear-key"
            print("clear-key: passed")

        redirect = tool_call({"GROKBOT_WEBHOOK_URL": f"http://127.0.0.1:{port}/redirect",
                              "GROKBOT_WEBHOOK_AUTH": "Bearer fake"},
                             {"status": "done", "summary": "redirect"}, hostile)
        assert "redirects are not followed" in redirect, redirect
        print("redirect rejected:", redirect)

        echo = tool_call({"GROKBOT_WEBHOOK_URL": f"http://127.0.0.1:{port}/echo",
                          "GROKBOT_WEBHOOK_AUTH": "Bearer SECRET-ECHO-123"},
                         {"status": "failed", "summary": "echo"}, hostile)
        assert "HTTP 401" in echo, echo
        assert "[redacted]" in echo, echo
        assert "SECRET-ECHO-123" not in echo, echo
        print("error body redacted:", echo)

        bare_key = "FAKE-BARE-KEY-123456"
        bare = tool_call({"GROKBOT_WEBHOOK_URL": hook,
                          "GROKBOT_WEBHOOK_AUTH": bare_key},
                         {"status": "done", "summary": "bare key"}, hostile)
        assert "HTTP 200" in bare, bare
        assert Listener.seen[-1]["authorization"] == f"Bearer {bare_key}", Listener.seen[-1]
        print("bare key sent as Bearer:", bare)

        schemed = "Bearer FAKE-SCHEMED-KEY-123456"
        unchanged = tool_call({"GROKBOT_WEBHOOK_URL": hook,
                               "GROKBOT_WEBHOOK_AUTH": schemed},
                              {"status": "done", "summary": "schemed key"}, hostile)
        assert "HTTP 200" in unchanged, unchanged
        assert Listener.seen[-1]["authorization"] == schemed, Listener.seen[-1]
        print("schemed value sent unchanged:", unchanged)

        # The listener echoes only the key. A 5-character bare key must still be
        # redacted, so this fails if the stored value is not masked at any
        # length.
        short_key = "FKE5K"
        short_echo = tool_call({"GROKBOT_WEBHOOK_URL": f"http://127.0.0.1:{port}/echo-key",
                                "GROKBOT_WEBHOOK_AUTH": short_key},
                               {"status": "failed", "summary": "short bare echo"}, hostile)
        assert "HTTP 401" in short_echo, short_echo
        assert "[redacted]" in short_echo, short_echo
        assert short_key not in short_echo, short_echo
        assert Listener.seen[-1]["authorization"] == f"Bearer {short_key}", Listener.seen[-1]
        print("short bare key redacted from key-only body:", short_echo)

        # Whitespace separates the scheme and is collapsed to one space, and the
        # key is still redacted from a key-only body.
        tabbed = "Bearer\tFAKE-TABBED-KEY-123456"
        tab_reply = tool_call({"GROKBOT_WEBHOOK_URL": f"http://127.0.0.1:{port}/echo-key",
                               "GROKBOT_WEBHOOK_AUTH": tabbed},
                              {"status": "failed", "summary": "tab separated"}, hostile)
        assert Listener.seen[-1]["authorization"] == "Bearer FAKE-TABBED-KEY-123456", \
            Listener.seen[-1]
        assert "HTTP 401" in tab_reply, tab_reply
        assert "[redacted]" in tab_reply, tab_reply
        assert "FAKE-TABBED-KEY-123456" not in tab_reply, tab_reply
        print("tab separator collapsed and key redacted:", tab_reply)

        # Extra spaces collapse too and do not stop the key from being redacted.
        spaced = "Bearer  FAKE-SPACED-KEY-123456"
        spaced_reply = tool_call({"GROKBOT_WEBHOOK_URL": f"http://127.0.0.1:{port}/echo-key",
                                  "GROKBOT_WEBHOOK_AUTH": spaced},
                                 {"status": "failed", "summary": "double space"}, hostile)
        assert Listener.seen[-1]["authorization"] == "Bearer FAKE-SPACED-KEY-123456", \
            Listener.seen[-1]
        assert "HTTP 401" in spaced_reply, spaced_reply
        assert "[redacted]" in spaced_reply, spaced_reply
        assert "FAKE-SPACED-KEY-123456" not in spaced_reply, spaced_reply
        print("double-space key collapsed and redacted:", spaced_reply)

        plain = tool_call({"GROKBOT_WEBHOOK_URL": "http://example.com/hook",
                           "GROKBOT_WEBHOOK_AUTH": "Bearer fake"},
                          {"status": "done", "summary": "plain http"}, hostile)
        assert "loopback" in plain, plain
        print("non-loopback http rejected:", plain)

        newline = tool_call({"GROKBOT_WEBHOOK_URL": hook,
                             "GROKBOT_WEBHOOK_AUTH": "Bearer fake\n"},
                            {"status": "done", "summary": "trailing newline"}, hostile)
        assert "HTTP 200" in newline, newline
        assert json.loads(Listener.seen[-1]["body"])["summary"] == "trailing newline"
        print("trailing-newline auth trimmed:", newline)

        injected = tool_call({"GROKBOT_WEBHOOK_URL": hook,
                              "GROKBOT_WEBHOOK_AUTH": "Bearer fa\nke"},
                             {"status": "done", "summary": "injected"}, hostile)
        assert "CR or LF" in injected, injected
        print("CR/LF auth rejected:", injected)

    server.shutdown()
    print("smoke: all checks passed")


if __name__ == "__main__":
    main()
