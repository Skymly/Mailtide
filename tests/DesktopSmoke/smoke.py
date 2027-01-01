"""Run two real launches of a disposable, trimmed Mailtide probe build.

Windows: python tests/DesktopSmoke/smoke.py
Linux: python3 tests/DesktopSmoke/smoke.py --appimagetool /path/to/appimagetool-x86_64.AppImage
Linux requires a display (or xvfb-run), libsecret, dbus-run-session and gnome-keyring-daemon.
No probe code or launch switches are compiled into normal releases.
"""
from __future__ import annotations

import argparse
import hashlib
import os
from pathlib import Path
import platform
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import time

REPO = Path(__file__).resolve().parents[2]
TOOL_SHA = "ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0"


def appimage(output: Path, publish: Path, tool: Path, runtime: Path | None) -> Path:
    if hashlib.sha256(tool.read_bytes()).hexdigest() != TOOL_SHA:
        raise SystemExit("Expected appimagetool 1.9.1 matching build/Build.cs")
    bundle = output / "Mailtide.AppDir"
    binary = bundle / "usr/bin"
    shutil.copytree(publish, binary)
    for name in ("AppRun", "mailtide.desktop"):
        # WSL may package a Windows checkout. A CR in the shebang breaks AppRun.
        source = (REPO / "packaging/linux" / name).read_bytes()
        (bundle / name).write_bytes(source.replace(b"\r\n", b"\n"))
    (bundle / "AppRun").chmod(0o755)
    (binary / "Mailtide.Desktop").chmod(0o755)
    icon_dir = bundle / "usr/share/icons/hicolor/256x256/apps"
    icon_dir.mkdir(parents=True)
    for directory in (bundle, icon_dir):
        shutil.copy2(REPO / "src/Mailtide.Android/Icon.png", directory / "mailtide.png")
    image = output / "Mailtide-smoke.AppImage"
    cmd = [str(tool), "--appimage-extract-and-run"]
    if runtime:
        cmd += ["--runtime-file", str(runtime.resolve())]
    subprocess.run([*cmd, str(bundle), str(image)], cwd=output, check=True,
                   env=dict(os.environ, ARCH="x86_64", APPIMAGE_EXTRACT_AND_RUN="1"))
    image.chmod(0o755)
    return image


def launch(root: Path, exe: Path, *, html: bool = False) -> None:
    for phase in ("created", "reopened"):
        env = dict(os.environ, MAILTIDE_PROBE_DIRECTORY=str(root), MAILTIDE_PROBE_PHASE=phase,
                   WEBVIEW2_USER_DATA_FOLDER=str(root / "webview"), APPIMAGE_EXTRACT_AND_RUN="1")
        env["MAILTIDE_PROBE_HTML"] = "1" if html else "0"
        env.pop("MAILTIDE_GOOGLE_OAUTH_CLIENT_ID", None)
        env.pop("MAILTIDE_MICROSOFT_OAUTH_CLIENT_ID", None)
        failed = root / "failed"
        marker = root / (phase + ".ok")
        with subprocess.Popen([str(exe)], cwd=root, env=env) as process:
            deadline = time.monotonic() + 120
            try:
                while process.poll() is None:
                    if failed.exists() or time.monotonic() > deadline:
                        break
                    time.sleep(0.1)
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait()
        if failed.exists():
            raise SystemExit(failed.read_text(encoding="utf-8"))
        if process.returncode or not marker.exists() or not (root / "data/mailtide.db").is_file():
            stage = root / "stage"
            detail = stage.read_text(encoding="utf-8") if stage.exists() else "before bootstrap"
            raise SystemExit(f"Probe {phase} failed at {detail} (exit {process.returncode})")
        report = marker.read_text(encoding="utf-8")
        checks = ["store=" + phase, "empty-ui=ok", "lazy-reader=ok", "FTS5=ok", "trigram=ok", "attachment=ok",
                  "outbox=ok", "DPAPI=ok" if os.name == "nt" else "libsecret=ok"]
        if html:
            checks.extend(["html=ok", "engine=WebView2"])
        if phase == "reopened":
            checks.append("layout=ok")
        if not all(check in report for check in checks):
            raise SystemExit("Incomplete desktop probe result")
        print(report, flush=True)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--html", action="store_true", help="Also render and read an offline page in Windows WebView2")
    parser.add_argument("--appimagetool", type=Path,
                        default=REPO / "artifacts/tools/appimagetool-x86_64.AppImage")
    parser.add_argument("--runtime", type=Path, help="Optional locally verified AppImage runtime")
    parser.add_argument("--output", type=Path, default=REPO / ".scratch/mailtide-delivery")
    args = parser.parse_args()
    if platform.system() not in ("Linux", "Windows"):
        raise SystemExit("Requires Windows or Linux x64")
    if args.html and os.name != "nt":
        parser.error("--html requires Windows")
    args.output.mkdir(exist_ok=True, parents=True)
    root = Path(tempfile.mkdtemp(prefix="mailtide-smoke-", dir=args.output)).resolve()
    (root / "probe-only").touch()
    print(f"Evidence directory: {root}", flush=True)
    publish = root / "publish"
    rid = "win-x64" if os.name == "nt" else "linux-x64"
    subprocess.run([args.dotnet, "publish", "src/Mailtide.Desktop", "-c", "Release", "-r", rid,
                    "--self-contained", "true", "-p:PublishTrimmed=true", "-p:MailtideDesktopSmoke=true",
                    "--artifacts-path", str(root / "build"), "-o", str(publish)], check=True, cwd=REPO)
    if os.name == "nt":
        launch(root, publish / "Mailtide.Desktop.exe", html=args.html)
        return
    image = appimage(root, publish, args.appimagetool.resolve(), args.runtime)
    launch_linux(root, image)


def launch_linux(root: Path, image: Path) -> None:
    # The probe needs only a private keyring. Do not activate the desktop
    # portal, whose FUSE mount can outlive the isolated session on WSLg.
    with tempfile.TemporaryDirectory(prefix="mailtide-run-") as temp:
        env = dict(os.environ, HOME=temp, XDG_RUNTIME_DIR=temp, XDG_DATA_HOME=temp + "/data",
                   XDG_CONFIG_HOME=temp + "/config", XDG_CACHE_HOME=temp + "/cache")
        for key in ("DBUS_SESSION_BUS_ADDRESS", "GNOME_KEYRING_CONTROL", "GNOME_KEYRING_PID"):
            env.pop(key, None)
        services = Path(temp, "services")
        services.mkdir()
        shutil.copy2("/usr/share/dbus-1/services/org.freedesktop.secrets.service", services)
        template = Path("/usr/share/dbus-1/session.conf").read_text(encoding="utf-8")
        config, count = re.subn(r"<standard_session_servicedirs\s*/>", f"<servicedir>{services}</servicedir>", template)
        if count != 1:
            raise SystemExit("Cannot isolate D-Bus services for the desktop probe")
        session = Path(temp, "session.conf")
        session.write_text(config, encoding="utf-8")
        subprocess.run(["dbus-run-session", "--config-file=" + str(session), "--",
                        sys.executable, str(Path(__file__).resolve()), "--probe-session",
                        str(root), str(image)], env=env, check=True)


if __name__ == "__main__":
    if sys.argv[1:2] == ["--probe-session"]:
        if not Path(os.environ["HOME"]).name.startswith("mailtide-run-"):
            raise SystemExit("Expected a private keyring session")
        subprocess.run(["gnome-keyring-daemon", "--unlock", "--components=secrets"],
                       input=secrets.token_hex(32).encode(), stdout=subprocess.DEVNULL, check=True)
        launch(Path(sys.argv[2]), Path(sys.argv[3]))
    else:
        main()
