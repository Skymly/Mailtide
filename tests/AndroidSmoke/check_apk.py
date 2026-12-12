"""Verify APK native alignment, dependencies and the resolved SQLite AAR."""

import argparse
import hashlib
import json
import re
import struct
from pathlib import Path
from zipfile import ZIP_STORED, ZipFile


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def inspect_elf(data, abi, name):
    # The supported targets are little-endian ELF64. Read the program and
    # dynamic headers directly so this check also runs on Windows without NDK.
    require(data.startswith(b"\x7fELF\x02\x01"), f"{name}: expected little-endian ELF64")
    machine, = struct.unpack_from("<H", data, 18)
    require(machine == {"x86_64": 62, "arm64-v8a": 183}[abi], f"{name}: wrong architecture")
    ph, sh = struct.unpack_from("<QQ", data, 32)
    psize, pn, ssize, sn = struct.unpack_from("<HHHH", data, 54)
    alignments = [struct.unpack_from("<Q", data, start + 48)[0]
                  for start in range(ph, ph + psize * pn, psize)
                  if struct.unpack_from("<I", data, start)[0] == 1]  # PT_LOAD
    sections = [struct.unpack_from("<IIQQQQIIQQ", data, start)
                for start in range(sh, sh + ssize * sn, ssize)]
    needed = []
    for section in sections:
        if section[1] == 6:  # SHT_DYNAMIC
            offset, size, link = section[4:7]
            strings = sections[link][4]
            for tag, value in struct.iter_unpack("<QQ", data[offset:offset + size]):
                if tag == 1:  # DT_NEEDED
                    start = strings + value
                    needed.append(data[start:data.index(0, start)].decode("ascii"))
    if name.endswith("/libe_sqlite3.so"):
        print(abi, "PT_LOAD", alignments, "DT_NEEDED", needed, flush=True)
        require("libc.so" in needed, f"{abi}: missing Android libc")
    require(alignments and min(alignments) >= 16384, f"{name}: needs 16 KiB alignment")
    require(all(dep.endswith(".so") for dep in needed), f"{name}: non-Android dependencies {needed}")


def inspect_sqlite(data, abi):
    version = re.search(rb"\x00(3\.\d+\.\d+)\x00", data)
    require(version, f"{abi}: cannot identify SQLite version")
    print(abi, "SQLite", version[1].decode(), "SHA256", hashlib.sha256(data).hexdigest())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("--assets", type=Path, default="src/Mailtide.Android/obj/project.assets.json")
    parser.add_argument("--arm64-only", action="store_true")
    parser.add_argument("--require-aot", action="store_true", help="Require the three Mailtide Mono AOT libraries")
    args = parser.parse_args()

    assets = json.loads(args.assets.read_text(encoding="utf-8-sig"))
    libraries = assets["libraries"]
    require(not any(name.startswith("SQLitePCLRaw.lib.e_sqlite3/") for name in libraries),
            "Desktop SQLite package resolved for Android")
    package, = [name for name in libraries if name.startswith("SQLitePCLRaw.lib.e_sqlite3.android/")]
    print("Resolved", package)
    aar, = [file for folder in assets["packageFolders"]
            for file in (Path(folder) / libraries[package]["path"]).rglob("*.aar")]
    expected = ["arm64-v8a"] if args.arm64_only else ["arm64-v8a", "x86_64"]
    with ZipFile(aar) as source, ZipFile(args.apk) as apk:
        names = [n for n in apk.namelist() if n.endswith("/libe_sqlite3.so")]
        require(sorted(names) == [f"lib/{abi}/libe_sqlite3.so" for abi in expected],
                f"Unexpected, missing or duplicate SQLite entries: {names}")
        native = [n for n in apk.namelist() if n.startswith("lib/") and n.endswith(".so")]
        require(len(native) == len(set(native)), "Duplicate native entries")
        require({name.split("/")[1] for name in native} == set(expected), "Unexpected ABI in native entries")
        with args.apk.open("rb") as raw:
            for name in native:
                abi = name.split("/")[1]
                data = apk.read(name)
                inspect_elf(data, abi, name)
                if name in names:
                    inspect_sqlite(data, abi)
                    require(data == source.read("jni/" + name[4:]), f"{abi}: SQLite did not come from the AAR")
                info = apk.getinfo(name)
                if info.compress_type == ZIP_STORED:
                    raw.seek(info.header_offset + 26)
                    offset = info.header_offset + 30 + sum(struct.unpack("<HH", raw.read(4)))
                    require(offset % 16384 == 0, f"{name}: uncompressed entry is not page aligned")
        for abi in expected:
            libs = [n for n in native if n.startswith(f"lib/{abi}/")]
            aot = [n for n in libs if "/libaot-" in n]
            if args.require_aot:
                for project in ("Core", "UI", "Android"):
                    require(f"lib/{abi}/libaot-Mailtide.{project}.dll.so" in aot, f"{abi}: missing {project} AOT")
            print(abi, len(libs), "aligned libraries,", len(aot), "Mono AOT")


if __name__ == "__main__":
    main()
