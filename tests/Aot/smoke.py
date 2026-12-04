"""Linux release qualification. All Galatea children see only the copied executable."""

import contextlib
import ctypes
import gzip
import json
import os
import shlex
import shutil
import signal
import socket
import sqlite3
import struct
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

import provider
from terminal import Terminal, triangle

ROOT = Path(__file__).resolve().parents[2]
GOLDEN = ROOT / "tests/Galatea.App.Tests/Golden"


def wait_for(test, description, seconds=12):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        value = test()
        if value:
            return value
        time.sleep(0.05)
    raise TimeoutError(description)


def assert_gone(*pids):
    def gone():
        for pid in pids:
            # An orphan can already be dead but still await its subreaper.
            with contextlib.suppress(ChildProcessError):
                os.waitpid(pid, os.WNOHANG)
        return all(not Path(f"/proc/{pid}").exists() for pid in pids)

    wait_for(gone, f"processes survived their owner: {pids}", 3)


def cleanup_descendants():
    def empty():
        # Reaping each generation exposes even descendants that made a new
        # session or failed before publishing their fixture marker.
        while True:
            try:
                pid, _ = os.waitpid(-1, os.WNOHANG)
            except ChildProcessError:
                return True
            if not pid:
                break
        for children in Path("/proc/self/task").glob("*/children"):
            for child in children.read_text().split():
                with contextlib.suppress(ProcessLookupError):
                    pid = int(child)
                    group = os.getpgid(pid)
                    if group == os.getpgrp():
                        os.kill(pid, signal.SIGKILL)
                    else:
                        os.killpg(group, signal.SIGKILL)
        return False

    wait_for(empty, "could not reap smoke descendants", 10)


def configure(executable, root, work, data, env, url):
    cfg = data / "config.json"
    providers = {
        k: {"kind": k, "key_env": "AOT_KEY", "base_url": url}
        for k in ["openai", "openai-compat", "anthropic"]
    }
    cfg.write_text(json.dumps({"providers": {"openai": providers["openai"]}}))
    with Terminal(executable, ["setup"], env, work) as term:
        term.expect(r"Text\s*only")
        term.send(b"\t\r")
        term.expect(r"Choose\s*a\s*provider", 30)
        term.send(b"\r")
        term.expect(r"environment\s*key\s*is\s*ready")
        term.send(b"\r")
        term.expect(r"Save\s*&\s*finish")
        term.send(b"\x13")
        term.finish()
    config = json.loads(cfg.read_text())
    assert config["model"] == {"provider": "openai", "model": "gpt-4o"}, config
    print("setup saved", config["model"], flush=True)

    helper = root / "fixture.py"
    shutil.copyfile(Path(provider.__file__), helper)
    mcp_pid, hook_log = root / "mcp.pid", root / "hooks"
    config.update(
        providers=providers,
        mcp=[{"prefix": "local", "command": sys.executable, "args": [str(helper), "mcp", str(mcp_pid)]}],
        hooks={
            "post_tool_use": [
                {
                    "matcher": "mcp__local__echo",
                    "command": "exec " + shlex.join([sys.executable, str(helper), "hook", str(hook_log)]),
                }
            ]
        },
    )
    cfg.write_text(json.dumps(config))
    return mcp_pid, hook_log


def prepare_images(work):
    for name in provider.FILES[:-1]:
        shutil.copyfile(GOLDEN / name, work / name)
    jpeg = (work / "four.jpg").read_bytes()
    exif = bytes.fromhex("FFE1002245786966000049492A0008000000010012010300010000000600000000000000")
    (work / "rotated.jpg").write_bytes(jpeg[:2] + exif + jpeg[2:])


def verify_providers(cli, srv, work, hook_log):
    groups = set()

    def check_hook_exit():
        hooks = [json.loads(line) for line in hook_log.read_text().splitlines()]
        assert len(hooks) == len(groups) + 1, hooks
        event, leader, group, child = hooks[-1]
        assert event["event"] == "post_tool_use" and leader == group and group not in groups, hooks
        assert_gone(leader, child)
        groups.add(group)

    srv.after_tools = check_hook_exit
    for kind, route in [
        ("openai", "responses"),
        ("openai-compat", "chat/completions"),
        ("anthropic", "messages"),
    ]:
        output = cli(
            "-p",
            "--permission-mode",
            "bypass",
            "--provider",
            kind,
            "--model",
            "gpt-4o",
            "--output-format",
            "stream-json",
            "Exercise the release fixture",
        )
        frames = [json.loads(line) for line in output.splitlines()]
        deltas = [f["data"]["text"] for f in frames if f.get("event") == "session.delta"]
        assert "AOT-stream-ok" in "".join(deltas), (kind, deltas)
        assert any(f.get("event") == "turn_finished" for f in frames)
        requests = srv.requests["/v1/" + route]
        assert len(requests) == 2 and "MCP_REPLY_7351" in json.dumps(requests[-1]), str(requests[-1])[
            -4000:
        ]
        assert "fts-golden" in json.dumps(requests[-1]), str(requests[-1])[-1800:]
        received = list(provider.images(requests[-1]))
        assert len(received) == len(provider.FILES), [len(x) for x in received]
        for name in ("four.png", "four.jpg", "four.webp", "linear.png"):
            assert (work / name).read_bytes() in received
        assert any(
            x.startswith(b"\x89PNG") and struct.unpack(">II", x[16:24]) == (2048, 28) for x in received
        )
        (rotated,) = [
            x for x in received if x.startswith(b"\xff\xd8") and x != (work / "four.jpg").read_bytes()
        ]
        frame = rotated.index(b"\xff\xc0")
        assert struct.unpack(">HH", rotated[frame + 5 : frame + 9]) == (48, 32)
        print(
            kind,
            len(requests),
            "HTTP POSTs,",
            len(frames),
            "NDJSON frames,",
            len(received),
            "verified images",
            flush=True,
        )
    assert not srv.errors, srv.errors
    assert len(groups) == 3, groups
    return groups


def finish_with_worker(term, worker):
    # Observe the grandchild's wait status before the TUI reaps it. SEIZE leaves
    # the worker running and needs only the harness's own descendant permissions.
    ptrace = ctypes.CDLL(None, use_errno=True).ptrace
    PTRACE_SEIZE, PTRACE_CONT = 0x4206, 7

    def trace(request, sig=0):
        if ptrace(request, worker, None, sig) == -1:
            raise OSError(ctypes.get_errno(), os.strerror(ctypes.get_errno()))

    trace(PTRACE_SEIZE)
    term.send(b"\x03")

    def exited():
        term.pump(0.05)
        pid, status = os.waitpid(worker, os.WNOHANG)
        if pid == 0:
            return False
        if os.WIFSTOPPED(status):
            trace(PTRACE_CONT, os.WSTOPSIG(status))
            return False
        code = os.waitstatus_to_exitcode(status)
        assert code == 0, f"avatar worker exit {code}"
        return True

    wait_for(exited, "avatar worker exit")
    term.finish()


def verify_stages(executable, root, work, data, env, selector):
    shutil.copytree(GOLDEN / "companion", data / "companions/golden")
    prefs = data / "tui.json"
    prefs.write_text(json.dumps({"companion": {"mode": "golden", "display": "chars"}}))
    with Terminal(executable, ["attach", selector], env, work) as term:
        term.expect(r"Context\s*compacted")
        # The golden pose has a long border fitted with legacy-computing glyphs
        # from the embedded atlas. This also distinguishes the pixel/Braille fallbacks.
        term.expect(r"🬂{5,}")
        term.send(b"\x03")
        term.finish()
    print("PTY attach: Golden companion Chars frame", flush=True)
    model = work / "triangle.pmx"
    triangle(model)
    prefs.write_text(json.dumps({"avatar": {"model": str(model), "display": "kitty"}}))
    (icd,) = Path("/usr/share/vulkan/icd.d").glob("lvp_icd*.json")
    metrics = root / "frames.json"
    gpu_env = dict(
        env,
        VK_DRIVER_FILES=str(icd),
        VK_ICD_FILENAMES=str(icd),
        GALATEA_GPU="llvmpipe",
        GALATEA_GPU_BACKEND="vulkan",
        GALATEA_FRAME_METRICS=str(metrics),
    )
    with Terminal(executable, ["attach", selector], gpu_env, work) as term:
        term.expect("\x1b_Ga=T,f=100", 45)

        def read_frame():
            term.pump(0.05)
            return term.png()

        dimensions = wait_for(read_frame, "complete worker PNG")
        children = Path(f"/proc/{term.pid}/task")
        child_ids = {int(pid) for f in children.glob("*/children") for pid in f.read_text().split()}
        (worker,) = [
            pid for pid in child_ids if b"--avatar-worker\x00" in Path(f"/proc/{pid}/cmdline").read_bytes()
        ]
        assert os.path.samefile(f"/proc/{worker}/exe", executable)
        finish_with_worker(term, worker)
    count = json.loads(metrics.read_text())["completedFrames"]
    assert count > 0 and not Path(f"/proc/{worker}").exists()
    print("llvmpipe self-spawned worker:", count, "read-back frames,", dimensions, "RGB PNG, exit 0", flush=True)


def run(exe, root):
    app = root / "app"
    work = root / "workspace"
    home = root / "home"
    data = home / ".galatea"
    bins = root / "path"
    for d in [app, work, data, bins]:
        d.mkdir(parents=True)
    executable = app / "galatea"
    shutil.copy2(exe, executable)
    for tool in ["sh", "bash", "git", "bwrap", "setsid", "env"]:
        (bins / tool).symlink_to(shutil.which(tool))
    env = {
        "HOME": str(home),
        "GALATEA_HOME": str(data),
        "PATH": str(bins),
        "DOTNET_ROOT": "",
        "TERM": "xterm-256color",
        "COLORTERM": "truecolor",
        "LANG": "C.UTF-8",
        "AOT_KEY": "local-only",
        "XDG_RUNTIME_DIR": str(home),
        "TMPDIR": str(root),
    }
    home.chmod(0o700)
    assert not shutil.which("dotnet", path=env["PATH"])
    # Adopt and reap orphaned grandchildren on CI runners whose PID 1 is not an init.
    PR_SET_CHILD_SUBREAPER = 36
    if ctypes.CDLL(None, use_errno=True).prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0):
        raise OSError(ctypes.get_errno(), "PR_SET_CHILD_SUBREAPER")

    def cli(*args, measured=False, override=None):
        cmd = [executable, *args]
        if measured:
            cmd = ["/usr/bin/time", "-o", root / "rss", "-f", "%M", *cmd]
        start = time.perf_counter()
        p = subprocess.run(
            cmd,
            cwd=work,
            env=override or env,
            stdin=subprocess.DEVNULL,
            capture_output=True,
            check=False,
            timeout=90,
            text=True,
        )
        if p.returncode:
            raise RuntimeError(f"{args} ({p.returncode}): {p.stderr} {p.stdout[-2600:]}")
        if measured:
            print(
                f"{' '.join(args)}: {(time.perf_counter() - start) * 1000:.2f} ms, "
                f"peak RSS {(root / 'rss').read_text().strip()} KiB",
                flush=True,
            )
        return p.stdout

    assert "Usage: galatea" in cli("--help", measured=True)
    with provider.server() as srv, contextlib.ExitStack() as cleanup:
        threading.Thread(target=srv.serve_forever, daemon=True).start()
        cleanup.callback(srv.shutdown)
        url = f"http://127.0.0.1:{srv.server_port}/v1"
        mcp_pid, hook_log = configure(executable, root, work, data, env, url)
        store = data / "agent/galatea.sqlite"
        store.parent.mkdir(exist_ok=True)
        store.write_bytes(
            gzip.decompress((ROOT / "tests/Galatea.Agent.Tests/Golden/v1.sqlite.gz").read_bytes())
        )
        prepare_images(work)
        assert not (data / "host.sock").exists()
        with Terminal(executable, ["attach", "golden"], env, work) as client:
            client.expect(r"Context\s*compacted", 40)
            keeper = cleanup.enter_context(socket.socket(socket.AF_UNIX))
            keeper.connect(str(data / "host.sock"))
            status = json.loads(cli("status", "--json", measured=True))
            host = status["pid"]
            assert Path(f"/proc/{host}/exe").readlink() == executable, status
            client.send(b"\x03")
            client.finish()
        print("Supervisor auto-started the copied executable, host PID", host, flush=True)
        listing = cli("list")
        assert listing.startswith("golden\tidle\t") and listing.rstrip().endswith("\t/work"), listing
        print("frozen v1 list:", listing.strip(), flush=True)
        hooks = verify_providers(cli, srv, work, hook_log)
        mcp, group, server_child = json.loads(mcp_pid.read_text())
        assert mcp == group and group not in hooks
        print("MCP tool output reached all 3 endpoints; MCP and 3 hooks led distinct process groups", flush=True)

        verify_stages(executable, root, work, data, env, listing.split("\t")[0])
        # getpgid also succeeds for zombies. Verify the sleep is still live and owned by MCP.
        state, parent, child_group = Path(f"/proc/{server_child}/stat").read_text().rsplit(")", 1)[1].split()[:3]
        assert state not in ("Z", "X") and (int(parent), int(child_group)) == (mcp, group)
        cli("stop")
        assert_gone(mcp, server_child)
        keeper.close()
        exit_info = wait_for(lambda: os.waitid(os.P_PID, host, os.WEXITED | os.WNOHANG), "auto-started host exit")
        assert exit_info.si_code == os.CLD_EXITED and exit_info.si_status == 0, exit_info
        try:
            leftover = os.waitpid(-1, os.WNOHANG)
        except ChildProcessError:
            pass
        else:
            raise AssertionError(f"unreaped children after stop: {leftover}")
        assert not (data / "host.sock").exists()
        assert list(app.iterdir()) == [executable] and not (work / "avatar").exists()
        backup = root / "backup"
        cli("backup", str(backup))
        restored = root / "restored"
        cli("restore", str(backup), override=dict(env, GALATEA_HOME=str(restored)))
        with sqlite3.connect((restored / "agent/galatea.sqlite").as_uri() + "?mode=ro", uri=True) as db:
            assert db.execute("pragma user_version").fetchone() == (1,)
            assert db.execute("pragma journal_mode").fetchone() == ("wal",)
            assert db.execute(provider.SQL).fetchall() == [("fts-golden",)]
        print("stop, process groups, backup/restore: clean; restored WAL/FTS5 v1 row", flush=True)


if __name__ == "__main__":
    def terminate(signum, _frame):
        raise SystemExit(128 + signum)

    signal.signal(signal.SIGTERM, terminate)
    with tempfile.TemporaryDirectory(prefix="ga-aot-") as tmp:
        try:
            run(Path(sys.argv[1]).resolve(), Path(tmp))
        finally:
            cleanup_descendants()
