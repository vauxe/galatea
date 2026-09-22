#!/usr/bin/env python3
"""Deterministic provider fixture. Only Galatea's tools edit trial artifacts.

This qualifies the execution path and graders, not model problem-solving ability.
"""
import csv
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

repo = Path(sys.argv[1]).resolve()
task = json.loads((Path(sys.argv[2]) / "task.json").read_text())
objective = sys.stdin.read()
inputs = {
    "repository-fix": ["Pricing.fsx"],
    "csv-to-json": ["people.csv"],
    "independent-totals": ["east.json", "west.json"],
}[task["id"]]
state = {"step": 0, "requests": 0, "failure": None}


def call(identity, name, arguments):
    return {"type": "function_call", "call_id": identity, "name": name,
            "arguments": json.dumps(arguments, ensure_ascii=False)}


def object_with(text, field):
    decoder = json.JSONDecoder()
    for offset, char in enumerate(text):
        if char == "{":
            try:
                value, _ = decoder.raw_decode(text[offset:])
                if field in value:
                    return value
            except (ValueError, TypeError):
                pass
    raise ValueError(f"Tool result has no {field}: {text[:512]}")


def completed_result(request, identity):
    results = {item["call_id"]: item["output"] for item in request["input"]
               if item.get("type") == "function_call_output"}
    value = results.get(identity)
    if value is None or not value.startswith("Pending Call "):
        return value
    actual_call = value.split("Pending Call ", 1)[1].split(".", 1)[0]
    for item in reversed(request["input"]):
        content = item.get("content", "")
        if item.get("role") == "user" and isinstance(content, str) and content.startswith("Source: "):
            header, _, body = content.partition("\n")
            origin = json.loads(header[len("Source: "):])["origin"]
            if origin.startswith("Call") and actual_call in origin:
                return body
    return None


def advance(output):
    state["step"] += 1
    return output


def waiting():
    return [{"type": "message", "role": "assistant", "content": [
        {"type": "output_text", "text": "Waiting for the already submitted file reads."}]}]


def respond(request):
    state["requests"] += 1
    assert state["requests"] <= 32, "Unexpected request loop"
    step = state["step"]
    if step == 0:
        return advance([call("catalog", "tools", {"query": "apply_patch"})] + [
            call(f"read_{i}", "open", {"path": path}) for i, path in enumerate(inputs)])
    if step == 1:
        catalog_result = completed_result(request, "catalog")
        reads = [completed_result(request, f"read_{i}") for i in range(len(inputs))]
        if catalog_result is None or any(item is None for item in reads):
            return waiting()
        catalog = object_with(catalog_result, "tools")
        key = next(tool["contract_key"] for tool in catalog["tools"] if tool["name"] == "apply_patch")
        state["reads"] = [object_with(item, "digest") for item in reads]
        return advance([call("select", "tools", {"select": [key]})])
    if step == 2:
        assert any(tool.get("name") == "apply_patch" for tool in request["tools"])
        reads = state["reads"]
        if task["id"] == "repository-fix":
            path, text = "Pricing.fsx", "let total (prices: float list) = List.sum prices\n"
            change = {"kind": "update", "path": path, "expected_digest": reads[0]["digest"],
                      "old_text": reads[0]["text"], "new_text": text}
        elif task["id"] == "csv-to-json":
            rows = [{"name": row["name"], "age": int(row["age"])}
                    for row in csv.DictReader(io.StringIO(reads[0]["text"]))]
            path, text = "people.json", json.dumps(rows, ensure_ascii=False)
            change = {"kind": "create", "path": path, "content": text}
        else:
            east, west = (sum(json.loads(item["text"])) for item in reads)
            path, text = "totals.json", json.dumps({"east": east, "west": west, "combined": east + west})
            change = {"kind": "create", "path": path, "content": text}
        state["artifact"], state["expected"] = path, text
        return advance([call("write", "apply_patch", {"changes": [change]})])
    if step == 3:
        return advance([call("verify", "open", {"path": state["artifact"]})])
    if step == 4:
        result = completed_result(request, "verify")
        if result is None:
            return waiting()
        actual = object_with(result, "digest")["text"]
        assert actual == state["expected"], "Tool read does not match the expected artifact"
        return advance([{"type": "message", "role": "assistant", "content": [
            {"type": "output_text", "text": "Scripted artifact written and reread; the independent grader checks its behavior."}]}])
    raise ValueError("Unexpected extra model request")


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        try:
            assert self.path == "/v1/responses"
            length = int(self.headers["Content-Length"])
            assert 0 < length <= 1_048_576
            request = json.loads(self.rfile.read(length))
            output = respond(request)
            result = {"id": f"fixture-{state['step']}", "status": "completed", "output": output,
                      "usage": {"input_tokens": 10, "output_tokens": 10}}
            status = 200
        except Exception as error:
            state["failure"] = str(error)
            result, status = {"error": {"message": str(error)}}, 400
        data = json.dumps(result, ensure_ascii=False).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


with ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
    data = Path(os.environ["XDG_DATA_HOME"]) / "galatea"
    data.mkdir(parents=True, exist_ok=True)
    configuration = {"model": {"kind": "openai-responses", "model": "scripted-fixture",
                               "key_env": "GALATEA_FIXTURE_KEY", "max_tokens": 1024,
                               "base_url": f"http://127.0.0.1:{server.server_port}/v1"}}
    (data / "config.json").write_text(json.dumps(configuration))
    environment = dict(os.environ, GALATEA_FIXTURE_KEY="local-fixture")
    worker = threading.Thread(target=server.serve_forever, daemon=True)
    worker.start()
    try:
        completed = subprocess.run(["dotnet", str(repo / "src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll"), "open"],
                                   input=objective, text=True, env=environment, timeout=task["timeoutSeconds"] - 5)
    finally:
        server.shutdown()
        worker.join()
    if state["failure"] or state["step"] != 5:
        print(f"Scripted fixture failed: step={state['step']}, error={state['failure']}", file=sys.stderr)
        sys.exit(2)
    sys.exit(completed.returncode)
