"""Exercise real terminal entry points using only the Python standard library."""

import base64
import contextlib
import errno
import fcntl
import os
import pty
import re
import select
import signal
import struct
import subprocess
import termios
import time
import zlib


ROWS, COLUMNS = 40, 120
WIDTH, HEIGHT = COLUMNS * 8, ROWS * 16


def check_triangle(width, height, scanlines):
    assert (width, height) == (WIDTH, HEIGHT), (width, height)
    stride = 1 + 3 * width
    assert len(scanlines) == height * stride
    # Check patches well inside the narrow top and wide base, plus the backdrop
    # at the same x coordinates. The studio light produces a neutral gray face.
    for y, inside, outside in [
        (200, (480,), (340, 620)),
        (500, (340, 480, 620), (160, 800)),
    ]:
        for row in range(y - 3, y + 4):
            start = row * stride
            assert scanlines[start] == 1, "expected PNG Sub filter"
            rgb = bytearray(scanlines[start + 1 : start + stride])
            for i in range(3, len(rgb)):
                rgb[i] = (rgb[i] + rgb[i - 3]) & 255
            for centers, expected, tolerance in [(inside, (97, 98, 99), 25), (outside, (22, 26, 29), 12)]:
                for center in centers:
                    for x in range(center - 3, center + 4):
                        pixel = rgb[3 * x : 3 * x + 3]
                        assert all(abs(a - b) <= tolerance for a, b in zip(pixel, expected)), (
                            x, row, tuple(pixel), expected
                        )


class Terminal:
    def __init__(self, exe, args, env, cwd):
        self.fd, slave = pty.openpty()
        try:
            fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack("HHHH", ROWS, COLUMNS, WIDTH, HEIGHT))
            self.process = subprocess.Popen(
                ["setsid", "--ctty", exe, *args], cwd=cwd, env=env, stdin=slave, stdout=slave, stderr=slave
            )
        except BaseException:
            os.close(self.fd)
            raise
        finally:
            os.close(slave)
        self.pid = self.process.pid
        self.output = bytearray()

    def send(self, data):
        os.write(self.fd, data)

    def pump(self, seconds):
        until = time.monotonic() + seconds
        while time.monotonic() < until:
            if select.select([self.fd], [], [], max(0, until - time.monotonic()))[0]:
                try:
                    data = os.read(self.fd, 65536)
                except OSError as exc:
                    if exc.errno == errno.EIO:
                        break
                    raise
                if not data:
                    break
                self.output.extend(data)
                if len(self.output) > 32 * 1024 * 1024:
                    raise ValueError("Excess terminal output")

    def plain(self):
        return re.sub(rb"\x1b\[[0-?]*[ -/]*[@-~]", b"", self.output).decode(errors="replace")

    def expect(self, pattern, timeout=12):
        until = time.monotonic() + timeout
        while time.monotonic() < until:
            self.pump(0.1)
            if self.process.poll() is not None:
                raise RuntimeError(f"PTY exited {self.process.returncode}: {self.plain()[-3200:]}")
            if re.search(pattern, self.plain(), re.IGNORECASE):
                return
        raise RuntimeError(f"PTY did not show {pattern!r}: {self.plain()[-2200:]}")

    def png(self):
        # Kitty transmits a base64 PNG in one or more APC messages.
        start = self.output.find(b"\x1b_Ga=T,f=100,")
        if start < 0:
            return None
        payload = bytearray()
        for chunk in re.finditer(rb"\x1b_G([^;]+);([A-Za-z0-9+/=]+)\x1b\\", self.output[start:]):
            payload.extend(chunk[2])
            if b"m=0" in chunk[1]:
                png = base64.b64decode(payload, validate=True)
                assert png.startswith(b"\x89PNG\r\n\x1a\n")
                offset = 8
                compressed = bytearray()
                while offset < len(png):
                    length, tag = struct.unpack_from(">I4s", png, offset)
                    data = png[offset + 8 : offset + 8 + length]
                    (crc,) = struct.unpack_from(">I", png, offset + 8 + length)
                    assert zlib.crc32(tag + data) == crc
                    if tag == b"IHDR":
                        width, height, depth, color, *_ = struct.unpack(">IIBBBBB", data)
                        assert depth == 8 and color == 2
                    elif tag == b"IDAT":
                        compressed.extend(data)
                    elif tag == b"IEND":
                        pixels = zlib.decompress(compressed)
                        check_triangle(width, height, pixels)
                        return width, height
                    offset += length + 12
                raise ValueError("Missing PNG terminator")
        return None

    def finish(self):
        until = time.monotonic() + 10
        while time.monotonic() < until:
            self.pump(0.1)
            if self.process.poll() is not None:
                if self.process.returncode != 0:
                    raise RuntimeError("PTY failed: " + self.plain()[-1800:])
                return
        raise TimeoutError("PTY did not exit: " + self.plain()[-1400:])

    def __enter__(self):
        return self

    def __exit__(self, *_):
        try:
            # The leader can exit before its worker or before setsid establishes the group.
            self.process.kill()
            with contextlib.suppress(ProcessLookupError):
                os.killpg(self.pid, signal.SIGKILL)
            self.process.wait()
            with contextlib.suppress(ChildProcessError):
                while True:
                    os.waitpid(-self.pid, 0)
        finally:
            os.close(self.fd)


def triangle(path):
    # A PMX 2.0 double-sided white triangle with one bone and specular material.
    with path.open("wb") as f:

        def pack(fmt, *items):
            f.write(struct.pack("<" + fmt, *items))

        def text(value):
            data = value.encode()
            pack("i", len(data))
            f.write(data)

        pack("4sf9B", b"PMX ", 2.0, 8, 1, 0, 4, 4, 4, 4, 4, 4)
        for s in ("triangle", "", "", ""):
            text(s)
        pack("i", 3)
        for x, y in [(-1, 0), (0, 2), (1, 0)]:
            pack("8fBif", x, y, 0, 0, 0, -1, 0, 0, 0, 0, 1)
        pack("6i", 3, 0, 1, 2, 0, 1)
        text("metal")
        text("")
        pack("11fB5fiiBBi", 1, 1, 1, 1, 1, 1, 1, 32, 0.1, 0.1, 0.1, 1, 0, 0, 0, 1, 1, -1, -1, 0, 0, -1)
        text("")
        pack("ii", 3, 1)
        text("root")
        text("")
        pack("3fiiH3f4i", 0, 0, 0, -1, 0, 0, 0, 0, 0, 0, 0, 0, 0)
