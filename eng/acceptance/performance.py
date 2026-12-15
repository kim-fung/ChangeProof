"""Opt-in disk and history measurements for a trusted, built ChangeProof CLI."""

import argparse
from collections import defaultdict
from concurrent.futures import ThreadPoolExecutor, TimeoutError
from contextlib import closing
import hashlib
import html
import json
from pathlib import Path
import re
import shutil
import sqlite3
from statistics import median
import subprocess
import sys
import tempfile
from time import perf_counter

import smoke
from smoke import CheckError, decode_json, require


SAMPLES = 3
FILES = 2048
ROWS = 1000
PAGE = 50
SEARCH = "synthetic-history-match"
MAX_BYTES = 16 * 1024 * 1024


def run_cli(label, argv, root, env):
    # The legacy list returns every receipt. Bound the pipe before parsing,
    # including when a CLI silently ignores the requested page size.
    with ThreadPoolExecutor(1) as reader, subprocess.Popen(
        argv, cwd=root, env=env, stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
    ) as process:
        deadline = perf_counter() + 60
        try:
            data = reader.submit(process.stdout.read, MAX_BYTES + 1).result(timeout=60)
            require(len(data) <= MAX_BYTES, f"{label}: excessive CLI output")
            status = process.wait(timeout=max(0, deadline - perf_counter()))
            require(status == 0, f"{label}: expected exit 0, got {status}")
            return data
        except (TimeoutError, subprocess.TimeoutExpired) as exc:
            raise CheckError(f"{label}: exceeded 60 seconds") from exc
        finally:
            if process.poll() is None:
                process.kill()


def check_run(receipt):
    session_id = smoke.check_receipt(receipt)
    require(re.fullmatch("[0-9a-f]{32}", session_id) and receipt["exitCode"] == 0
            and any(e["kind"] == "process.exited" and e["exitCode"] == 0 for e in receipt["events"])
            and len(receipt["changes"]) == 3
            and all(row["id"] for row in receipt["events"] + receipt["changes"]),
            "invalid session identity, exit or change evidence")
    return session_id


def check_store(store, receipt):
    path = store / "sessions.db"
    require(path.is_file(), "missing session database")
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True)) as db:
        rows = db.execute("SELECT id, status, receipt FROM sessions").fetchall()
    require(len(rows) == 1 and rows[0][:2] == (receipt["id"], "Completed")
            and decode_json("SQLite receipt", rows[0][2]) == receipt,
            "SQLite did not persist the completed receipt")
    return path


def seed_history(cli, root, env, store):
    workspace = smoke.fixture(root, env)
    original = smoke.observe(cli, root, env, workspace, store)
    session_id = check_run(original)
    path = check_store(store, original)
    # Preserve the original timestamps and evidence. All rows tie on started_at;
    # only session ID and a searchable task differ. No other workloads ran.
    rows = [original]

    def copies():
        remaining = 12 * 1024 * 1024
        for i in range(1, ROWS):
            key = f"{i:032x}"
            task = SEARCH if i % 12 == 0 else "synthetic-history-copy"
            row = {**original, "id": key, "launch": {**original["launch"], "task": task}}
            data = json.dumps(row, indent=2)
            remaining -= len(data)
            require(remaining >= 0, "seed receipts exceed the history budget")
            rows.append(row)
            yield key, data, session_id

    with closing(sqlite3.connect(path)) as db, db:
        db.executemany("""
            INSERT INTO sessions (id, started_at, ended_at, status, receipt)
            SELECT ?, started_at, ended_at, status, ? FROM sessions WHERE id = ?
            """, copies())
        require(db.execute("SELECT count(*) FROM sessions").fetchone() == (ROWS,),
                "unexpected seeded history size")
    return original, sorted(rows, key=lambda row: row["id"])


def check_page(page, rows, offset):
    require(isinstance(page, dict) and page.keys() == {"items", "nextCursor"},
            "expected a summary page; this CLI may not support --summary")
    expected = [{
        "id": row["id"], "startedAt": row["startedAt"], "status": row["status"],
        "executable": row["launch"]["executable"], "workingDirectory": row["launch"]["workingDirectory"],
        "changeCount": len(row["changes"]),
    } for row in rows[offset:offset + PAGE]]
    require(page["items"] == expected, "wrong summary fields, IDs or order")
    cursor = page["nextCursor"]
    if offset + PAGE < len(rows):
        require(isinstance(cursor, str) and 0 < len(cursor) <= 1024, "missing or oversized next cursor")
    else:
        require(cursor is None, "unexpected cursor past the last match")
    return cursor


def history(cli, root, env, measure, summary):
    store = root / "history"
    original, rows = seed_history(cli, root, env, store)
    matches = [row for row in rows if row["launch"]["task"] == SEARCH]
    for _ in range(SAMPLES):
        for name, args, expected in (("list", [], rows), ("search", ["--search", SEARCH], matches)):
            command = ["sessions", "list", *args]
            if summary:
                page = [*command, "--summary", "--limit", str(PAGE)]
                first = measure(f"history {name} page 1", store, *page)
                cursor = check_page(first, expected, 0)
                second = measure(f"history {name} page 2", store, *page, "--cursor", cursor)
                require(check_page(second, expected, PAGE) != cursor, "cursor did not advance")
            require(measure(f"history {name}", store, *command) == expected,
                    f"history {name}: wrong receipt contents, IDs or order")
        require(measure("history inspect", store, "inspect", original["id"]) == original,
                "populated history did not reopen the original receipt")
    return (store / "sessions.db").stat().st_size


def check_workspace(workspace, receipt, stable):
    before = {**stable, **smoke.BEFORE, "user-draft.txt": smoke.DRAFT, "modify.txt": smoke.DIRTY_MODIFY}
    after = {**stable, **smoke.AFTER}
    require({p.name for p in workspace.iterdir() if p.name != ".git"} == after.keys()
            and all((workspace / name).read_bytes() == data for name, data in after.items()),
            "unexpected final workspace entries or bytes")
    git = {name: ("unchanged", "unchanged") for name in before}
    git["modify.txt"] = git["user-draft.txt"] = ("unchanged", "modified")
    for stage, files in (("baseline", before), ("final", after)):
        snapshot = receipt[stage]
        require(snapshot["errors"] == snapshot["incompletePaths"] == []
                and len(snapshot["files"]) == FILES
                and {f["path"]: (f["hash"].lower(), f["length"]) for f in snapshot["files"]}
                == {name: (hashlib.sha256(data).hexdigest(), len(data)) for name, data in files.items()},
                f"{stage}: incomplete or incorrect snapshot")
        if stage == "final":
            git.update({"add.txt": ("untracked", "untracked"), "delete.txt": ("unchanged", "deleted")})
        state = snapshot["gitState"]
        require(state["available"] is True and len(state["paths"]) == len(git)
                and {p["path"]: (p["indexStatus"], p["worktreeStatus"]) for p in state["paths"]} == git,
                f"{stage}: incorrect Git evidence")
    for change in receipt["changes"]:
        for field, files in (("beforeHash", before), ("afterHash", after)):
            data = files.get(change["path"])
            require(change[field] == (hashlib.sha256(data).hexdigest().upper() if data is not None else None),
                    "change hash disagrees with the known file bytes")


def check_markdown(data, receipt):
    text = html.unescape(data.decode("utf-8-sig"))
    require(text.startswith("# ChangeProof receipt") and f'**Session:** {receipt["id"]}' in text
            and "**Execution mode:** ObservationOnly" in text
            and text.count("**Baseline Git path:**") == FILES
            and text.count("**Final Git path:**") == FILES + 1, "incomplete Markdown receipt")
    for change in receipt["changes"]:
        require(f'**Evidence ID:** {change["id"]}\n\n**Change:** {change["kind"]}: {change["path"]}' in text
                and all(not change[key] or change[key] in text for key in ("beforeHash", "afterHash")),
                "missing change, ID or hash in Markdown")


def disk(root, env, measure):
    workspace = smoke.fixture(root, env)
    stable = {f"stable-{i:04}.txt": f"fixture {i:04}\n".encode() for i in range(FILES - len(smoke.BEFORE))}
    for name, data in stable.items():
        (workspace / name).write_bytes(data)
    git = shutil.which("git")
    smoke.execute("stage stable files", [git, "add", "--", "stable-*.txt"], workspace, env)
    smoke.execute("commit stable files", [git, "-c", "user.name=Fixture", "-c",
                  "user.email=fixture@example.invalid", "commit", "--quiet", "-m", "stable files"],
                  workspace, env)
    worker = root / "worker.py"
    worker.write_text(smoke.WORKLOAD, encoding="utf-8")
    sizes = []
    ids = set()
    for i in range(SAMPLES):
        if i:
            (workspace / "add.txt").unlink()
            (workspace / "modify.txt").write_bytes(smoke.DIRTY_MODIFY)
            (workspace / "delete.txt").write_bytes(smoke.BEFORE["delete.txt"])
        dirty = smoke.execute("Git baseline", [git, "status", "--porcelain=v1", "-z"], workspace, env)
        require(dirty.stdout.split(b"\0") == [b" M modify.txt", b" M user-draft.txt", b""],
                "wrong dirty Git baseline")
        store = root / f"store-{i}"
        receipt = measure("disk run", store, "run", "--workspace", str(workspace), "--observation-only",
                          "--", sys.executable, "-I", "-S", str(worker))
        session_id = check_run(receipt)
        require(session_id not in ids, "reused session ID")
        ids.add(session_id)
        check_workspace(workspace, receipt, stable)
        sizes.append(check_store(store, receipt).stat().st_size)
        require(measure("disk inspect", store, "inspect", session_id) == receipt, "reopened receipt differs")
        for kind in ("json", "markdown"):
            target = root / f"export-{i}.{kind}"
            data = measure(f"disk export {kind}", store, "export", session_id, "--format", kind,
                           "--confirm-sensitive-export", "--output", str(target), output=target)
            if kind == "json":
                require(decode_json("JSON export", data) == receipt, "JSON export differs from the persisted receipt")
            else:
                check_markdown(data, receipt)
    return median(sizes)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cli", type=Path, required=True, help="built Release executable or DLL")
    parser.add_argument("--summary", action="store_true", help="require and measure summary pages too")
    args = parser.parse_args()
    print(f"benchmark SHA-256: {hashlib.sha256(Path(__file__).read_bytes()).hexdigest()}")
    cli = smoke.built_cli(args.cli)
    samples = defaultdict(list)
    with tempfile.TemporaryDirectory(prefix="changeproof-perf-") as directory:
        root = Path(directory).resolve()
        env = smoke.isolated_env(root)
        env.update(GIT_DEFAULT_HASH="sha1", GIT_ATTR_NOSYSTEM="1", GIT_CEILING_DIRECTORIES=str(root),
                   GIT_AUTHOR_DATE="2000-01-01T00:00:00Z", GIT_COMMITTER_DATE="2000-01-01T00:00:00Z")

        def measure(label, store, command, *options, output=None):
            argv = [*cli, command, "--storage", str(store), *options] if command == "run" else [
                *cli, command, *options, "--storage", str(store)]
            start = perf_counter()
            data = run_cli(label, argv, root, env)
            elapsed = (perf_counter() - start) * 1000
            if output is not None:
                require(output.is_file() and output.stat().st_size <= MAX_BYTES,
                        f"{label}: missing or excessive export")
                data = output.read_bytes()
            samples[label].append((elapsed, len(data)))
            return data if output is not None else decode_json(label, data)

        history_size = history(cli, root, env, measure, args.summary)
        large = root / "large"
        large.mkdir()
        disk_size = disk(large, env, measure)

    print(f"{FILES} files, {ROWS} history rows; summary pages: {'verified' if args.summary else 'not requested'}")
    print(f"SQLite bytes: disk median {disk_size}, history {history_size}")
    for name, values in samples.items():
        times, sizes = zip(*values)
        print(f"{name}: median {median(times):.1f} ms, {median(sizes)} bytes; "
              f"samples (ms): {', '.join(f'{t:.1f}' for t in times)}")


if __name__ == "__main__":
    try:
        main()
    except CheckError as exc:
        sys.exit(f"benchmark failed: {exc}")
    except (OSError, sqlite3.Error, KeyError, TypeError, ValueError, AttributeError) as exc:
        # Never echo arbitrary receipt data, stderr or local paths on failure.
        sys.exit(f"benchmark failed: {type(exc).__name__}")
