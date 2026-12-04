"""Local SSE provider, stdio MCP server and hook for the published-executable test."""

import base64
import json
import os
import subprocess
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


def background_child():
    # A descendant that would survive cleanup of only the group leader.
    return subprocess.Popen(
        ["/bin/sleep", "300"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
    )


def mcp(marker):
    marker.write_text(json.dumps([os.getpid(), os.getpgrp(), background_child().pid]))
    for line in sys.stdin:
        request = json.loads(line)
        if "id" not in request:
            continue
        method = request["method"]
        if method == "initialize":
            result = {
                "protocolVersion": request["params"]["protocolVersion"],
                "capabilities": {"tools": {}},
                "serverInfo": {"name": "smoke", "version": "1"},
            }
        elif method == "tools/list":
            result = {
                "tools": [
                    {
                        "name": "echo",
                        "description": "Reply to the smoke test.",
                        "inputSchema": {"type": "object", "properties": {}},
                    }
                ]
            }
        elif method == "tools/call" and request["params"]["name"] == "echo":
            result = {"content": [{"type": "text", "text": "MCP_REPLY_7351"}]}
        else:
            raise ValueError(method)
        print(json.dumps({"jsonrpc": "2.0", "id": request["id"], "result": result}), flush=True)


def hook(marker):
    event = json.load(sys.stdin)
    child = background_child()
    with marker.open("a") as output:
        print(json.dumps([event, os.getpid(), os.getpgrp(), child.pid]), file=output)


FILES = ["four.png", "four.jpg", "four.webp", "wide.gif", "linear.png", "rotated.jpg"]
SQL = (
    "SELECT 'fts-' || m.session_id AS found FROM messages_fts JOIN messages m "
    "ON m.seq=messages_fts.rowid WHERE messages_fts MATCH 'seam' AND m.session_id='golden'"
)


def events(path, calls):
    end = "AOT-stream-ok"
    if path.endswith("/responses"):
        if calls:
            for idx, (name, args) in enumerate(calls):
                yield {
                    "type": "response.output_item.done",
                    "output_index": idx,
                    "item": {
                        "type": "function_call",
                        "id": f"fc_{idx}",
                        "call_id": f"c{idx}",
                        "name": name,
                        "arguments": json.dumps(args),
                    },
                }
        else:
            yield {
                "type": "response.output_text.delta",
                "output_index": 0,
                "content_index": 0,
                "delta": end,
            }
            yield {
                "type": "response.output_item.done",
                "output_index": 0,
                "item": {
                    "type": "message",
                    "id": "msg_0",
                    "role": "assistant",
                    "content": [{"type": "output_text", "text": end}],
                },
            }
        yield {"type": "response.completed", "response": {"status": "completed"}}
    elif path.endswith("/messages"):
        yield {"type": "message_start", "message": {"type": "message", "usage": {"input_tokens": 12}}}
        for idx, (name, args) in enumerate(calls):
            yield {
                "type": "content_block_start",
                "index": idx,
                "content_block": {"type": "tool_use", "id": f"c{idx}", "name": name, "input": {}},
            }
            yield {
                "type": "content_block_delta",
                "index": idx,
                "delta": {"type": "input_json_delta", "partial_json": json.dumps(args)},
            }
            yield {"type": "content_block_stop", "index": idx}
        if not calls:
            yield {"type": "content_block_start", "index": 0, "content_block": {"type": "text", "text": ""}}
            yield {"type": "content_block_delta", "index": 0, "delta": {"type": "text_delta", "text": end}}
            yield {"type": "content_block_stop", "index": 0}
        yield {
            "type": "message_delta",
            "delta": {"stop_reason": "tool_use" if calls else "end_turn"},
            "usage": {"output_tokens": 4},
        }
        yield {"type": "message_stop"}
    elif path.endswith("/chat/completions"):
        delta = (
            {
                "tool_calls": [
                    {
                        "index": i,
                        "id": f"c{i}",
                        "type": "function",
                        "function": {"name": n, "arguments": json.dumps(a)},
                    }
                    for i, (n, a) in enumerate(calls)
                ]
            }
            if calls
            else {"content": end}
        )
        yield {"choices": [{"index": 0, "delta": delta}]}
        yield {"choices": [{"index": 0, "delta": {}, "finish_reason": "tool_calls" if calls else "stop"}]}
        yield "[DONE]"
    else:
        raise ValueError(path)


def images(node):
    if isinstance(node, list):
        for item in node:
            yield from images(item)
    if isinstance(node, dict):
        if node.get("type") == "image" and "source" in node:
            yield base64.b64decode(node["source"]["data"], validate=True)
        elif node.get("type") in ("input_image", "image_url"):
            url = node["image_url"]
            yield base64.b64decode(
                (url if isinstance(url, str) else url["url"]).split(",", 1)[1], validate=True
            )
        else:
            for value in node.values():
                yield from images(value)


class Endpoint(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        data = json.dumps({"data": [{"id": "gpt-4o"}]}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(data)

    def do_POST(self):
        try:
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            assert body["stream"] is True
            history = self.server.requests.setdefault(self.path, [])
            history.append(body)
            calls = []
            if len(history) == 1:
                calls = [("mcp__local__echo", {})]
                calls += [("session_query", {"sql": SQL})] + [("read", {"path": f}) for f in FILES]
            elif len(history) == 2:
                # The host has finished the tools and their hooks before it asks for the next model step.
                self.server.after_tools()
            else:
                raise ValueError("Unexpected turn " + self.path)
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()
            for event in events(self.path, calls):
                data = event if isinstance(event, str) else json.dumps(event)
                self.wfile.write(("data: " + data + "\n\n").encode())
                self.wfile.flush()
        except Exception as error:
            self.server.errors.append(repr(error))
            raise


def server():
    result = ThreadingHTTPServer(("127.0.0.1", 0), Endpoint)
    result.requests = {}
    result.errors = []
    return result


if __name__ == "__main__":
    {"mcp": mcp, "hook": hook}[sys.argv[1]](Path(sys.argv[2]))
