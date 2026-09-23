#!/usr/bin/env python3
"""Deterministic provider fixture. Only Galatea's tools edit trial artifacts.

This qualifies the execution path and graders, not model problem-solving ability.
"""
import csv
import io
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

repo = Path(sys.argv[1]).resolve()
task = json.loads((Path(sys.argv[2]) / "task.json").read_text())
objective = sys.stdin.read()
inputs = {
    "repository-fix": ["Pricing.fsx"],
    "csv-to-json": ["people.csv"],
    "independent-totals": ["east.json", "west.json"],
    "interrupted-summary": ["numbers.json"],
    "delegated-totals": [],
}[task["id"]]
state = {"step": 0, "requests": 0, "failure": None, "roles": {}, "phases": {}, "children": set()}
interruption_requested = threading.Event()
restart_ready = threading.Event()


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


def final(text):
    return [{"type": "message", "role": "assistant", "content": [
        {"type": "output_text", "text": text}]}]


def tool_output(request, identity):
    result = completed_result(request, identity)
    return None if result is None else object_with(result, "status")


def role_for(request):
    session = request["prompt_cache_key"]
    if session not in state["roles"]:
        transcript = json.dumps(request["input"], ensure_ascii=False)
        if "SCRIPTED_CHILD_EAST" in transcript:
            role = "east"
        elif "SCRIPTED_CHILD_WEST" in transcript:
            role = "west"
        else:
            role = "parent"
        state["roles"][session] = role
        state["phases"][session] = 0
        if role != "parent":
            state["children"].add(role)
    return session, state["roles"][session]


def child_reports(request):
    reports = {}
    for item in request["input"]:
        content = item.get("content", "")
        if item.get("role") != "user" or not isinstance(content, str):
            continue
        try:
            report = object_with(content, "handle")
        except ValueError:
            continue
        if report.get("status") == "returned" and "child" in report:
            reports[report["handle"]] = report
    return reports


def collaborate(request):
    session, role = role_for(request)
    phase = state["phases"][session]

    def advance_role(output):
        state["phases"][session] += 1
        return output

    if role in ("east", "west"):
        if phase == 0:
            assert {"open", "apply_patch"}.issubset({tool["name"] for tool in request["tools"]})
            return advance_role([call("read", "open", {"path": role + ".json"})])
        if phase == 1:
            result = completed_result(request, "read")
            if result is None:
                return waiting()
            values = json.loads(object_with(result, "digest")["text"])
            text = json.dumps({"source": role, "sum": sum(values)})
            state["phases"][session] = 2
            return [call("write", "apply_patch", {"changes": [
                {"kind": "create", "path": role + ".total.json", "content": text}]})]
        if phase == 2:
            if completed_result(request, "write") is None:
                return waiting()
            return advance_role([call("verify", "open", {"path": role + ".total.json"})])
        if phase == 3:
            result = completed_result(request, "verify")
            if result is None:
                return waiting()
            artifact = json.loads(object_with(result, "digest")["text"])
            assert artifact["source"] == role and isinstance(artifact["sum"], int)
            return advance_role(final(f"{role} artifact written and reread."))
        raise ValueError(f"Unexpected {role} request phase {phase}")

    if phase == 0:
        return advance_role([
            call("delegate_catalog", "tools", {"query": "delegate"}),
            call("patch_catalog", "tools", {"query": "apply_patch"}),
        ])
    if phase == 1:
        catalogs = [completed_result(request, name) for name in ("delegate_catalog", "patch_catalog")]
        if any(result is None for result in catalogs):
            return waiting()
        keys = [next(tool["contract_key"] for tool in object_with(result, "tools")["tools"]
                     if tool["name"] == name)
                for result, name in zip(catalogs, ("delegate", "apply_patch"))]
        return advance_role([call("select", "tools", {"select": keys})])
    if phase == 2:
        assert {"delegate", "apply_patch"}.issubset({tool["name"] for tool in request["tools"]})
        return advance_role([
            call(f"delegate_{side}", "delegate", {
                "operation": "start",
                "objective": f"SCRIPTED_CHILD_{side.upper()}: read {side}.json and write {side}.total.json with its integer sum",
                "tools": ["open", "apply_patch", "tools"],
            }) for side in ("east", "west")
        ])
    if phase == 3:
        starts = [tool_output(request, f"delegate_{side}") for side in ("east", "west")]
        if any(start is None for start in starts):
            return waiting()
        handles = {start["handle"] for start in starts}
        if not handles.issubset(child_reports(request)):
            return waiting()
        return advance_role([
            call(f"read_{side}", "open", {"path": side + ".total.json"})
            for side in ("east", "west")
        ])
    if phase == 4:
        reads = [completed_result(request, f"read_{side}") for side in ("east", "west")]
        if any(result is None for result in reads):
            return waiting()
        artifacts = [json.loads(object_with(result, "digest")["text"]) for result in reads]
        assert [value["source"] for value in artifacts] == ["east", "west"]
        east, west = (value["sum"] for value in artifacts)
        state["expected"] = {"east": east, "west": west, "total": east + west}
        return advance_role([call("write", "apply_patch", {"changes": [
            {"kind": "create", "path": "combined.json", "content": json.dumps(state["expected"])}]})])
    if phase == 5:
        if completed_result(request, "write") is None:
            return waiting()
        return advance_role([call("verify", "open", {"path": "combined.json"})])
    if phase == 6:
        result = completed_result(request, "verify")
        if result is None:
            return waiting()
        assert json.loads(object_with(result, "digest")["text"]) == state["expected"]
        return advance_role(final("Both child artifacts were read and integrated; the independent grader checks the result."))
    raise ValueError(f"Unexpected parent request phase {phase}")


def respond(request):
    state["requests"] += 1
    assert state["requests"] <= 80, "Unexpected request loop"
    if task["id"] == "delegated-totals":
        return collaborate(request)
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
        elif task["id"] == "interrupted-summary":
            values = json.loads(reads[0]["text"])
            path, text = "summary.json", json.dumps({"count": len(values), "sum": sum(values),
                                                       "maximum": max(values)})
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
            if (task["id"] == "interrupted-summary" and state["step"] == 1
                    and completed_result(request, "read_0") is not None
                    and not interruption_requested.is_set()):
                # Stop the agent during a model request after its file read committed.
                # The interrupted request receives no response; the restarted process
                # must recover its own transcript and issue the request again.
                interruption_requested.set()
                assert restart_ready.wait(30), "Agent was not restarted after the controlled interruption"
                self.close_connection = True
                return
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
        command = ["dotnet", str(repo / "src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll"), "open"]
        if task["id"] == "interrupted-summary":
            first = subprocess.Popen(command, stdin=subprocess.PIPE, text=True, env=environment)
            try:
                first.stdin.write(objective + "\n")
                first.stdin.close()
                assert interruption_requested.wait(45), "First agent did not reach the controlled interruption"
                # Interrupt only the held model request. A progress reply can still be committing;
                # killing that at-most-once delivery would require separate operator resolution.
                deadline = time.monotonic() + 10
                with sqlite3.connect(data / "store/agent.sqlite") as database:
                    while database.execute(
                        "SELECT COUNT(*) FROM calls WHERE kind <> 'model' AND state <> 'settled'"
                    ).fetchone()[0]:
                        assert time.monotonic() < deadline, "Non-model Calls did not settle before interruption"
                        time.sleep(0.01)
            finally:
                first.kill()
                first.wait(timeout=5)
                restart_ready.set()
            completed = subprocess.run(command, input="", text=True, env=environment,
                                       timeout=task["timeoutSeconds"] - 50)
            print("Interrupted a running model request and restarted the same store.")
        else:
            completed = subprocess.run(command, input=objective, text=True, env=environment,
                                       timeout=task["timeoutSeconds"] - 5)
    finally:
        server.shutdown()
        worker.join()
    finished = (state["phases"] and all(phase == 7 if role == "parent" else phase == 4
                                        for session, phase in state["phases"].items()
                                        for role in [state["roles"][session]])
                and state["children"] == {"east", "west"}) if task["id"] == "delegated-totals" else state["step"] == 5
    if state["failure"] or not finished:
        print(f"Scripted fixture failed: step={state['step']}, phases={state['phases']}, "
              f"children={state['children']}, error={state['failure']}", file=sys.stderr)
        sys.exit(2)
    sys.exit(completed.returncode)
