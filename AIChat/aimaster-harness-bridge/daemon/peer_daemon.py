"""codex-peer daemon: owns a long-lived `codex app-server` and exposes it over HTTP.

DSH (or any client) talks HTTP/SSE to this daemon; the daemon speaks JSON-RPC 2.0
to Codex. Codex talks back through the inbox (POST /inbox) or its own MCP tools.

Run:
    python peer_daemon.py --port 8790 --cwd G:/zeng/github
"""
from __future__ import annotations

import argparse
import json
import os
import queue
import subprocess
import sys
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

DEFAULT_PORT = 8790


def now_ms() -> int:
    return int(time.time() * 1000)


class CodexRPC:
    """JSON-RPC 2.0 client over the child process stdio."""

    def __init__(self, cmd: list[str], env: dict[str, str], on_notify):
        self.on_notify = on_notify
        self.proc = subprocess.Popen(
            cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True, encoding="utf-8", errors="replace", bufsize=1, env=env,
        )
        self._id = 0
        self._lock = threading.Lock()
        self._pending: dict[int, tuple[threading.Event, dict]] = {}
        self._alive = True
        threading.Thread(target=self._read_stdout, daemon=True).start()
        threading.Thread(target=self._read_stderr, daemon=True).start()

    # -- transport -------------------------------------------------------
    def _write(self, obj: dict) -> None:
        with self._lock:
            self.proc.stdin.write(json.dumps(obj, ensure_ascii=False) + "\n")
            self.proc.stdin.flush()

    def _read_stdout(self) -> None:
        for line in self.proc.stdout:
            line = line.strip()
            if not line:
                continue
            try:
                msg = json.loads(line)
            except Exception:
                continue
            if "id" in msg and "method" in msg:
                self._handle_server_request(msg)
            elif "id" in msg:
                slot = self._pending.get(msg["id"])
                if slot:
                    slot[1]["result"] = msg
                    slot[0].set()
            elif "method" in msg:
                try:
                    self.on_notify(msg["method"], msg.get("params") or {}, msg)
                except Exception as exc:  # never kill the reader
                    print(f"[peer] notify handler error: {exc}", file=sys.stderr)
        self._alive = False

    def _read_stderr(self) -> None:
        for line in self.proc.stderr:
            line = line.rstrip()
            if line and ("ERROR" in line or "error" in line.lower()):
                print(f"[codex] {line[:400]}", file=sys.stderr)

    def _handle_server_request(self, msg: dict) -> None:
        # Codex asks the client to approve something; never block the reader.
        threading.Thread(target=self._reply, args=(msg,), daemon=True).start()

    def _reply(self, msg: dict) -> None:
        method = msg.get("method", "")
        try:
            result = self.on_notify("__server_request__", {"method": method, "params": msg.get("params")}, msg)
        except Exception:
            result = {}
        try:
            self._write({"jsonrpc": "2.0", "id": msg["id"], "result": result or {}})
        except Exception:
            pass

    def request(self, method: str, params: dict | None = None, timeout: float = 120.0) -> dict:
        if not self._alive:
            raise RuntimeError("codex app-server is not running")
        with self._lock:
            self._id += 1
            rid = self._id
        ev = threading.Event()
        box: dict = {}
        self._pending[rid] = (ev, box)
        self._write({"jsonrpc": "2.0", "id": rid, "method": method, "params": params or {}})
        if not ev.wait(timeout):
            self._pending.pop(rid, None)
            raise TimeoutError(f"{method} timed out after {timeout}s")
        self._pending.pop(rid, None)
        resp = box["result"]
        if "error" in resp:
            raise RuntimeError(f"{method} failed: {resp['error']}")
        return resp.get("result") or {}

    def notify(self, method: str, params: dict | None = None) -> None:
        self._write({"jsonrpc": "2.0", "method": method, "params": params or {}})

    def close(self) -> None:
        try:
            self.proc.terminate()
            self.proc.wait(timeout=5)
        except Exception:
            try:
                self.proc.kill()
            except Exception:
                pass


class Peer:
    """Daemon state: threads, inbox, event fan-out."""

    def __init__(self, args):
        self.args = args
        self.lock = threading.RLock()
        self.settings_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "settings.json")
        self.settings = self._load_settings()
        if self.settings.get("workdir"):
            args.cwd = self.settings["workdir"]
        if self.settings.get("sandbox"):
            args.sandbox = self.settings["sandbox"]
        if "autoApprove" in self.settings:
            args.approval = "accept" if self.settings["autoApprove"] else "deny"
        self.threads: dict[str, dict] = {}
        self.inbox: list[dict] = []
        self.subs: list[queue.Queue] = []
        self.turn_events: dict[str, threading.Event] = {}
        self.pending: dict[str, dict] = {}
        self.approval_timeout = 900.0
        self.default_thread: str | None = None

        cmd = ["cmd", "/c", "codex.cmd", "app-server", "--listen", "stdio://"]
        env = dict(os.environ)
        if args.codex_home:
            env["CODEX_HOME"] = args.codex_home
        self.rpc = CodexRPC(cmd, env, self.on_message)
        self.rpc.request("initialize", {
            "clientInfo": {"name": "codex-peer", "title": "Codex Peer", "version": "0.1.0"},
            "capabilities": {"experimentalApi": True, "requestAttestation": False},
        })
        self.rpc.notify("initialized", {})
        self.ensure_thread(args.cwd, name="main")

    # -- settings --------------------------------------------------------
    def _load_settings(self) -> dict:
        try:
            with open(self.settings_path, encoding="utf-8") as f:
                data = json.load(f)
            return data if isinstance(data, dict) else {}
        except Exception:
            return {}

    def _save_settings(self) -> None:
        try:
            with open(self.settings_path, "w", encoding="utf-8") as f:
                json.dump(self.settings, f, ensure_ascii=False, indent=2)
        except Exception as exc:
            print(f"[peer] cannot save settings: {exc}", file=sys.stderr)

    def view_settings(self) -> dict:
        return {
            "workdir": self.args.cwd,
            "fullAccess": self.args.sandbox == "danger-full-access",
            "autoApprove": self.args.approval == "accept",
            "autoWait": self.settings.get("autoWait", True),
            "connected": self.rpc._alive,
        }

    def update_settings(self, patch: dict) -> dict:
        if patch.get("workdir"):
            self.args.cwd = patch["workdir"]
            self.settings["workdir"] = patch["workdir"]
            with self.lock:
                self.default_thread = None
        if "fullAccess" in patch:
            self.args.sandbox = "danger-full-access" if patch["fullAccess"] else "read-only"
            self.settings["sandbox"] = self.args.sandbox
            with self.lock:
                self.default_thread = None
        if "autoApprove" in patch:
            self.args.approval = "accept" if patch["autoApprove"] else "deny"
            self.settings["autoApprove"] = bool(patch["autoApprove"])
        if "autoWait" in patch:
            self.settings["autoWait"] = bool(patch["autoWait"])
        self._save_settings()
        return self.view_settings()

    # -- codex events ----------------------------------------------------
    def on_message(self, method: str, params: dict, _raw: dict):
        if method == "__server_request__":
            return self.approval_decision(params.get("method", ""), params.get("params") or {})

        stamp = now_ms()
        self.publish({"method": method, "params": params, "at": stamp})

        tid = params.get("threadId")
        with self.lock:
            th = self.threads.get(tid) if tid else None

        if method == "thread/status/changed":
            if th is not None:
                th["status"] = (params.get("status") or {}).get("type", "unknown")
        elif method == "turn/started":
            if th is not None:
                th["turn"] = (params.get("turn") or {}).get("id")
                th["status"] = "turn"
                th["lastText"] = ""
        elif method == "item/agentMessage/delta":
            if th is not None:
                th["lastText"] = th.get("lastText", "") + params.get("delta", "")
        elif method == "item/completed":
            item = params.get("item") or {}
            if th is not None and item.get("type") == "agentMessage":
                th.setdefault("messages", []).append({"id": item.get("id"), "text": item.get("text", ""), "at": now_ms()})
                th["lastText"] = item.get("text", "")
            if th is not None and item.get("type") == "commandExecution":
                th.setdefault("commands", []).append({
                    "command": item.get("command"), "exitCode": item.get("exitCode"),
                })
        elif method == "turn/completed":
            turn = params.get("turn") or {}
            if th is not None:
                th["status"] = "idle"
                th["turns"] = th.get("turns", 0) + 1
                th["lastTurn"] = {"id": turn.get("id"), "status": turn.get("status"), "error": turn.get("error")}
            ev = self.turn_events.pop(turn.get("id", ""), None)
            if ev:
                ev.set()
        elif method == "error":
            self.publish({"method": "peer/error", "params": params, "at": now_ms()})
        return None

    def approval_decision(self, method: str, params: dict) -> dict:
        if self.args.approval == "accept":
            return self._approval_payload(method, True)

        kind = "command" if "CommandExecution" in method else ("files" if "FileChange" in method else "permission")
        req = {
            "id": uuid.uuid4().hex[:8],
            "kind": kind,
            "method": method,
            "command": params.get("command") or params.get("reason") or "",
            "threadId": params.get("threadId"),
            "at": now_ms(),
            "_event": threading.Event(),
            "_allow": None,
        }
        with self.lock:
            self.pending[req["id"]] = req
        self.publish({"method": "peer/approval", "params": {k: v for k, v in req.items() if not k.startswith("_")},
                      "at": now_ms()})
        approved = req["_event"].wait(self.approval_timeout)
        with self.lock:
            self.pending.pop(req["id"], None)
        return self._approval_payload(method, bool(approved and req["_allow"]))

    @staticmethod
    def _approval_payload(method: str, allow: bool) -> dict:
        if "CommandExecution" in method or "FileChange" in method:
            return {"decision": "accept" if allow else "decline"}
        if "Permissions" in method:
            return {"permissions": {}, "scope": "turn"}
        return {}

    def list_pending(self) -> list[dict]:
        with self.lock:
            return [{k: v for k, v in req.items() if not k.startswith("_")} for req in self.pending.values()]

    def resolve_approval(self, req_id: str, allow: bool) -> bool:
        with self.lock:
            req = self.pending.get(req_id)
        if not req:
            return False
        req["_allow"] = allow
        req["_event"].set()
        return True

    def publish(self, evt: dict) -> None:
        with self.lock:
            subs = list(self.subs)
        for q in subs:
            try:
                q.put_nowait(evt)
            except Exception:
                pass

    # -- thread ops ------------------------------------------------------
    def ensure_thread(self, cwd: str, name: str = "main") -> str:
        with self.lock:
            for tid, th in self.threads.items():
                if th["cwd"] == cwd and th.get("name") == name:
                    return tid
        res = self.rpc.request("thread/start", {
            "cwd": cwd,
            "approvalPolicy": "never" if self.args.approval == "accept" else "on-request",
            "sandbox": self.args.sandbox,
        }, timeout=180)
        tid = (res.get("thread") or {}).get("id")
        if not tid:
            raise RuntimeError(f"thread/start returned no id: {res}")
        with self.lock:
            self.threads[tid] = {
                "id": tid, "cwd": cwd, "name": name, "status": "idle",
                "messages": [], "commands": [], "lastText": "", "turns": 0, "createdAt": now_ms(),
            }
            if self.default_thread is None:
                self.default_thread = tid
        return tid

    def resolve(self, thread: str | None) -> str:
        if thread and thread in self.threads:
            return thread
        if thread and thread not in ("main", "", None):
            raise KeyError(f"unknown thread: {thread}")
        with self.lock:
            if self.default_thread:
                return self.default_thread
        return self.ensure_thread(self.args.cwd)

    def say(self, text: str, thread: str | None = None, wait: bool | None = None, timeout: float = 600) -> dict:
        if wait is None:
            wait = self.settings.get("autoWait", True)
        tid = self.resolve(thread)
        res = self.rpc.request("turn/start", {
            "threadId": tid,
            "input": [{"type": "text", "text": text, "text_elements": []}],
        }, timeout=120)
        turn = res.get("turn") or {}
        turn_id = turn.get("id", "")
        ev = threading.Event()
        self.turn_events[turn_id] = ev
        if not wait:
            return {"threadId": tid, "turnId": turn_id, "status": "started"}
        completed = ev.wait(timeout)
        with self.lock:
            th = self.threads.get(tid, {})
            out = {"threadId": tid, "turnId": turn_id, "completed": completed,
                   "text": th.get("lastText", ""), "turn": th.get("lastTurn"), "commands": th.get("commands", [])[-10:]}
        return out

    def interrupt(self, thread: str | None) -> dict:
        tid = self.resolve(thread)
        with self.lock:
            turn_id = self.threads.get(tid, {}).get("turn")
        if not turn_id:
            return {"threadId": tid, "interrupted": False, "reason": "no active turn"}
        self.rpc.request("turn/interrupt", {"threadId": tid, "turnId": turn_id}, timeout=30)
        return {"threadId": tid, "interrupted": True, "turnId": turn_id}

    def status(self, thread: str | None = None) -> dict:
        with self.lock:
            if thread:
                tid = self.resolve(thread)
                th = dict(self.threads.get(tid, {}))
                th.pop("messagesFull", None)
                return {"codexAlive": self.rpc._alive, "thread": th, "inboxUnread": sum(1 for m in self.inbox if not m["read"])}
            return {
                "codexAlive": self.rpc._alive,
                "defaultThread": self.default_thread,
                "threads": [
                    {k: v for k, v in th.items() if k != "messages"} | {"messageCount": len(th.get("messages", []))}
                    for th in self.threads.values()
                ],
                "inboxUnread": sum(1 for m in self.inbox if not m["read"]),
                "pendingApprovals": len(self.pending),
                "pending": self.list_pending(),
            }

    def push_inbox(self, sender: str, text: str, thread: str | None = None) -> dict:
        msg = {"id": uuid.uuid4().hex[:12], "from": sender, "text": text, "thread": thread,
               "at": now_ms(), "read": False}
        with self.lock:
            self.inbox.append(msg)
        self.publish({"method": "peer/inbox", "params": msg, "at": now_ms()})
        return msg

    def read_inbox(self, unread_only: bool = False, ack: bool = False) -> list[dict]:
        with self.lock:
            items = [m for m in self.inbox if not (unread_only and m["read"])]
            if ack:
                for m in items:
                    m["read"] = True
        return items


class Handler(BaseHTTPRequestHandler):
    peer: Peer = None  # type: ignore
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *a):
        pass

    # -- helpers ---------------------------------------------------------
    def _send(self, code: int, payload) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Access-Control-Allow-Origin", "*")
        self.end_headers()
        self.wfile.write(body)

    def _body(self) -> dict:
        n = int(self.headers.get("Content-Length") or 0)
        if not n:
            return {}
        try:
            return json.loads(self.rfile.read(n).decode("utf-8"))
        except Exception:
            return {}

    def _query(self) -> dict:
        from urllib.parse import parse_qs, urlparse
        return {k: v[0] for k, v in parse_qs(urlparse(self.path).query).items()}

    def _cors(self) -> None:
        self.send_response(204)
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Headers", "content-type")
        self.send_header("Access-Control-Allow-Methods", "GET,POST,OPTIONS")
        self.send_header("Content-Length", "0")
        self.end_headers()

    # -- routes ----------------------------------------------------------
    def do_OPTIONS(self):
        self._cors()

    def do_GET(self):
        p = self.path.split("?")[0].rstrip("/") or "/"
        q = self._query()
        try:
            if p == "/health":
                return self._send(200, {"ok": True, "codexAlive": self.peer.rpc._alive})
            if p == "/status":
                return self._send(200, self.peer.status(q.get("thread")))
            if p == "/inbox":
                ack = q.get("ack") in ("1", "true")
                return self._send(200, {"messages": self.peer.read_inbox(q.get("unread") in ("1", "true"), ack)})
            if p == "/settings":
                return self._send(200, self.peer.view_settings())
            if p == "/approvals":
                return self._send(200, {"pending": self.peer.list_pending()})
            if p == "/events":
                return self._stream(q.get("thread"))
            return self._send(404, {"error": "not found", "paths": ["/health", "/status", "/inbox", "/events", "/say", "/thread", "/interrupt", "/inbox"]})
        except Exception as exc:
            return self._send(500, {"error": str(exc)})

    def do_POST(self):
        p = self.path.split("?")[0].rstrip("/") or "/"
        body = self._body()
        try:
            if p == "/say":
                text = (body.get("text") or "").strip()
                if not text:
                    return self._send(400, {"error": "text is required"})
                return self._send(200, self.peer.say(text, body.get("thread"),
                                                     body["wait"] if "wait" in body else None,
                                                     float(body.get("timeout", 600))))
            if p == "/thread":
                tid = self.peer.ensure_thread(body.get("cwd") or self.peer.args.cwd, body.get("name") or "main")
                return self._send(200, {"threadId": tid})
            if p == "/interrupt":
                return self._send(200, self.peer.interrupt(body.get("thread")))
            if p == "/inbox":
                msg = self.peer.push_inbox(body.get("from") or "codex", body.get("text") or "", body.get("thread"))
                return self._send(200, msg)
            if p == "/settings":
                return self._send(200, self.peer.update_settings(body))
            if p == "/approval":
                ok = self.peer.resolve_approval(body.get("id") or "", bool(body.get("allow")))
                return self._send(200 if ok else 404, {"resolved": ok})
            return self._send(404, {"error": "not found"})
        except Exception as exc:
            return self._send(500, {"error": str(exc)})

    def _stream(self, thread: str | None):
        q: queue.Queue = queue.Queue(maxsize=500)
        with self.peer.lock:
            self.peer.subs.append(q)
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream; charset=utf-8")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "keep-alive")
        self.send_header("Access-Control-Allow-Origin", "*")
        self.end_headers()
        try:
            self.wfile.write(b": connected\n\n")
            self.wfile.flush()
            last = time.time()
            while True:
                try:
                    evt = q.get(timeout=1.0)
                    self.wfile.write(f"data: {json.dumps(evt, ensure_ascii=False)}\n\n".encode("utf-8"))
                    self.wfile.flush()
                except queue.Empty:
                    if time.time() - last > 15:
                        self.wfile.write(b": ping\n\n")
                        self.wfile.flush()
                        last = time.time()
        except (BrokenPipeError, ConnectionResetError, OSError):
            pass
        finally:
            with self.peer.lock:
                if q in self.peer.subs:
                    self.peer.subs.remove(q)


def main() -> None:
    ap = argparse.ArgumentParser(description="codex-peer daemon")
    ap.add_argument("--port", type=int, default=DEFAULT_PORT)
    ap.add_argument("--workdir", "--cwd", dest="cwd", default=os.getcwd())
    ap.add_argument("--codex-home", default=os.environ.get("CODEX_HOME"))
    ap.add_argument("--approval", choices=["deny", "accept"], default="deny")
    ap.add_argument("--sandbox", default="workspace-write")
    args = ap.parse_args()

    peer = Peer(args)
    Handler.peer = peer
    srv = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    srv.daemon_threads = True
    print(f"[peer] http://127.0.0.1:{args.port}  cwd={args.cwd}  approval={args.approval}", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        peer.rpc.close()


if __name__ == "__main__":
    main()
