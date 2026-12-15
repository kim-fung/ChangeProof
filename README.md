# ChangeProof

**Know exactly what your AI agent did.**

ChangeProof is a free, [MIT-licensed](LICENSE), agent-independent development
preview for **Windows 11 x64**. Its WinUI desktop and standalone CLI share a
local-first .NET engine. Start a session with a coding agent or a custom command,
then check its claims against recorded evidence. No account or AI model is
required for deterministic review.

1. **Launch.** Choose a workspace, task, executable and permissions. MXC
   containment is the default. If it is unavailable, ChangeProof refuses the
   launch. Observation-only mode is a separate, explicitly uncontained choice.
2. **Review.** Compare the result with the files already on disk, including
   uncommitted edits. Inspect process events, native denials, unexpected paths,
   dependency changes and gaps in what the collectors could observe.
3. **Keep a receipt.** Reopen local history, follow a finding to its evidence
   and review the JSON or Markdown export before sharing it.

[See a real, sanitized receipt excerpt](samples/receipt-excerpt.json):
`user-draft.txt` was already dirty and stayed out of the session changes;
`modify.txt` was already dirty **and** changed again. The synthetic run also
created `add.txt` and deleted `delete.txt`. It was observation-only, not proof
of containment, authorship or a signed attestation.

## What works today

| Scope | Status |
| --- | --- |
| Development preview | Workspace snapshots and bounded diffs, root-process evidence, supported MXC policy and denial capture, local history, receipts, optional local analysis, and [review, integrity and selective file tools](docs/review-integrity.md). |
| Separate experiment | The [qualification-only build at `e21fa23`](https://github.com/kimttfung/ChangeProof/tree/e21fa2313375f8e46110f9235e2c0af84cdd3cc7) tests a path for contained Copilot edits. Its companion, model bridge and selected-file workflow are **not on `main`**. See the [guest procedure](https://github.com/kimttfung/ChangeProof/blob/e21fa2313375f8e46110f9235e2c0af84cdd3cc7/docs/windows-execution.md#gate-1-packaged-guest-procedure). |
| Still to prove | A real contained coding task, signed install and upgrade, attended accessibility, model accuracy and distribution readiness. Agent discovery and passing component tests do not establish these outcomes. |

This is **not a production security boundary or a finished release**. See the
[PRD v0.1 assessment and remaining work](docs/release-validation.md#prd-v01-gap-assessment)
for acceptance criteria, evidence and planned capabilities.

## Quick start

Use the .NET 10 LTS SDK/runtime (or a newer SDK targeting .NET 10)
and Windows 11 for Windows execution. The core library
and deterministic fixtures are portable. Restore packages from your configured
NuGet source; the repository does not vendor native binaries.

```powershell
dotnet build ChangeProof.slnx
dotnet test ChangeProof.slnx --no-build
dotnet run --project src\ChangeProof.Cli -- doctor
dotnet run --project src\ChangeProof.Cli -- --help
```

[`doctor`](docs/windows-execution.md#discovery) reports the Windows product
type and build, OS and process architectures, and MXC prerequisites. Check
denial capture and explicit path denial separately. A `null` capability is
unknown, and even a positive host probe does not prove enforcement.

For the packaged WinUI frontend, use the .NET 10 SDK/runtime and WinApp CLI 0.7+
with Windows developer deployment enabled:

```powershell
dotnet build src\ChangeProof.Desktop\ChangeProof.Desktop.csproj -p:Platform=x64
winapp run src\ChangeProof.Desktop\ChangeProof.Desktop.csproj --arch x64 --unique-identity --output-appx-directory "$env:USERPROFILE\ChangeProof-dev-layouts\Desktop-Debug-x64" --devtools off --detach --json
```

Keep the development package layout outside AppData and unique per build
configuration/architecture. See the [desktop guide](src/ChangeProof.Desktop/README.md)
for interaction, packaging and local settings.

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

`--copilot-acp` explicitly selects the named Copilot ACP adapter for the chosen
executable (for example `--agent copilot --copilot-acp --task "Explain this fixture"`).
It appends ACP/stdio arguments, sends the task as an initial prompt and supports
subsequent single-line prompts. Protocol-reported versions are labeled as such;
permission requests are declined. Unsupported client requests, including host
file writes and terminal creation, receive a method-not-found response; the
adapter does not perform those operations. Observation-only and enforced runs
remain separate, and a completed observation-only conversation is not evidence
of contained model access. Other agents' full-screen terminal UIs are not validated.

CLI output is receipt JSON on stdout and live redacted events on stderr. Exit codes
are 0 for completed sessions, 1 for failed/interrupted/cancelled workloads or a
session receipt save failure, 2 for invalid requests, 3 for refused launch, and
130 for cancellation before receipt capture. A save failure reports the session
ID and recovery guidance on stderr, not a successful receipt on stdout.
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
The current isolated-GUI profile rejects `--allow-network` rather than weakening
its restrictions.
`--timeout-seconds N` requests wall-clock cancellation (1 to 86400 seconds);
this is not a CPU or memory quota.

## Browsing session history

`sessions list` still returns an array of full receipts. For a smaller response,
use `--summary`. This PowerShell example requests the next page only if one exists:

```powershell
$page = dotnet run --project src\ChangeProof.Cli -- sessions list --summary --limit 50 --search "package.json" | ConvertFrom-Json
$page.items
if ($page.nextCursor) {
    dotnet run --project src\ChangeProof.Cli -- sessions list --summary --limit 50 --search "package.json" --cursor $page.nextCursor
}
```

Each page contains `items` and `nextCursor` (a string, or `null` on the last
page). Each item contains only `id`, `startedAt`, `status`, `executable`,
`workingDirectory` and `changeCount`. Paths can still be sensitive. Use
`inspect ID` to review the full receipt, including coverage and limitations.
`--limit` (1–100, default 50) and `--cursor` require `--summary`.

Results are newest first, then ascending by ID for equal start times. Pass
the cursor unchanged with the same search and storage directory. It marks
a position, not a frozen result set: deleting the last row does not invalidate
it, and newer sessions appear when you restart from the first page. `--search`
still matches literal text across the entire stored receipt, including fields
omitted from the summary. A selective search may scan many receipts.

## Evidence and privacy

* SHA-256 snapshots identify created, modified, deleted, and uniquely inferable
  renamed files. The baseline captures existing workspace content, including uncommitted edits;
  final changes are compared with that baseline, never automatically reverted.
  A rename requires exactly one removed and one added file with the same hash
  among covered paths. Dependency flags check both names, including
  `requirements-*.txt`, `.csproj`, `.fsproj` and `.vbproj` files.
* Bounded Git metadata reads distinguish staged, unstaged and untracked paths
  in ordinary SHA-1 repositories with index versions 2, 3 or 4. Local branch
  refs may be loose or in a sorted `packed-refs` file. The referenced commit
  and trees still need loose objects. No Git hooks, filters, config includes
  or helpers are executed. Sparse checkouts, extended or conflicted entries,
  ambiguous paths, external gitdirs and unsupported normalization leave Git
  state unknown, not clean. Workspace snapshot comparison is independent of Git.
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
  An exit code of zero is not proof of task completion. Agent protocol errors
  and collector failures remain visible even when the OS reports a successful exit.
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

## Recovering a session

After an interruption or save error, reopen **Session history** or use
`inspect SESSION_ID` with the original `--storage` directory. For `SQLITE_FULL`,
free space or check the quota; for other write errors, check storage access.
Check whether the workload is still running before starting another session.

* If the initial receipt, baseline or a required pre-launch checkpoint cannot
  be saved, ChangeProof does not start the workload. The initial record alone
  has unknown workspace coverage; it is not an empty baseline.
* After launch, a failed checkpoint stops further saves, not the workload.
  The last saved evidence can be incomplete. A `Running` record may still be
  active or may have been interrupted. Reopening history never resumes a
  workload or marks it complete. The latest throttled output may be missing.
* ChangeProof saves the workspace comparison before deterministic review and
  the deterministic receipt before optional model analysis. A pending or
  interrupted review has no saved result for that step. Pruning skips running
  records and records without an end time. Later session updates do not
  recreate a receipt that was deleted or pruned.

## Optional local analysis

ChangeProof builds the receipt summary from recorded evidence, with or without
a model. It separates requested containment from the backend result and reports
net changes against the baseline, dependency files, native MXC denial records
and capture gaps. A changed manifest or lockfile does not prove installation.
Missing records do not rule out attempts. The analysis status refers to
ChangeProof's own review, not to model use by the workload.

Point `run --model-endpoint http://127.0.0.1:PORT/v1/ --model MODEL` at an already
running Foundry Local-compatible OpenAI chat endpoint. ChangeProof does not download
a model or start a service automatically and rejects non-loopback inference endpoints.
The adapter sends at most 12 redacted file-change rows (manifests and lockfiles
first, then other changes in receipt order) and the last 8 `policy.denied`
records from `MXC native captureDenials/block`. It excludes agent reports,
conversations, terminal output, task text, arguments, file contents and diffs.
Requests and responses are each limited to 256 KiB. A refused launch or an
empty selection skips inference.

The receipt discloses the selection size and distinguishes no suggestions from
unavailable analysis. Foundry may return up to three suggestions, each of
which must cite one selected row.
Malformed responses, repeated citations and unknown or mismatched references
are rejected as a whole. A valid citation links to a receipt ID but does not
prove the interpretation. Suggestions remain **unverified** and cannot change
enforcement or session status. Review the referenced evidence independently.
The 95% summary-quality target has not been established.

## Architecture

| Component | Responsibility |
|---|---|
| `ChangeProof.Core` | Contracts, snapshots, orchestration, redaction, SQLite, exports, local analysis |
| `ChangeProof.Execution.Windows` | Explicit observation-only and fail-closed MXC execution adapters |
| `ChangeProof.Cli` | Standalone launch, capability checks, history and receipt export |
| `ChangeProof.Desktop` | Windows WinUI 3 frontend and interactive line-oriented input |
| `ChangeProof.Review` | Optional deterministic review, guarded workspace actions and receipt integrity |

To check a completed or reopened receipt, use
[Review receipt > Check evidence](src/ChangeProof.Desktop/README.md#check-a-receipt-against-a-task-or-claim)
or the CLI examples below. Compare literal expected paths, or check one
structured claim at a time. These are manual checks, not automatic extraction
of claims from an agent's answer. An extra path is a reason to review, not
proof of a violation.

The [JSON receipt schema](schemas/receipt-0.1.schema.json) describes complete
v0.1 exports, not the shortened sample. Markdown includes schema version,
recorded agent version and its source when available, and before/after file
hashes. Missing evidence stays explicit. Integrity can
detect later modification of recorded data; it cannot establish complete capture
or prove a workload's intent. Guarded file operations require explicit isolated
and target roots and hash-matched current state; no automatic machine rollback exists.

```powershell
dotnet run --project src\ChangeProof.Cli -- review SESSION_ID --expected-path example.txt
dotnet run --project src\ChangeProof.Cli -- review SESSION_ID --claim FileChanged --subject example.txt
dotnet run --project src\ChangeProof.Cli -- integrity seal SESSION_ID --output receipt.seal.json
dotnet run --project src\ChangeProof.Cli -- integrity verify SESSION_ID --seal receipt.seal.json
dotnet run --project src\ChangeProof.Cli -- workspace preview SESSION_ID --isolated-root ISOLATED --target-root TARGET --path example.txt
```

`workspace apply` accepts the same explicit roots and selected paths plus
`--confirm-workspace-write`. The target must still match the recorded baseline,
and isolated files must match the final hashes. Guarded rollback is a process-local
library API, not a durable CLI undo promise. Windows fixed-NTFS regular-file
creations/edits are supported; deletions and inferred renames are preview-only.
See [review and integrity trust boundaries](docs/review-integrity.md).
Integrity signing accepts an existing
PEM key via `--signing-key`; verification can require the corresponding independently
trusted key with `--trusted-key`. An unsigned seal is not an authenticity guarantee:
an attacker able to replace both the receipt and seal can recompute them.

See [CONTRIBUTING.md](CONTRIBUTING.md) for extension boundaries and safe fixture
guidance. ChangeProof's own source uses the [MIT license](LICENSE); redistributed
dependencies retain their separate [third-party terms and notices](THIRD-PARTY-NOTICES.txt).
The MXC native toolchain notice inventory has a documented
[upstream verification gap](licenses/Microsoft.Mxc.Sdk-1.2.0/REDISTRIBUTION-STATUS.txt);
the preview is not a certified public binary release.
