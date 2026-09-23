"""Linux PTY qualification of the real client against a scripted local server.

Run after the solution build: python3 tests/terminal/smoke.py
This checks protocol/input behavior, not real-window IME or copy usability.
"""
import fcntl
import json
import os
from pathlib import Path
import pty
import queue
import select
import signal
import socket
import struct
import subprocess
import tempfile
import termios
import threading
import time

REPO = Path(__file__).resolve().parents[2]
APP = REPO / "src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll"


def run():
    with tempfile.TemporaryDirectory(prefix="galatea-tui-pty-") as data:
        agent = Path(data) / "galatea"
        agent.mkdir()
        listener = socket.socket(socket.AF_UNIX)
        listener.bind(str(agent / "clients.socket"))
        listener.listen(1)
        listener.settimeout(10)
        primary, secondary = pty.openpty()
        fcntl.ioctl(secondary, termios.TIOCSWINSZ, struct.pack("HHHH", 24, 90, 0, 0))
        child = subprocess.Popen(
            ["dotnet", str(APP)], stdin=secondary, stdout=secondary, stderr=secondary,
            env={**os.environ, "XDG_DATA_HOME": data, "TERM": "xterm-256color"},
            cwd=REPO, start_new_session=True,
        )
        os.close(secondary)
        output = bytearray()
        requests = queue.Queue()
        peer = None
        try:
            peer, _ = listener.accept()
            peer.settimeout(10)

            def receive():
                try:
                    with peer.makefile("r", encoding="utf-8") as reader:
                        for line in reader:
                            requests.put(json.loads(line))
                except (OSError, ValueError) as error:
                    requests.put(error)

            threading.Thread(target=receive, daemon=True).start()

            def pump():
                readable, _, _ = select.select([primary], [], [], 0.02)
                if readable:
                    try:
                        chunk = os.read(primary, 65536)
                    except OSError:
                        chunk = b""
                    output.extend(chunk)
                    # Answer the console cursor-position query; no human terminal exists here.
                    if b"\x1b[6n" in chunk:
                        os.write(primary, b"\x1b[1;1R")
                if child.poll() is not None:
                    raise AssertionError(f"client exited {child.returncode}: {output[-3000:]!r}")

            def until(condition, description):
                deadline = time.monotonic() + 8
                while not condition():
                    if time.monotonic() > deadline:
                        raise AssertionError(f"timeout: {description}: {output[-3000:]!r}")
                    pump()

            def next_request():
                until(lambda: not requests.empty(), "request")
                request = requests.get_nowait()
                assert isinstance(request, dict), request
                return request

            def emit(packet):
                peer.sendall((json.dumps(packet, ensure_ascii=False) + "\n").encode())

            handshake = next_request()
            assert handshake["kind"] == "initialize", handshake
            emit({"kind": "ready", "id": handshake["id"], "items": []})
            until(lambda: b"new session" in output, "initial render")
            os.write(primary, b"hello\r")
            first = next_request()
            assert first["kind"] == "message" and first["text"] == "hello", first
            selected = first["session"]
            emit({"kind": "accepted", "id": first["id"], "session": "s", "input": "i", "sequence": 1})
            emit({"kind": "session", "session": "s", "selector": selected, "parent": None,
                  "state": "working", "goal": None,
                  "binding": {"model": "fake", "reasoning_effort": None, "workdir": str(REPO),
                              "tools": [], "read_scope": [], "write_scope": []},
                  "balance": None, "tokens_charged": 0, "blocked_calls": [], "running_calls": 1,
                  "context": {"estimated_tokens": 10, "window_tokens": 1000}})
            emit({"kind": "call", "session": "s", "call": "turn", "target": "model", "state": "running",
                  "sequence": 2, "attempt": "a", "arguments": None, "result": None, "problem": None, "retry_at": None})
            until(lambda: b"10/1000 context" in output, "session snapshot")
            draft = "中文草稿\nsecond line"
            os.write(primary, b"\x1b[200~" + draft.encode() + b"\x1b[201~")
            emit({"kind": "delta", "session": "s", "turn": "turn", "attempt": "a", "content_kind": "text", "text": "stream-visible"})
            until(lambda: b"stream-visible" in output, "stream while editing")
            assert requests.empty(), "pasted newline submitted a message"
            # Commit output and resize while the multiline draft remains in the editor.
            emit({"kind": "reply", "session": "s", "call": "reply", "sequence": 3, "text": "committed-answer", "turn": "turn", "attempt": "a"})
            until(lambda: b"committed-answer" in output, "committed reply")
            fcntl.ioctl(primary, termios.TIOCSWINSZ, struct.pack("HHHH", 18, 60, 0, 0))
            os.kill(child.pid, signal.SIGWINCH)
            os.write(primary, b"\r")
            submitted = next_request()
            assert submitted["text"] == draft, submitted
            # Type continuously while unrelated results repeatedly enter scrollback.
            expected = "abcdefghijklmnopqrstuvwxyz0123456789"
            for index, character in enumerate(expected):
                os.write(primary, character.encode())
                emit({"kind": "reply", "session": "background", "call": f"r{index}",
                      "sequence": 4 + index, "text": f"background-{index}"})
                pump()
            until(lambda: b"background-35" in output, "concurrent replies")
            os.write(primary, b"\r")
            typed = next_request()
            assert typed["text"] == expected, ("lost input while committing output", typed)
            os.write(primary, b"\x1b")
            cancelled = next_request()
            assert cancelled["kind"] == "control" and cancelled["control"] == "cancel", cancelled
            assert cancelled["session"] == selected, cancelled
            # A refused creation must restore both the first message and text queued behind it.
            os.write(primary, f"/new rejected {REPO}\r".encode())
            until(lambda: b"New session: rejected" in output, "new selector")
            os.write(primary, b"first draft\r")
            refused = next_request()
            os.write(primary, b"second draft\r")
            deadline = time.monotonic() + 0.15
            while time.monotonic() < deadline:
                pump()
            assert requests.empty(), "message escaped before the creation receipt"
            emit({"kind": "problem", "id": refused["id"], "text": "creation refused"})
            until(lambda: b"creation refused" in output, "creation refusal")
            deadline = time.monotonic() + 0.15
            while time.monotonic() < deadline:
                pump()
            os.write(primary, b"\r")
            retry = next_request()
            assert retry["text"] == "first draft\nsecond draft", retry
            assert retry["workdir"] == str(REPO), retry
            os.write(primary, b"\x03")
            deadline = time.monotonic() + 8
            while child.poll() is None and time.monotonic() < deadline:
                readable, _, _ = select.select([primary], [], [], 0.05)
                if readable:
                    try:
                        output.extend(os.read(primary, 65536))
                    except OSError:
                        break
            child.wait(timeout=3)
            assert child.returncode == 0, output[-3000:]
            assert b"\x1b[?1049h" not in output, "client entered alternate buffer"
            print("PASS: real client PTY, streaming, Chinese multiline paste, creation refusal and drafts, resize, cancel, exit")
        finally:
            if child.poll() is None:
                child.kill()
                child.wait()
            if peer is not None:
                peer.close()
            listener.close()
            os.close(primary)


if __name__ == "__main__":
    run()
