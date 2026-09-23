"""Linux process-level shared-host regression. Uses a local fake model only."""
import json
import os
from pathlib import Path
import queue
import signal
import socket
import sqlite3
import subprocess
import tempfile
import threading
import time
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

REPO = Path(__file__).resolve().parents[2]
APP = REPO / "src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll"


def wait_until(predicate, label, seconds=15):
    end = time.monotonic() + seconds
    while not predicate():
        assert time.monotonic() < end, f"timeout: {label}"
        time.sleep(0.02)


class Client:
    def __init__(self, environment, cwd):
        self.child = subprocess.Popen(["dotnet", str(APP), "open"], cwd=cwd,
                                      env=environment, stdin=subprocess.PIPE,
                                      stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        self.events = queue.Queue()
        self.history = []
        def read():
            for line in self.child.stdout:
                self.events.put(json.loads(line))
            self.events.put(None)
        self.reader = threading.Thread(target=read, daemon=True)
        self.reader.start()

    def send(self, value):
        self.child.stdin.write(json.dumps(value) + "\n")
        self.child.stdin.flush()

    def until(self, predicate):
        end = time.monotonic() + 15
        while True:
            event = self.events.get(timeout=max(0.1, end - time.monotonic()))
            assert event is not None, self.child.stderr.read()
            self.history.append(event)
            if predicate(event):
                return event

    def message(self, identity, selector, text):
        self.send(dict(kind="message", id=identity, session=selector, text=text))
        return self.until(lambda e: e.get("id") == identity)

    def close(self):
        if self.child.stdin and not self.child.stdin.closed:
            self.child.stdin.close()
        self.child.wait(timeout=10)
        assert self.child.returncode == 0, self.child.stderr.read()
        self.reader.join(timeout=2)


def host_children(clients):
    found = set()
    for client in clients:
        path = Path(f"/proc/{client.child.pid}/task/{client.child.pid}/children")
        if path.exists():
            for identity in path.read_text().split():
                command = Path(f"/proc/{identity}/cmdline")
                if command.exists() and b"--detach" in command.read_bytes():
                    found.add(int(identity))
    return found


def alive(identity):
    stat = Path(f"/proc/{identity}/stat")
    return stat.exists() and stat.read_text().rsplit(")", 1)[1].split()[0] != "Z"


def run():
    assert os.name == "posix" and Path("/proc").exists(), "Linux test"
    hold = threading.Event()
    entered = threading.Event()
    requests = []
    timer_sent = threading.Event()
    class Provider(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass
        def do_POST(self):
            request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            requests.append(request)
            rendered = json.dumps(request["input"])
            if "hold-response" in rendered:
                entered.set()
                assert hold.wait(15), "test failed to release held response"
            if "schedule-reminder" in rendered and not timer_sent.is_set():
                timer_sent.set()
                due = (datetime.now(timezone.utc) + timedelta(seconds=3)).isoformat().replace("+00:00", "Z")
                output = [dict(type="function_call", call_id="reminder", name="timer",
                               arguments=json.dumps(dict(operation="schedule", due=due, text="reminder-fired")))]
            else:
                output = [dict(type="message", role="assistant",
                               content=[dict(type="output_text", text="done")])]
            body = json.dumps(dict(status="completed", output=output,
                                   usage=dict(input_tokens=10, output_tokens=10))).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

    with tempfile.TemporaryDirectory(prefix="galatea-host-") as temporary, ThreadingHTTPServer(("127.0.0.1", 0), Provider) as provider:
        root = Path(temporary)
        data = root / "data" / "galatea"
        data.mkdir(parents=True)
        work_a, work_b = root / "a", root / "b"
        work_a.mkdir()
        work_b.mkdir()
        (data / "config.json").write_text(json.dumps(dict(model=dict(
            kind="openai-responses", model="fixture", key_env="GALATEA_FIXTURE_KEY",
            max_tokens=1024, base_url=f"http://127.0.0.1:{provider.server_port}/v1"))))
        environment = dict(os.environ, XDG_DATA_HOME=str(root / "data"), GALATEA_FIXTURE_KEY="local-fixture")
        path = data / "clients.socket"
        database = data / "store" / "agent.sqlite"
        server = threading.Thread(target=provider.serve_forever, daemon=True)
        server.start()
        clients, pids = [], set()
        try:
            # Two clients share a host; TuiTests forces both startup candidates behind a barrier.
            first, second = Client(environment, work_a), Client(environment, work_b)
            clients += [first, second]
            assert first.message("a", "a", "hold-response")["kind"] == "accepted"
            assert second.message("b", "b", "ordinary")["kind"] == "accepted"
            assert entered.wait(10)
            pids |= host_children(clients)
            assert len(pids) == 1, f"expected one shared host: {pids}"
            identity = next(iter(pids))
            first.close()
            assert alive(identity), "origin client exit killed host"
            second.send(dict(kind="sessions", id="still-connected"))
            sessions = second.until(lambda e: e.get("id") == "still-connected")["items"]
            bindings = {item["selector"]: item["binding"] for item in sessions}
            assert bindings["a"]["workdir"] == str(work_a), bindings
            assert bindings["b"]["workdir"] == str(work_b), bindings
            assert str(work_b) not in bindings["a"]["read_scope"]
            second.close()
            time.sleep(1.3)
            assert alive(identity), "host exited with a model request still running"
            hold.set()
            wait_until(lambda: not alive(identity), "work completes and idle host exits")
            assert not path.exists(), "socket outlived clean idle shutdown"
            with sqlite3.connect(database) as db:
                assert db.execute("select count(*) from calls where state <> 'settled'").fetchone()[0] == 0
                assert db.execute("select count(*) from calls where kind = 'model'").fetchone()[0] == 2

            # Reopen from a different directory: receipt identity and saved workdir survive.
            third = Client(environment, work_b)
            clients.append(third)
            duplicate = third.message("a", "a", "hold-response")
            assert duplicate["kind"] == "accepted", duplicate
            third.send(dict(kind="sessions", id="reopened"))
            sessions = third.until(lambda e: e.get("id") == "reopened")["items"]
            assert next(e for e in sessions if e["selector"] == "a")["binding"]["workdir"] == str(work_a)
            pids |= host_children([third])
            third.close()
            wait_until(lambda: not path.exists(), "reopened idle host exits")
            with sqlite3.connect(database) as db:
                assert db.execute("select count(*) from calls where kind = 'model'").fetchone()[0] == 2, "redelivery reexecuted model"

            # Reconnect around the idle boundary. Either the old owner admits the
            # request or the readiness handshake joins a new owner; receipts are durable.
            for index, delay in enumerate((0.85, 1.0, 1.1)):
                racing = Client(environment, work_b)
                clients.append(racing)
                receipt = racing.message(f"race-{index}", "a", "ordinary-followup")
                assert receipt["kind"] == "accepted", receipt
                pids |= host_children([racing])
                racing.close()
                time.sleep(delay)
            wait_until(lambda: not path.exists(), "idle-boundary work settles")
            with sqlite3.connect(database) as db:
                assert db.execute("select count(*) from calls where kind = 'model'").fetchone()[0] == 5
                assert db.execute("select count(*) from calls where state <> 'settled'").fetchone()[0] == 0

            # Local parse failures do not kill open; duplicate in-flight ids each
            # receive a receipt before EOF and still create only one durable Input.
            duplicate_client = Client(environment, work_b)
            clients.append(duplicate_client)
            duplicate_client.child.stdin.write('{broken-json\n')
            duplicate_client.child.stdin.flush()
            assert duplicate_client.until(lambda e: e["kind"] == "problem")["kind"] == "problem"
            repeated = dict(kind="message", id="twice", session="a", text="ordinary-followup")
            duplicate_client.send(repeated)
            duplicate_client.send(repeated)
            pids |= host_children([duplicate_client])
            duplicate_client.close()
            events = list(duplicate_client.events.queue)
            assert sum(e is not None and e.get("kind") == "accepted" and e.get("id") == "twice" for e in events) == 2, events
            wait_until(lambda: not path.exists(), "duplicate request settles")
            with sqlite3.connect(database) as db:
                assert db.execute("select count(*) from calls where kind = 'model'").fetchone()[0] == 6

            # A settled timer Call is still a future obligation after every client leaves.
            fourth = Client(environment, work_a)
            clients.append(fourth)
            assert fourth.message("timer", "timer", "schedule-reminder")["kind"] == "accepted"
            pids |= host_children([fourth])
            fourth.close()
            wait_until(timer_sent.is_set, "timer request")
            time.sleep(1.5)
            assert path.exists(), "host exited before pending timer"
            wait_until(lambda: not path.exists(), "timer delivered and host exits")
            with sqlite3.connect(database) as db:
                rows = db.execute("select state from deferred_results").fetchall()
                assert rows and all(row[0] != "pending" for row in rows), rows
            assert any("reminder-fired" in json.dumps(r["input"]) for r in requests), "timer not delivered to model"

            # Half-close still receives durable acknowledgement before server drains output.
            foreground = subprocess.Popen(["dotnet", str(APP), "serve"], env=environment, cwd=work_a,
                                          stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)
            pids.add(foreground.pid)
            wait_until(path.exists, "explicit serve")
            try:
                with socket.socket(socket.AF_UNIX) as peer:
                    peer.settimeout(5)
                    peer.connect(str(path))
                    peer.sendall(b'{"kind":"sessions","id":"half-close"}\n')
                    peer.shutdown(socket.SHUT_WR)
                    packets = [json.loads(line) for line in peer.makefile("r")]
                    assert any(p.get("id") == "half-close" for p in packets), packets
                time.sleep(1.3)
                assert foreground.poll() is None, "persistent serve exited while idle"
                extra = Client(environment, work_b)
                clients.append(extra)
                extra.send(dict(kind="sessions", id="existing-host"))
                extra.until(lambda e: e.get("id") == "existing-host")
                assert not host_children([extra]), "client launched another host despite existing serve"
                extra.close()
            finally:
                foreground.terminate()
                foreground.wait(timeout=10)
                assert foreground.returncode == 0, foreground.stderr.read()
            print("PASS: two clients, shared host, independent cwd, disconnect, pending work, idle exit, timer, redelivery, idle-boundary reconnection, malformed input, duplicate receipts, explicit serve, half-close receipts")
        finally:
            hold.set()
            for client in clients:
                if client.child.poll() is None:
                    client.child.kill()
                    client.child.wait(timeout=5)
            for identity in pids:
                if alive(identity):
                    os.kill(identity, signal.SIGTERM)
                    wait_until(lambda: not alive(identity), "test host cleanup", seconds=10)
            provider.shutdown()
            server.join(timeout=5)


if __name__ == "__main__":
    run()
