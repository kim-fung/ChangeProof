"""Black-box checks for a built ChangeProof CLI; Python 3, Git, no Python packages."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile


BEFORE = {
    "user-draft.txt": b"original draft\n",
    "modify.txt": b"before\n",
    "delete.txt": b"remove me\n",
}
DRAFT = b"uncommitted user draft\n"
DIRTY_MODIFY = BEFORE["modify.txt"] + b"user line before launch\n"
AFTER = {
    "user-draft.txt": DRAFT,
    "modify.txt": DIRTY_MODIFY + b"session line after launch\n",
    "add.txt": b"new\n",
}

# Check the inputs before writing so even an incorrect child cwd is harmless.
WORKLOAD = """\
from pathlib import Path
if not (Path("user-draft.txt").read_bytes() == b"uncommitted user draft\\n"
        and Path("modify.txt").read_bytes() == b"before\\nuser line before launch\\n"
        and Path("delete.txt").read_bytes() == b"remove me\\n"):
    raise SystemExit(4)
with Path("add.txt").open("xb") as file:
    file.write(b"new\\n")
with Path("modify.txt").open("ab") as file:
    file.write(b"session line after launch\\n")
Path("delete.txt").unlink()
"""


class CheckError(Exception):
    pass


def require(condition, reason):
    if not condition:
        raise CheckError(reason)


def isolated_env(root):
    env = {
        key: os.environ[key]
        for key in ("PATH", "SystemRoot", "WINDIR", "COMSPEC", "PATHEXT",
                    "ProgramFiles", "ProgramFiles(x86)", "DOTNET_ROOT", "DOTNET_ROOT_X64")
        if key in os.environ
    }
    home = root / "home"
    temp = root / "tmp"
    for path in (home / "local", home / "roaming", temp):
        path.mkdir(parents=True)
    env.update(
        HOME=str(home), USERPROFILE=str(home), LOCALAPPDATA=str(home / "local"),
        APPDATA=str(home / "roaming"), DOTNET_CLI_HOME=str(home),
        TEMP=str(temp), TMP=str(temp), TMPDIR=str(temp),
        GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1", GIT_TERMINAL_PROMPT="0",
        DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
        DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true",
    )
    return env


def execute(label, argv, cwd, env, expected=0):
    try:
        result = subprocess.run(
            argv, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
            capture_output=True, timeout=60, check=False,
        )
    except subprocess.TimeoutExpired as exc:
        raise CheckError(f"{label}: exceeded 60 seconds") from exc
    except OSError as exc:
        raise CheckError(f"{label}: process start failed (OS error {exc.errno})") from exc
    # Streams may contain receipt data or paths. Report status, never the streams.
    require(result.returncode == expected,
            f"{label}: expected exit {expected}, got {result.returncode}")
    return result


def decode_json(label, data):
    try:
        return json.loads(data)
    except (ValueError, UnicodeError) as exc:
        raise CheckError(f"{label}: expected valid JSON") from exc


def fixture(root, env):
    workspace = root / "synthetic workspace"
    workspace.mkdir()
    template = root / "empty git template"
    template.mkdir()
    git = shutil.which("git")
    require(git is not None, "Git is required")
    for name, contents in BEFORE.items():
        (workspace / name).write_bytes(contents)
    execute("git init", [git, "init", "--quiet", "--initial-branch=main",
            f"--template={template}"], workspace, env)
    execute("git normalization", [git, "config", "core.autocrlf", "false"], workspace, env)
    execute("git add", [git, "add", "--", *BEFORE], workspace, env)
    execute("git commit", [git, "-c", "user.name=Fixture", "-c",
            "user.email=fixture@example.invalid", "commit", "--quiet", "-m", "baseline"],
            workspace, {**env, "GIT_AUTHOR_DATE": "2000-01-01T00:00:00Z",
                        "GIT_COMMITTER_DATE": "2000-01-01T00:00:00Z"})
    (workspace / "user-draft.txt").write_bytes(DRAFT)
    (workspace / "modify.txt").write_bytes(DIRTY_MODIFY)
    dirty = execute("fixture baseline", [git, "status", "--porcelain=v1", "-z"],
                    workspace, env).stdout.split(b"\0")
    require(sorted(entry for entry in dirty if entry) == [b" M modify.txt", b" M user-draft.txt"],
            "fixture did not start with the two intended unstaged edits")
    return workspace


def check_disk(workspace):
    entries = {path.name for path in workspace.iterdir() if path.name != ".git"}
    require(entries == AFTER.keys(), "workspace contains unexpected or missing entries")
    for name, contents in AFTER.items():
        path = workspace / name
        require(path.is_file() and path.read_bytes() == contents, f"unexpected bytes: {name}")


def built_cli(path):
    path = path.resolve()
    require(path.is_file(), "--cli must name the built CLI file")
    for label, file in (("harness", Path(__file__)), ("CLI entry-point file", path)):
        digest = hashlib.sha256()
        with file.open("rb") as stream:
            for block in iter(lambda: stream.read(1024 * 1024), b""):
                digest.update(block)
        print(f"{label} SHA-256: {digest.hexdigest()}")
    if path.suffix.lower() == ".dll":
        dotnet = shutil.which("dotnet")
        require(dotnet is not None, "dotnet is required for a framework-dependent DLL")
        return [dotnet, str(path)]
    return [str(path)]


def check_doctor(cli, root, env):
    storage = root / "unused doctor store"
    marker = root / "doctor-should-not-launch.txt"
    result = execute("doctor", [
        *cli, "doctor", "--storage", str(storage), "--", sys.executable, "-I", "-S", "-c",
        "import pathlib,sys; pathlib.Path(sys.argv[1]).touch(exist_ok=False)", str(marker),
    ], root, env)
    require(not storage.exists() and not marker.exists(), "doctor created storage or ran a workload")
    require(len(result.stdout) <= 16384 and root.name.encode() not in result.stdout,
            "doctor returned excessive data or disclosed a fixture path")
    report = decode_json("doctor", result.stdout)
    require(isinstance(report, dict) and all(isinstance(report.get(key), dict)
            for key in ("observation", "mxc", "host", "mxcProbe")), "missing doctor diagnostics")
    mxc, host, probe = report["mxc"], report["host"], report["mxcProbe"]
    require(report["observation"].get("available") is True and isinstance(mxc.get("available"), bool)
            and mxc.get("supportsContainment") is mxc["available"] and isinstance(mxc.get("limitations"), list)
            and all(isinstance(report.get(key), str) for key in ("localAnalysis", "storage", "probeScope")),
            "doctor omitted legacy fields or diagnostic scope")
    require(host.get("isWindows") is (os.name == "nt") and all(
        isinstance(host.get(key), str) and host[key] for key in ("osVersion", "osArchitecture", "processArchitecture")),
        "missing OS or process architecture")
    if os.name == "nt":
        windows = sys.getwindowsversion()
        product = {1: "client", 2: "server", 3: "server"}.get(windows.product_type, "unknown")
        require(host.get("osBuild") == windows.build and host.get("windowsProduct") in (product, "unknown"),
                "incorrect Windows build or product type")
        require(probe.get("status") in ("completed", "runtimeUnavailable", "processContainerUnavailable", "probeError"),
                "invalid Windows probe status")
    else:
        require("osBuild" in host and host["osBuild"] is None and host.get("windowsProduct") == "notWindows"
                and probe.get("status") == "windowsRequired" and not mxc["available"],
                "non-Windows doctor misreported Windows support")
    for key in ("processContainer", "baseContainer", "needsDaclAugmentation",
                "baseContainerWithoutDaclAugmentation", "captureDenials",
                "filesystemDeniedPaths", "isolatedGuiPrerequisites"):
        require(key in probe and (probe[key] is None or isinstance(probe[key], bool)),
                f"missing or invalid doctor flag: {key}")


def observe(cli, root, env, workspace, store):
    worker = root / "synthetic worker.py"
    worker.write_text(WORKLOAD, encoding="utf-8")
    result = execute("observation-only run", [
        *cli, "run", "--workspace", str(workspace), "--storage", str(store),
        "--observation-only", "--", sys.executable, "-I", "-S", str(worker),
    ], root, env)
    check_disk(workspace)
    receipt = decode_json("observed receipt", result.stdout)
    require(isinstance(receipt, dict) and receipt, "missing observed receipt")
    return receipt


def refuse(cli, root, env, workspace, store, policy_options=()):
    marker = workspace / "should-not-launch.txt"
    require(not marker.exists(), "refusal marker already present")
    result = execute("unavailable enforced run", [
        *cli, "run", "--workspace", str(workspace), "--storage", str(store),
        *policy_options,
        "--", sys.executable, "-I", "-S", "-c",
        "import pathlib,sys; pathlib.Path(sys.argv[1]).touch(exist_ok=False)", str(marker),
    ], root, env, expected=3)
    require(not marker.exists(), "refused workload created its marker")
    receipt = decode_json("refusal receipt", result.stdout)
    require(isinstance(receipt, dict) and receipt, "missing refusal receipt")
    return receipt


def reopened_listing(cli, root, env, store):
    history = decode_json("sessions list", execute("sessions list", [
        *cli, "sessions", "list", "--storage", str(store),
    ], root, env).stdout)
    require(isinstance(history, list) and len(history) == 1, "expected one persisted session")
    require(history[0], "persisted session listing contains an empty entry")
    return history[0]


def check_inspect(cli, root, env, store, row, session_id, receipt):
    require(row == receipt, "legacy sessions list must return the full stored receipt")
    inspected = decode_json("inspect", execute("inspect", [
        *cli, "inspect", session_id, "--storage", str(store),
    ], root, env).stdout)
    require(inspected == receipt, "fresh inspect did not return the original receipt")


def check_summary(cli, root, env, store, receipt):
    listing = [*cli, "sessions", "list", "--storage", str(store)]
    page = decode_json("summary page", execute("summary page", [
        *listing, "--summary", "--limit", "1", "--search", receipt["id"],
    ], root, env).stdout)
    expected = {key: receipt[key] for key in ("id", "startedAt", "status")}
    expected.update({key: receipt["launch"][key] for key in ("executable", "workingDirectory")})
    expected["changeCount"] = len(receipt["changes"])
    require(page == {"items": [expected], "nextCursor": None}, "incorrect summary shape or unexpected evidence")
    for flags in (["--limit", "1"], ["--summary", "--limit", "0"],
                  ["--summary", "--cursor", "invalid"], ["--summary", "--summary"]):
        result = execute("invalid history options", [*listing, *flags], root, env, expected=2)
        require(not result.stdout and result.stderr, "invalid options exposed a listing or lacked a diagnostic")


def check_exports(cli, root, env, store, session_id, receipt):
    for kind, suffix in (("json", "json"), ("markdown", "md")):
        target = root / f"export.{suffix}"
        execute(f"{kind} export", [*cli, "export", session_id, "--format", kind,
                "--storage", str(store), "--confirm-sensitive-export", "--output", str(target)],
                root, env)
        require(target.is_file(), f"{kind} export file missing")
        if kind == "json":
            require(decode_json("JSON export", target.read_bytes()) == receipt,
                    "JSON export changed the persisted receipt")
        else:
            text = target.read_text(encoding="utf-8-sig")
            require(text.lstrip().startswith("#") and session_id in text,
                    "Markdown export does not identify this session")
            require(all(name in text for name in ("add.txt", "modify.txt", "delete.txt")),
                    "Markdown export does not describe the fixture changes")


def check_receipt(receipt):
    require(receipt.get("schemaVersion") == "0.1", "unexpected receipt version")
    require(receipt.get("status") == "completed" and receipt.get("endedAt"),
            "workload did not produce a completed receipt")
    require(receipt.get("contained") is False
            and receipt.get("launch", {}).get("policy", {}).get("mode") == "observationOnly",
            "observation-only run was mislabeled as contained")
    changes = {row["path"]: row for row in receipt.get("changes", [])}
    require({path: row["kind"] for path, row in changes.items()}
            == {"add.txt": "created", "modify.txt": "modified", "delete.txt": "deleted"},
            "receipt does not match the three controlled changes")
    before = {row["path"]: row for row in receipt["baseline"]["files"]}
    after = {row["path"]: row for row in receipt["final"]["files"]}
    expected_before = {**BEFORE, "user-draft.txt": DRAFT, "modify.txt": DIRTY_MODIFY}
    for path, value in expected_before.items():
        require(before[path]["hash"].lower() == hashlib.sha256(value).hexdigest(),
                f"baseline hash is not the user's pre-session bytes: {path}")
    for path, value in AFTER.items():
        require(after[path]["hash"].lower() == hashlib.sha256(value).hexdigest(),
                f"final hash disagrees with disk: {path}")
    require("delete.txt" not in after, "deleted file remained in final snapshot")
    git_state = receipt["baseline"].get("gitState") or {}
    require(git_state.get("available") is True, "safe Git baseline unavailable")
    git_paths = {row["path"]: row for row in git_state.get("paths", [])}
    for path in ("modify.txt", "user-draft.txt"):
        require(git_paths.get(path, {}).get("worktreeStatus") == "modified",
                f"pre-existing unstaged edit not independently identified: {path}")
    diff = changes["modify.txt"].get("diff") or ""
    require("user line before launch" in diff and "session line after launch" in diff,
            "diff does not distinguish the user's baseline from the session edit")
    events = receipt.get("events", [])
    require({"process.started", "process.exited"} <= {row["kind"] for row in events},
            "observed root lifecycle is missing")
    evidence_ids = [row["id"] for row in events] + [row["id"] for row in changes.values()]
    require(len(evidence_ids) == len(set(evidence_ids)), "duplicate evidence IDs")
    for finding in receipt.get("findings", []):
        require(set(finding["evidenceIds"]) <= set(evidence_ids), "dangling finding reference")
    limitations = " ".join(receipt.get("limitations", [])).lower()
    require(all(word in limitations for word in ("observation", "concurrent", "child")),
            "coverage or attribution limitations were omitted")
    require(all("attribut" in row["attribution"].lower() for row in changes.values()),
            "change attribution caveat missing")
    return receipt["id"]


def check_refusal(receipt):
    require(receipt.get("status") == "refused" and receipt.get("contained") is False,
            "unavailable enforcement did not record explicit refusal")
    require(any(row.get("kind") == "executionRefused" and row.get("message")
                for row in receipt.get("events", [])), "explicit refusal evidence missing")
    require(receipt.get("exitCode") is None
            and not any(row.get("kind") == "process.started"
                        for row in receipt.get("events", [])),
            "prelaunch refusal incorrectly reported a workload lifecycle or exit")


def write_excerpt(path, receipt):
    excerpt = {
        "artifactKind": "receipt-excerpt-not-an-attestation",
        "source": "Actual synthetic acceptance run; host metadata and streams omitted",
        "schemaVersion": receipt["schemaVersion"],
        "status": receipt["status"],
        "contained": receipt["contained"],
        "executionMode": receipt["launch"]["policy"]["mode"],
        "preexistingUnstagedPaths": [
            row["path"] for row in receipt["baseline"]["gitState"]["paths"]
            if row["worktreeStatus"] == "modified"
        ],
        "changes": [
            {key: row[key] for key in ("kind", "path", "beforeHash", "afterHash", "attribution")}
            for row in receipt["changes"]
        ],
    }
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("x", encoding="utf-8") as file:
        json.dump(excerpt, file, indent=2)
        file.write("\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cli", type=Path, required=True, help="built executable or DLL")
    parser.add_argument("--expect-refusal", action="store_true",
                        help="also exercise refusal on Windows after confirming MXC is unavailable")
    parser.add_argument("--sample-excerpt", type=Path,
                        help="create a sanitized, explicitly labeled excerpt from the successful run")
    args = parser.parse_args()
    required = ["setup", "doctor diagnostics", "observed workload", "receipt evidence and coverage",
                "reopened listing", "persisted inspect", "bounded history summary", "JSON and Markdown exports"]
    test_refusal = os.name != "nt" or args.expect_refusal
    refusal_cases = ["refusal exit and no-launch marker", "explicit refusal reason"]
    policy_refusal_cases = ["unsupported policy exit and no-launch marker",
                           "explicit prelaunch policy refusal"]
    if test_refusal:
        required.extend(refusal_cases)
    if os.name == "nt":
        required.extend(policy_refusal_cases)
    results = dict.fromkeys([*required, *refusal_cases, *policy_refusal_cases,
                            "Windows enforced host", "attended terminal"], "not-run")
    if os.name != "nt":
        results["Windows enforced host"] = "unsupported"

    def check(name, operation, *params):
        try:
            result = operation(*params)
        except CheckError as exc:
            reason = str(exc)
        except OSError as exc:
            reason = f"OS error {exc.errno} ({type(exc).__name__})"
        except UnicodeError:
            reason = "invalid text encoding"
        else:
            results[name] = "passed"
            return result
        results[name] = "failed"
        print(f"{name}: {reason}", file=sys.stderr)
        return None

    with tempfile.TemporaryDirectory(prefix="changeproof-acceptance-") as directory:
        root = Path(directory)

        def setup():
            cli = built_cli(args.cli)
            env = isolated_env(root)
            return cli, env, fixture(root, env)

        prepared = check("setup", setup)
        if prepared:
            cli, env, workspace = prepared
            check("doctor diagnostics", check_doctor, cli, root, env)
            store = root / "observed store"
            receipt = check("observed workload", observe, cli, root, env, workspace, store)
            if receipt is not None:
                session_id = check("receipt evidence and coverage", check_receipt, receipt)
                row = check("reopened listing", reopened_listing, cli, root, env, store)
                if session_id and row:
                    check("persisted inspect", check_inspect, cli, root, env, store,
                          row, session_id, receipt)
                    check("bounded history summary", check_summary, cli, root, env, store, receipt)
                    check("JSON and Markdown exports", check_exports, cli, root, env,
                          store, session_id, receipt)
            if test_refusal:
                refused = check("refusal exit and no-launch marker", refuse, cli, root,
                                env, workspace, root / "refused store")
                if refused:
                    check("explicit refusal reason", check_refusal, refused)
            if os.name == "nt":
                refused = check(policy_refusal_cases[0], refuse, cli, root, env, workspace,
                                root / "unsupported policy store",
                                ("--allow-isolated-gui", "--allow-network"))
                if refused:
                    check(policy_refusal_cases[1], check_refusal, refused)
            if args.sample_excerpt and all(results[case] == "passed" for case in required):
                write_excerpt(args.sample_excerpt, receipt)

    for case, status in results.items():
        print(f"{status:11} {case}")
    return int(any(results[case] != "passed" for case in required))


if __name__ == "__main__":
    sys.exit(main())
