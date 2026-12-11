# ChangeProof

**Know exactly what your AI agent did.**

ChangeProof is an agent-independent, local-first Windows developer utility that
records an execution interval, compares workspace snapshots, and produces
evidence-backed JSON and Markdown receipts. The WinUI desktop and standalone CLI
share the same portable .NET evidence engine.

**Development preview, not a production security boundary.** A passing deterministic
test suite does not establish that a real coding agent works interactively under
MXC. See the release validation notes for observed and outstanding release gates.
No account or downloaded AI model is required for deterministic review.

## Quick start

Use the .NET SDK (9.0.200 or later, for `.slnx` support), the .NET 8 runtime for
the CLI/tests, and Windows 11 for Windows execution. The core library
and deterministic fixtures are portable. Restore packages from your configured
NuGet source; the repository does not vendor native binaries.

```powershell
dotnet build ChangeProof.slnx
dotnet test ChangeProof.slnx --no-build
dotnet run --project src\ChangeProof.Cli -- doctor
dotnet run --project src\ChangeProof.Cli -- --help
```

The default execution mode requests MXC containment. Unsupported capabilities or
failed container creation refuse the launch; there is no unrestricted fallback.
Use a harmless disposable directory when trying the explicitly uncontained mode:

```powershell
$workspace = Join-Path $env:TEMP ("changeproof-demo-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory $workspace | Out-Null
dotnet run --project src\ChangeProof.Cli -- run --workspace $workspace --observation-only -- pwsh -NoProfile -Command "'hello' | Set-Content example.txt"
dotnet run --project src\ChangeProof.Cli -- sessions list
dotnet run --project src\ChangeProof.Cli -- inspect SESSION_ID
dotnet run --project src\ChangeProof.Cli -- export SESSION_ID --format markdown --confirm-sensitive-export
```

Workload arguments after `--` are passed as separate process arguments, not joined
into a shell command. `--agent claude|codex|copilot|opencode` selects a configured
executable; availability is not a claim of validated interactive integration.
For more complex arguments use the custom command form above. A local `agents.json`
object in the storage directory can map additional names to executable paths.

CLI output is receipt JSON on stdout and live redacted events on stderr. Exit codes
are 0 for completed sessions, 1 for failed/cancelled workloads, 2 for invalid
requests, 3 for refused launch, and 130 for cancellation before receipt capture.
`--storage PATH` selects local storage (default `%LOCALAPPDATA%\ChangeProof`);
storage and monitored workspace must not overlap. `sessions delete ID` and
`sessions prune --days 30` explicitly remove local records. Exporting to `--output`
creates a new file and refuses to overwrite an existing one.

Advanced runs can repeat `--read-only PATH`, `--writable PATH`, `--deny PATH`,
and `--env NAME` before the command separator. Environment forwarding copies only
explicitly selected values (plus backend-required OS directory variables).
Network access is requested with `--allow-network`; `--require-denial-capture`
requires supported denial evidence. Unsupported combinations fail rather than
weakening policy. In observation-only mode, these grants cannot constrain the host.
`--allow-isolated-gui` separately opts into Win32 GUI initialization in an isolated
MXC UI namespace where supported; it does not permit host clipboard, input injection,
desktop/system-setting access. The strict GUI-disabled default is unchanged and
ChangeProof never retries a failed strict launch using a more permissive profile.

## Evidence and privacy

* SHA-256 snapshots identify created, modified, deleted, and uniquely inferable
  renamed files. The baseline captures existing workspace content, including uncommitted edits;
  final changes are compared with that baseline, never automatically reverted.
  Staged, unstaged and untracked states are separately captured using bounded
  managed Git index-v2/loose-object reads. No Git hooks, filters, config includes
  or helpers are executed. Unsupported formats, external gitdirs/worktrees,
  packed HEAD objects and normalization are explicitly unknown, not assumed clean.
* Every workspace delta is marked potentially unattributed: concurrent external
  changes cannot be proven to originate from the workload.
* UTF-8 diffs are bounded to 128 KiB files, 4000 combined lines, and a 16 MiB
  snapshot text budget. Binary files
  retain hash evidence. `.git`, dependency/build directories and links are
  excluded; skipped or failed captures are disclosed. Unreadable/unstable
  paths/subtrees cannot produce definitive change classifications. Sensitive-pattern
  files and text matching redaction rules have hashes only; retained diff text
  has a separate aggregate 2 Mi-character budget.
* Root-process events and available backend observations are not an exhaustive
  command trace. Shell builtins, descendants, registry and network activity are
  not assumed observable. Confirmed policy denials must come from backend evidence.
* Local SQLite retains receipts and hashes, not raw snapshot file contents.
  Redaction is best effort, not a guarantee: review before sharing receipts.
  Process output, diffs, arguments and filenames can still be sensitive.
* Observation-only is **not isolation**: the workload has the current user's
  permissions, including potential access to session data and other host resources.
  Third-party agents and runtimes have their own network and authentication behavior.
  In particular, MXC Windows release binaries send Required diagnostic data to
  Microsoft; local receipt storage does not disable that SDK telemetry. Review
  [the backend privacy disclosure](docs/windows-execution.md) before enabling MXC
  where zero third-party telemetry is required.
* A running receipt with no end timestamp may represent an interrupted application;
  it is not evidence that a workload is still alive or capture completed.

## Optional local analysis

Point `run --model-endpoint http://127.0.0.1:PORT/v1/ --model MODEL` at an already
running Foundry Local-compatible OpenAI chat endpoint. ChangeProof does not download
a model or start a service automatically and rejects non-loopback inference endpoints.
Only structured, redacted evidence is submitted. Findings with missing or invalid
evidence references are not treated as verified. Evidence references establish
traceability, not the factual correctness of generated prose. Endpoint failures are
visible limitations; deterministic receipts remain usable without a model.

## Architecture

| Component | Responsibility |
|---|---|
| `ChangeProof.Core` | Contracts, snapshots, orchestration, redaction, SQLite, exports, local analysis |
| `ChangeProof.Execution.Windows` | Explicit observation-only and fail-closed MXC execution adapters |
| `ChangeProof.Cli` | Standalone launch, capability checks, history and receipt export |
| `ChangeProof.Desktop` | Windows WinUI 3 frontend and interactive line-oriented input |
| `ChangeProof.Review` | Optional deterministic review, guarded workspace actions and receipt integrity |

The receipt format is versioned in `schemas\receipt-0.1.schema.json`. Integrity can
detect later modification of recorded data; it cannot establish complete capture
or prove a workload's intent. Guarded file operations require explicit isolated
and target roots and hash-matched current state; no automatic machine rollback exists.

```powershell
dotnet run --project src\ChangeProof.Cli -- review SESSION_ID --claim FileChanged --subject example.txt
dotnet run --project src\ChangeProof.Cli -- integrity seal SESSION_ID --output receipt.seal.json
dotnet run --project src\ChangeProof.Cli -- integrity verify SESSION_ID --seal receipt.seal.json
dotnet run --project src\ChangeProof.Cli -- workspace preview SESSION_ID --isolated-root ISOLATED --target-root TARGET --path example.txt
```

`workspace apply` accepts the same explicit roots and selected paths plus
`--confirm-workspace-write`. The target must still match the recorded baseline,
and isolated files must match the final hashes. Guarded rollback is a process-local
library API, not a durable CLI undo promise. Integrity signing accepts an existing
PEM key via `--signing-key`; verification can require the corresponding independently
trusted key with `--trusted-key`. An unsigned seal is not an authenticity guarantee:
an attacker able to replace both the receipt and seal can recompute them.

See [CONTRIBUTING.md](CONTRIBUTING.md) for extension boundaries and safe fixture
guidance. Distributed under the [MIT license](LICENSE).
