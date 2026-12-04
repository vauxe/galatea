"""Verify every resolved Linux ELF dependency, including transitive libraries."""

import os
import re
import subprocess
import sys
from pathlib import Path

binary = Path(sys.argv[1])
env = {"PATH": os.defpath, "LC_ALL": "C"}
deps = subprocess.check_output(["ldd", binary], env=env, text=True)
print(deps, end="")
allowed = {
    "libc.so.6",
    "libm.so.6",
    "libgcc_s.so.1",
    "libstdc++.so.6",
    "libdl.so.2",
    "libpthread.so.0",
    "librt.so.1",
    "ld-linux-x86-64.so.2",
    "ld-linux-aarch64.so.1",
}
roots = [Path(p).resolve() for p in ("/lib", "/lib64", "/usr/lib", "/usr/lib64")]
for entry in deps.splitlines():
    line = entry.strip()
    if re.fullmatch(r"linux-vdso\.so\.1 \(0x[0-9a-f]+\)", line):
        continue
    match = re.fullmatch(r"(?:(\S+) => )?(/\S+) \(0x[0-9a-f]+\)", line)
    if not match:
        sys.exit("Unresolved or unexpected ldd entry: " + line)
    path = Path(match[2])
    if (
        (match[1] or path.name) not in allowed
        or path.name not in allowed
        or not any(path.resolve(strict=True).is_relative_to(root) for root in roots)
    ):
        sys.exit("Unexpected shared library: " + line)
versions = subprocess.check_output(["readelf", "--version-info", "--wide", binary], env=env, text=True)
maximum = max(tuple(map(int, s.split("."))) for s in re.findall(r"Name: GLIBC_(\d+(?:\.\d+)+)", versions))
size = binary.stat().st_size
print(f"{size} bytes ({size / 2**20:.3f} MiB); highest GLIBC_" + ".".join(map(str, maximum)))
