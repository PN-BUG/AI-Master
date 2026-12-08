"""MCP stdio shim: lets Codex call back into the DSH side of the peer link.

Register once:
    codex mcp add dsh-peer -- python G:/zeng/github/codex-peer/peer_mcp.py

Tools exposed to Codex:
    dsh_send_message(text, thread?)  - leave a message for DSH
    dsh_inbox(unread?)               - read what DSH left for Codex
    dsh_status()                     - daemon + peer health
"""
from __future__ import annotations

import json
import os
import sys
import urllib.request

DAEMON = os.environ.get("PEER_DAEMON", "http://127.0.0.1:8790")
PROTOCOL = "2024-11-05"

TOOLS = [
    {
        "name": "dsh_send_message",
        "description": "Send a message to the DSH agent (the peer working in the same repo). "
                       "Use it to report progress, ask a question, or request a handoff.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "text": {"type": "string", "description": "Message body, be specific and short."},
                "thread": {"type": "string", "description": "Optional thread id to attach the message to."},
            },
            "required": ["text"],
        },
    },
    {
        "name": "dsh_inbox",
        "description": "Read messages DSH sent to Codex. Call before starting a turn to pick up instructions.",
        "inputSchema": {
            "type": "object",
            "properties": {"unread": {"type": "boolean", "description": "Only unread messages."}},
        },
    },
    {
        "name": "dsh_status",
        "description": "Check whether the peer daemon and the DSH side are alive.",
        "inputSchema": {"type": "object", "properties": {}},
    },
]


def call(path: str, payload: dict | None = None, method: str = "GET"):
    url = f"{DAEMON}{path}"
    data = json.dumps(payload or {}).encode() if method == "POST" else None
    req = urllib.request.Request(url, data=data, method=method,
                                 headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=30) as r:
        return json.loads(r.read().decode("utf-8"))


def run_tool(name: str, args: dict) -> str:
    if name == "dsh_send_message":
        out = call("/inbox", {"from": "codex", "text": args.get("text", ""), "thread": args.get("thread")}, "POST")
        return f"queued {out.get('id')}"
    if name == "dsh_inbox":
        out = call(f"/inbox?unread={'1' if args.get('unread') else '0'}", method="GET")
        msgs = out.get("messages", [])
        if not msgs:
            return "inbox empty"
        return "\n".join(f"[{m['from']} {m['at']}] {m['text']}" for m in msgs)
    if name == "dsh_status":
        return json.dumps(call("/status", method="GET"), ensure_ascii=False)
    raise ValueError(f"unknown tool {name}")


def handle(msg: dict):
    mid = msg.get("id")
    method = msg.get("method")
    if method == "initialize":
        return {"jsonrpc": "2.0", "id": mid, "result": {
            "protocolVersion": msg.get("params", {}).get("protocolVersion", PROTOCOL),
            "capabilities": {"tools": {}},
            "serverInfo": {"name": "dsh-peer", "version": "0.1.0"},
        }}
    if method == "tools/list":
        return {"jsonrpc": "2.0", "id": mid, "result": {"tools": TOOLS}}
    if method == "tools/call":
        p = msg.get("params") or {}
        try:
            text = run_tool(p.get("name", ""), p.get("arguments") or {})
            return {"jsonrpc": "2.0", "id": mid, "result": {"content": [{"type": "text", "text": text}]}}
        except Exception as exc:
            return {"jsonrpc": "2.0", "id": mid,
                    "result": {"content": [{"type": "text", "text": f"error: {exc}"}], "isError": True}}
    if method == "ping":
        return {"jsonrpc": "2.0", "id": mid, "result": {}}
    if mid is not None:
        return {"jsonrpc": "2.0", "id": mid, "error": {"code": -32601, "message": f"unknown method {method}"}}
    return None


def main() -> None:
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except Exception:
            continue
        out = handle(msg)
        if out is not None:
            sys.stdout.write(json.dumps(out, ensure_ascii=False) + "\n")
            sys.stdout.flush()


if __name__ == "__main__":
    main()
