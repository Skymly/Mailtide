"""Local, single-writer task ledger for TASKS.md. No builds, network or Git writes."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import tempfile
from datetime import datetime, timezone

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
DATA = ROOT / ".scratch" / "mailtide-daily-driver"
PLAN = HERE / "TASKS.md"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def load_tasks():
    tasks = {}
    for line in PLAN.read_text(encoding="utf-8-sig").splitlines():
        if not re.match(r"^\|\s*[A-Z]\d", line):
            continue
        cells = [cell.strip() for cell in line.strip("|").split("|")]
        require(len(cells) == 4 and all(cells), f"任务表列错误 {line}")
        key, deps, work, proof = cells
        needs = set() if deps == "-" else set(deps.split(","))
        require(key not in tasks and needs <= tasks.keys(), f"重复、未知或非前序依赖 {key}")
        tasks[key] = (needs, work, proof)
    expected = [f"{chr(g)}{n:02d}" for g in range(65, 81) for n in range(1, 7)]
    require(list(tasks) == expected, "应有 A01 至 P06 的 96 项有序任务")
    require(affected(tasks, "A01") == tasks.keys(), "存在绕过 A01 的分支")
    for key in tasks:
        require("P06" in affected(tasks, key), f"终验遗漏 {key}")
    return tasks


def affected(tasks, key):
    # The table is topologically ordered.
    result = {key}
    for other, (needs, _, _) in tasks.items():
        if result & needs:
            result.add(other)
    return result


def receipt(base, key, name):
    path = (base / name).resolve()
    folder = (base / key).resolve()
    require(folder.parent == base.resolve() and folder.name == key
            and path.is_relative_to(folder) and path.is_file()
            and path.suffix.lower() == ".md", f"请在 {key}/ 下提供独立的 Markdown 记录")
    require(path.read_text(encoding="utf-8-sig").strip(), f"空记录 {name}")
    return digest(path)


def transition(tasks, states, event):
    action, key = event["action"], event["id"]
    require(key in tasks, f"未知任务 {key}")
    state = states.get(key, {}).get("action", "pending")
    if action == "reopen":
        require(state != "pending" and event["note"].strip(), "仅可回开已登记任务，须填写原因")
        for item in affected(tasks, key):
            states.pop(item, None)
        return
    if action == "start":
        require(state in ("pending", "block"), f"{key} 已开始或已完成")
        require(all(e["action"] != "start" for e in states.values()), "已有进行中任务")
        missing = [dep for dep in tasks[key][0] if states.get(dep, {}).get("action") != "pass"]
        require(not missing, f"缺少前置 {sorted(missing)}")
    else:
        require(action in ("pass", "block") and state == "start", f"请先 start {key}")
        require(event["path"] and event["sha256"], "需要证据路径及摘要")
    states[key] = event


def remember_receipt(base, event, used):
    if event["action"] not in ("pass", "block"):
        return
    path = (base / event["path"]).resolve()
    key = event["id"]
    proof = (key, event["sha256"])
    require(path not in used and proof not in used, f"{key} 请使用新文件和新证据")
    used.update((path, proof))


def read_state(tasks, base, used=None):
    if used is None:
        used = set()
    states = {}
    entries = sorted((base / "events").glob("*.json"))
    for number, path in enumerate(entries, 1):
        require(path.name == f"{number:06d}.json", f"事件缺号 {path}")
        event = json.loads(path.read_text(encoding="utf-8"))
        require(event["seq"] == number, f"事件序号不匹配 {path}")
        transition(tasks, states, event)
        remember_receipt(base, event, used)
    stale = []
    for key, event in states.items():
        if event["action"] in ("block", "pass"):
            try:
                ok = receipt(base, key, event["path"]) == event["sha256"]
            except (ValueError, OSError):
                ok = False
            if not ok:
                stale.append(key)
    return states, len(entries), stale


def record(tasks, base, args, states, count, stale, used):
    action, key = args.action, args.id
    require(key in tasks, f"未知任务 {key}")
    require(not stale or action == "reopen", f"证据已变更，请恢复原证据或回开 {stale}")
    event = dict(seq=count + 1, action=action, id=key,
                 utc=datetime.now(timezone.utc).isoformat())
    if action in ("pass", "block"):
        path = (base / args.file).resolve().relative_to(base).as_posix()
        event.update(path=path, sha256=receipt(base, key, path))
        remember_receipt(base, event, used)
    if action == "reopen":
        event.update(note=args.reason)
    transition(tasks, states, event)
    for folder in (base / key, base / "events"):
        require(folder.resolve() == folder, f"不接受重定向目录 {folder}")
        folder.mkdir(parents=True, exist_ok=True)
    dst = base / "events" / f"{count + 1:06d}.json"
    # Publish a complete event once. A concurrent writer cannot overwrite it.
    with tempfile.NamedTemporaryFile(dir=dst.parent, suffix=".tmp", delete=False) as tmp:
        tmp.write((json.dumps(event, ensure_ascii=False) + "\n").encode("utf-8"))
        tmp.flush()
        os.fsync(tmp.fileno())
    try:
        if os.name == "nt":
            # Windows rename refuses an existing target and needs no hard links.
            os.rename(tmp.name, dst)
        else:
            os.link(tmp.name, dst)
    finally:
        Path(tmp.name).unlink(missing_ok=True)
    print(f"{dst.name} {action} {key}")


def run(argv, base=DATA):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="action", required=True)
    for action in ("status", "next", "check", "start", "pass", "block", "reopen", "show"):
        sub = commands.add_parser(action)
        if action not in ("status", "next", "check"):
            sub.add_argument("id")
        if action in ("pass", "block"):
            sub.add_argument("file", help="相对于进度根目录的 Markdown 路径")
        if action == "reopen":
            sub.add_argument("reason")
    args = parser.parse_args(argv or ["next"])
    tasks = load_tasks()
    require(base.resolve() == base, "进度根目录存在重定向")
    used = set()
    states, count, stale = read_state(tasks, base, used)
    if args.action in ("start", "pass", "block", "reopen"):
        record(tasks, base, args, states, count, stale, used)
        states, count, stale = read_state(tasks, base)
    if args.action == "show":
        need, work, proof = tasks[args.id]
        print(args.id, sorted(need), work, proof, states.get(args.id, "pending"), sep="\n")
        return 0
    passed = {k for k, e in states.items() if e["action"] == "pass"}
    current = [k for k, e in states.items() if e["action"] == "start"]
    blocked = [k for k, e in states.items() if e["action"] == "block"]
    ready = [k for k, (deps, _, _) in tasks.items() if k not in states and deps <= passed]
    print(f"登记通过 {len(passed)}/{len(tasks)}  进行中 {current}  阻塞 {blocked}  可开始 {ready}")
    if stale:
        print("证据缺失或变更，请核对后恢复或 reopen", stale)
        return 2
    if current or ready:
        key = (current or ready)[0]
        print("继续" if current else "下一项", key, tasks[key][1])
        print("验收", tasks[key][2])
    elif blocked:
        print("无可直接领取任务，请复核阻塞记录和仍能独立推进的工作。")
    else:
        print("登记齐全。执行者还须核对证据内容与验收候选。")
    return int(args.action == "check" and len(passed) != len(tasks))


if __name__ == "__main__":
    try:
        sys.exit(run(sys.argv[1:]))
    except (ValueError, KeyError, TypeError, OSError) as err:
        sys.exit(f"进度检查失败 {err}")
