"""Exercise an isolated, standalone MailtideAndroidSmoke APK on a disposable AVD."""

import argparse
import re
import subprocess
import time
from pathlib import Path


PACKAGE = "com.skymly.mailtide.smoke"
AVD = "MailtideDelivery34"


def transition(log, previous, *, resume_after=None):
    """Require a new pause or a higher interactive resume in the same log."""
    events = [int(n or 0) for n in re.findall(r"\b(?:empty-ui=ok resume=(\d+)|paused)\b", log)]
    if len(events) <= len(previous) or events[:len(previous)] != previous:
        return None
    if resume_after is None:
        return events if events[-1] == 0 else None
    return events if events[-1] > resume_after else None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("--serial", required=True)
    parser.add_argument("--upgrade", action="store_true", help="Replace a previous smoke installation")
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    if not re.fullmatch("emulator-[0-9]+", args.serial):
        parser.error("An explicit emulator serial is required")
    if args.apk.name != PACKAGE + "-Signed.apk":
        parser.error("Use the signed package built with MailtideAndroidSmoke=true")

    adb = ["adb", "-s", args.serial]

    def run(*command):
        return subprocess.check_output(
            [*adb, *command], timeout=90, encoding="utf-8", errors="replace"
        ).strip()

    def shell(*command):
        return run("shell", *command)

    def wait_for(description, predicate, timeout=60):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if result := predicate():
                return result
            time.sleep(0.5)
        raise SystemExit("Timed out waiting for " + description)

    run("wait-for-device")
    wait_for("boot", lambda: shell("getprop", "sys.boot_completed") == "1", timeout=180)
    if (shell("getprop", "ro.boot.qemu") != "1"
            or shell("getprop", "ro.boot.qemu.avd_name") != AVD
            or shell("getprop", "ro.product.cpu.abi") != "x86_64"):
        parser.error(f"Expected the dedicated {AVD} x86_64 emulator")

    print("API", shell("getprop", "ro.build.version.sdk"), shell("wm", "size"), flush=True)
    installed = bool(shell("pm", "list", "packages", PACKAGE))
    if installed != args.upgrade:
        parser.error("Use a new AVD for a fresh install or --upgrade to retain the smoke store")
    print(run("install", *(["-r"] if installed else []), str(args.apk)), flush=True)
    shell("input", "keyevent", "KEYCODE_WAKEUP")
    shell("wm", "dismiss-keyguard")
    activity = shell("cmd", "package", "resolve-activity", "--brief", PACKAGE).splitlines()[-1]
    if not activity.startswith(PACKAGE + "/"):
        raise SystemExit("No launcher activity")
    for attempt in range(2):
        shell("am", "force-stop", PACKAGE)
        shell("am", "start", "-W", "-n", activity)
        pid = shell("pidof", PACKAGE)
        if not pid.isdigit():
            raise SystemExit("No running process after launch")

        def stable():
            if shell("pidof", PACKAGE) != pid:
                raise SystemExit(f"Process {pid} exited during acceptance")

        def logs():
            stable()
            return run("logcat", "-d", "--pid", pid, "-v", "brief", "-s", "MailtideSmoke:I")

        state = "reopened" if attempt or installed else "created"
        marker = rf"store={state} SQLite=3\.\d+\.\d+ FTS5=ok trigram=ok Keystore=ok attachment=ok"
        wait_for(f"{state} store and feature checks", lambda: re.search(marker, logs()))
        # Android can recreate the activity before the first interactive frame.
        # Require fresh transitions after each action in this same process.
        initial = wait_for("interactive empty UI", lambda: transition(logs(), [], resume_after=0))
        shell("input", "keyevent", "KEYCODE_HOME")
        paused = wait_for("pause after Home", lambda: transition(logs(), initial))
        shell("am", "start", "-W", "-n", activity)
        wait_for("interactive resume after pause",
                 lambda: transition(logs(), paused, resume_after=initial[-1]))
        time.sleep(5)  # Catch delayed aborts after the first rendered frame.
        stable()
        if args.screenshots:
            args.screenshots.mkdir(parents=True, exist_ok=True)
            (args.screenshots / f"launch-{attempt}.png").write_bytes(
                subprocess.check_output([*adb, "exec-out", "screencap", "-p"], timeout=30)
            )
        print(logs(), flush=True)
    shell("am", "force-stop", PACKAGE)


if __name__ == "__main__":
    main()
