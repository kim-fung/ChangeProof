# Release validation

The deterministic review workflow operates without a local AI model. Test the
built CLI with a synthetic workload, not an agent account, a developer's real
workspace, or an example receipt copied into the store. A successful observed
session is evidence about that session, **not** proof of containment.
Optional local-model analysis is a separate evaluation. Neither a model with
valid citations nor a passing deterministic smoke run establishes a 95%
model-accuracy target.

## PRD v0.1 gap assessment

**2026-12-14: development preview, not a release.** The goal is a receipt that
answers five questions: what ran, what changed relative to the user's edits,
what was denied, what looks unexpected, and what needs review? The preview
records evidence for a chosen session, not proof of who made every change.
The tables distinguish code available here from validation still needed.
P0 is the MVP focus; P1 and P2 describe the wider product, not additional
conditions for every preview build.

The [hosted Ubuntu and Windows checks for the previous preview](https://github.com/kimttfung/ChangeProof/actions/runs/49430842845)
passed at `b3b6d35df95a9211403ba71ea13864d6fbcbfe99`. That run predates
the new desktop review, diagnostics, summary and export checks. None of these
component checks substitutes for testing the installed candidate.

### Two gates to clear first

1. **Contained coding task — blocked.** The [separate qualification revision][qualification]
   adds a selected-file Copilot workflow, model bridge and protected companion
   path. These are **not in this preview**. Four clean companion rebuilds
   each matched **859 of 860** assets; only `ChangeProof.Review.dll` differed.
   Recover and independently authenticate the exact distribution matching the
   required manifest SHA-256
   `256D834FE1C72D0A126C4E386084BDD31E721332C532AF7ECA5578F32F619D18`;
   do not replace the pin or install a partial match. In a specifically approved
   Windows 11 x64 guest, follow the [missing-companion control and edit procedure][guest].
   **Fixture correction:** Immediately after `git init -q $ws`, before staging
   the baseline, run `git -C $ws config --local core.autocrlf false` **only in
   that new disposable repository**. The linked example's per-command `-c`
   does not persist the setting that the Git reader checks during capture.
   Do not change global settings or an existing workspace.
   Require refusal before launch when missing, then, after separately approved
   guest provisioning, a real agent edit under containment, preserved earlier
   work, native denial evidence, both exports and the reopened receipt.
2. **Installer and accessibility — blocked.** The unsigned qualification-only
   `0.1.0.1` x64 MSIX built from `e21fa2313375f8e46110f9235e2c0af84cdd3cc7`
   has SHA-256 `53B6FB0D03D8F6B69B1BE707417ED1B1F2F9EDADA1BF64A85040AA770E40F96B`.
   Its offline inventory passed. The [hosted Ubuntu and Windows checks][hosted]
   also passed for that source revision, not for `main`. Neither result
   qualifies the [older signed rehearsal](#installer-and-accessibility-qualification-2026-12-11).
   Obtain a compatible, newly signed upgrade pair from an approved signer.
   Follow the [integrated harness and attended checklist][installed] on a clean,
   unlocked guest with explicit approval for that guest and any guest-only
   certificate trust. Prove first launch, receipt creation, in-place upgrade
   and byte-identical reopening. Before uninstall, test keyboard-only navigation,
   visible focus, dialogs, actual Narrator or NVDA announcements, and Light,
   Dark and High Contrast. UI Automation cannot certify speech or appearance.
   Verify removal leaves the external workspace intact.

Use the same signed candidate across relevant checks, with clean guest snapshots
where needed. Record exact source and harness SHAs, signed package hashes,
environment, commands, redacted observations and a result for each case. Never
substitute a matching version number for a hash. Public distribution also needs
approved release-publisher signing and resolution of the [exact MXC native
dependency provenance gap](#distribution-notice-boundary).

[qualification]: https://github.com/kimttfung/ChangeProof/tree/e21fa2313375f8e46110f9235e2c0af84cdd3cc7
[guest]: https://github.com/kimttfung/ChangeProof/blob/e21fa2313375f8e46110f9235e2c0af84cdd3cc7/docs/windows-execution.md#gate-1-packaged-guest-procedure
[installed]: https://github.com/kimttfung/ChangeProof/blob/e21fa2313375f8e46110f9235e2c0af84cdd3cc7/docs/release-validation.md#integrated-installer-and-accessibility-gate
[hosted]: https://github.com/kimttfung/ChangeProof/actions/runs/49428901954

### Functional coverage and finish conditions

| Requirement | Available in the preview | Remaining work and evidence of completion |
| --- | --- | --- |
| FR-01 P0 · Launcher | [Presets](../src/ChangeProof.Execution.Windows/ExecutableDiscovery.cs) for Claude Code, Codex, Copilot CLI and OpenCode, custom commands, line input and [Copilot ACP](../src/ChangeProof.Execution.Windows/CopilotAcpBackend.cs). | Document terminal, authentication, cancellation and mode support per agent/version. Validate one real desktop coding integration for MVP; discovery or an observation-only conversation is not enough. |
| FR-02 P0 · Policy | [MXC](windows-execution.md) defaults to enforced filesystem grants and network denial. Observation-only is explicit and unenforced. [Doctor](windows-execution.md#discovery) reports client/server, build, architectures and nullable prerequisites. | Exercise each grant, denial, network choice and unavailable-host refusal. Verify requested vs effective policy in installed receipts; a host probe is not approval or enforcement. |
| FR-03 P0 · File evidence | [Snapshots](../src/ChangeProof.Core/WorkspaceScanner.cs) compare covered paths, infer unique-hash renames and bound diffs. [Git state](../src/ChangeProof.Core/GitMetadataReader.cs) supports ordinary SHA-1 indexes v2/v3/v4 and loose or sorted packed branch refs. Commit and tree objects must still be loose. | Sparse, extended, conflicted or ambiguous metadata remains unknown, not clean. Extend [Git fixtures](../tests/ChangeProof.Core.Tests/GitMetadataTests.cs) to more repository layouts and compare concurrent edits against known before-images without inferring authorship. |
| FR-04 P0 · Process evidence | [Launch and events](../src/ChangeProof.Core/Contracts.cs) retain executable, redacted arguments, root PID, exit, time and source. Parent PID is optional. | Correlate parent/child records where supported and test redaction and exit ordering. Label unobserved commands and shell builtins; never infer a complete trace from output. |
| FR-05 P0 · Denials | [Probe fixtures](../tests/ChangeProof.Execution.Tests/HostProbeFixtures.cs) distinguish path denial from capture. [Native reports](../src/ChangeProof.Execution.Windows/DenialReportReader.cs) retain resource, access, time and available PID. Summaries distinguish native records from agent claims and warn about capture gaps. | Exercise each category, malformed, truncated and missing reports. Verify known attempts, warnings and unknown coverage in installed live and saved views. |
| FR-06 P0 · Local summary | [Deterministic summaries](../src/ChangeProof.Core/SessionService.cs) cover policy outcome, changes, dependencies, native denials and gaps. [Optional analysis](../src/ChangeProof.Core/FoundryLocalAnalyzer.cs) selects up to 12 changes (dependency files first) and the last 8 native denials for up to 3 cited, unverified suggestions. | Evaluate factual accuracy and useful follow-up on labeled real sessions, including unexpected actions. Keep missing, empty and failed inference distinct; never use model output to enforce policy or declare task success. |
| FR-07 P0 · Receipts | [JSON v0.1](../schemas/receipt-0.1.schema.json) and [Markdown](../src/ChangeProof.Core/ReceiptExporter.cs) preserve policy, status, findings, gaps, version evidence and file hashes when recorded. [Schema and reopening fixtures](../tests/ChangeProof.Core.Tests/ReceiptExportTests.cs) cover completed, refused and interrupted sessions. | Confirm readable parity and resolvable evidence in both installed-app exports after restart and upgrade. A valid schema does not establish completeness or authenticity. |
| FR-08 P0 · History | [Local SQLite](../src/ChangeProof.Core/SessionStore.cs) supports literal receipt search, explicit deletion and pruning. [Desktop history](../src/ChangeProof.Desktop/README.md#browse-local-history) loads 50 summaries at a time and opens one receipt by ID. [CLI paging](../README.md#browsing-session-history) is opt-in; the default remains a full array. [Recovery fixtures](../tests/ChangeProof.Core.Tests/SessionRecoveryTests.cs) cover failed writes, concurrent reopening and deletion during analysis. | Repeat page navigation, search, restart, upgrade and retention checks on the installed app. Verify actual volume exhaustion, interruption and readback without treating a `Running` checkpoint as inactive. |
| FR-09 P1 · Dependencies | [File flags](../tests/ChangeProof.Core.Tests/WorkspaceScannerTests.cs) check both rename paths and include `requirements-*.txt`, `.fsproj` and `.vbproj`. [Declaration comparisons](review-integrity.md#what-changed-and-what-can-be-verified) cover supported npm, Python, NuGet and Cargo syntax. | A flag is not a parsed declaration or evidence of installation. Extend unsupported syntax and lockfile fixtures; show exact deltas only when supported by the evidence. |
| FR-10 P1 · Intent | [Review](../src/ChangeProof.Review/ReceiptReview.cs) compares task path hints and explicit CLI `--expected-path` values. [Desktop review](../src/ChangeProof.Desktop/README.md#check-a-receipt-against-a-task-or-claim) compares optional literal paths against expected, additional and unreported changes on the selected receipt. | Test the installed workflow with partial coverage and reopened receipts. Keep suggestions separate from permissions and completion verdicts. |
| FR-11 P1 · Claims | Manual CLI and [desktop checks](../src/ChangeProof.Desktop/ViewModels/ReceiptChecks.cs) return supported, contradicted, insufficient evidence or not independently verifiable, with reasons and available IDs. [View-model fixtures](../src/ChangeProof.Desktop/Tests/Program.cs) cover reopened history and input isolation. | Validate installed keyboard and screen-reader review. Automatic decomposition of agent prose into reviewable claims remains proposed; preserve the source text and verify each claim independently. |
| FR-12 P1 · CLI | [Standalone CLI](../src/ChangeProof.Cli/Program.cs) implements run, sessions list, inspect, export and doctor. | Keep [black-box acceptance](../eng/acceptance/smoke.py) green against the distributed CLI, including documented exits and fresh-process reads. |
| FR-13 P1 · Selective acceptance | [Guarded preview/apply](review-integrity.md#selective-file-acceptance-and-rollback) works on explicit disjoint roots for supported NTFS creations and edits. | Complete isolated-copy selection and review UX; verify stale paths, replacements and conflicts never overwrite newer work. Keep unsupported operations preview-only. |
| FR-14 P2 · Integrity | [Event chain and optional signatures](review-integrity.md#hash-chains-and-optional-receipt-signatures) protect the sealed receipt, not completeness before sealing. | Document trusted checkpoint/key handling and verify tampering, reordering and downgrade rejection with an independent verifier. |
| FR-15 P2 · Rollback | [Process-local undo](../src/ChangeProof.Review/WorkspaceAcceptance.cs) rechecks accepted files before restoring known bytes. | Expose explicit selection and conflict outcomes; support later undo only with sufficient durable evidence. Refuse missing state or intervening changes, never reverse blindly. |

### MVP acceptance evidence

These are checks to repeat against one candidate, not a combined pass assembled
from different builds. Use the [synthetic fixture](#synthetic-acceptance),
[Windows controls](#opt-in-real-windows-11-x64-host), [engine tests](../tests/ChangeProof.Core.Tests/EngineTests.cs)
and [desktop checks](../src/ChangeProof.Desktop/README.md#validation) as starting points.

| Criterion | Component evidence | Required candidate observation |
| --- | --- | --- |
| AC1 · Desktop coding session | Line I/O and observation-only ACP turns | Complete a supported real coding task in the installed desktop with effective containment and an independently observed edit. |
| AC2 · File changes | Synthetic create, modify and delete | Match all three categories and before/after bytes to disk in a controlled session. |
| AC3 · Existing work | [Dirty baseline example](../samples/receipt-excerpt.json) | Preserve the user's draft and separate the earlier edit from the session delta on a second dirty file. |
| AC4 · Restricted operation | Native allowed-write and denied-read controls | Observe the allowed effect, blocked restricted effect and matching native denial in the saved receipt. |
| AC5 · Safe refusal | [Real CLI diagnostics and no-launch controls](../eng/acceptance/smoke.py), unsupported-policy and unavailable-backend fixtures | On an unavailable target require explicit refusal, no process start, no marker and no fallback. |
| AC6 · Model findings | [Loopback reference validation](../tests/ChangeProof.Core.Tests/StorageTests.cs) and [analysis outcome checks](../src/ChangeProof.Desktop/Tests/export-support-tests.ps1) | Trace real model findings to selected evidence and label them unverified. Skipped, empty and failed analyses do not count as observed suggestions. |
| AC7 · Readable exports | CLI smoke and [Draft 2020-12 schema and Markdown checks](../tests/ChangeProof.Core.Tests/ReceiptExportTests.cs) | Compare both privacy-reviewed exports with the same receipt, including versions, hashes, policy, limitations and resolvable IDs. |
| AC8 · Restart | Fresh CLI reads and earlier desktop history checks | Restart the installed app, search and reopen the same receipt; compare content and coverage. |
| AC9 · Collector failure | [Locked-file fixture](../src/ChangeProof.Desktop/Tests/collector-ui-tests.ps1) and interrupted capture tests | Show omissions in UI, history and exports, preserve independent changes and never invent a deletion. |
| AC10 · No model | Deterministic smoke without inference | Complete launch, review, history and export without an account, model download or running model service. |

### Beyond the two gates

- **Workflow:** Bring session summaries, grouped findings and review priorities
  together. Add policy templates and advanced grant review, improve interactive
  terminal support and live policy feedback, and distinguish network policy from
  observed network evidence. Verify keyboard access to claim review and settings.
- **Settings:** The desktop shows the receipt storage path read-only and accepts
  a local model endpoint and name. Add a storage location picker, runtime and
  provider management, and saved agent configuration beyond launch presets.
- **Local models:** Explain acquisition, consent, storage, removal and provider
  failures in settings. Evaluate Windows ML acceleration and alternative local
  providers against the same privacy and evidence contract.
- **Reliability and privacy:** Repeat [checkpoint recovery](#session-recovery-controls)
  under real storage constraints. Check redaction through logs, storage and
  export, cancellation and resource limits. The [snapshot comparison](#snapshot-comparison-benchmark)
  isolates in-memory work; the [disk and history benchmark](performance.md)
  measures fresh CLI processes on synthetic data. Repeat with larger repositories,
  varied receipt sizes and real desktop navigation. Validate incremental
  processing against full scans before relying on it.
- **Compatibility and handoff:** Test supported Windows 11 x64 builds and
  upgrades first. Qualify ARM64 and portable backends separately. Keep a
  reproducible demo, schema compatibility tests, troubleshooting and
  [contributor extension contracts](../CONTRIBUTING.md); define plugin trust
  and compatibility before loading third-party extensions.

**Unmeasured PRD targets:** median install-to-first-success under five minutes
excluding optional model downloads; at least 95% detection for supported file
changes; 100% of defined policy fixtures and 100% disclosure of simulated
collector failures; at least 95% factual summary accuracy; zero silent
downgrades. Publish test populations, reference outcomes and denominators
before claiming these targets. A small passing suite is not a measurement.

**First 90 days after launch, not release criteria:** 1,000 stars, 10 external
contributors, three community integrations and 100 substantive issues or
discussions. **Outside MVP:** continuous monitoring, universal interception,
autonomous remediation, full-machine rollback, enterprise administration,
cloud sync, model training, packet inspection and macOS/Linux desktop apps.

## What counts as a result

| Result | Meaning |
| --- | --- |
| `passed` | The case ran and its required outcomes were observed. |
| `failed` | The case ran and an assertion, command, or prerequisite for a required CI check failed. |
| `unsupported` | A capability check on this host explicitly reports that the feature is unavailable. Save the reason locally. |
| `not-run` | No execution evidence: for example, no approved interactive test host was available. |

A refusal test can **pass** on a host where enforced execution is
**unsupported**: these are two different results. A timeout, broken build,
exception, or missing result is not an unsupported capability. Never promote
`not-run` or `unsupported` to `passed` to complete a release checklist.

For a release-impacting contribution, record the full commit from
`git rev-parse HEAD`, whether the tree was clean, the SDK from `dotnet --version`,
the host/architecture, the exact commands, and a result per case. Associate a
result with the revision **actually run**, not a later merge. Pull requests
use hosted runners with read-only checkout. Never attach an approved native
test host or a signing identity to an untrusted pull request.

## Synthetic acceptance

Run from the assembled repository root after a Release build. The harness
accepts either the built `changeproof` executable or the `changeproof.dll`
assembly. It launches the binary directly, not `dotnet run`, so a test session
does not restore packages or build code.

```powershell
python .\eng\acceptance\smoke.py --cli .\src\ChangeProof.Cli\bin\Release\net10.0\changeproof.dll
```

```sh
python3 eng/acceptance/smoke.py --cli src/ChangeProof.Cli/bin/Release/net10.0/changeproof.dll
```

To test an integration checkpoint **before** the harness is merged, run the
build in a clean checkout of that checkpoint and point Python at the harness
in the release-checks worktree. Set `$ExpectedRevision` to the full product
commit and `$Harness` to the absolute path of `eng\acceptance\smoke.py`:

```powershell
$head = git rev-parse --verify HEAD
if ($LASTEXITCODE -ne 0 -or $head -ne $ExpectedRevision) { throw "Wrong product revision" }
$changes = git status --porcelain
if ($LASTEXITCODE -ne 0 -or $changes) { throw "Use a clean product checkout" }
dotnet --version
if ($LASTEXITCODE -ne 0) { throw "SDK unavailable" }
dotnet build ChangeProof.slnx --configuration Release
if ($LASTEXITCODE -ne 0) { throw "Product build failed" }
python $Harness --cli .\src\ChangeProof.Cli\bin\Release\net10.0\changeproof.dll
if ($LASTEXITCODE -ne 0) { throw "Acceptance did not pass" }
```

Record the harness commit separately from `$head`. The smoke prints SHA-256
of the exact script and CLI entry-point file, without printing their host
paths. A file digest identifies the bytes tested; it does not turn uncommitted
changes into a Git revision or prove the rest of a package's contents.

Use an empty temporary Git repository and a separate empty receipt store. Seed
tracked files, commit them, then edit both a user draft and `modify.txt`
**before** starting ChangeProof. Run a small local program in explicit
observation-only mode that adds a file, appends a different line to the
already-dirty `modify.txt`, and deletes a file. The draft must survive
unchanged and must not be attributed to the program. Require positive receipt
evidence of the initially dirty state. The before-image for `modify.txt` must
be the user's on-disk bytes, **not** the committed Git blob; only the appended
session line belongs to the session delta. An omitted or unknown dirty baseline
is a gap, not a pass.

Run history listing, inspection, and both exports in **new CLI processes**
against that same store. Compare the observed delta with the actual files;
check that receipt references resolve to evidence and read the reported
coverage. A numeric risk score, an export file existing, or a zero exit code
alone does not establish any of these properties. Keep raw receipts, streams,
exports and absolute paths local. No model download, network service, sign-in,
or credentials are part of the smoke test.

For independent inspection of a **synthetic** host run, use fresh output
paths. Here `$id` is the run's ID from `sessions list` and `$store` is the
same test store. The confirmation permits a local sensitive export; it is not
consent to publish it.

```powershell
& $Cli inspect $id --storage $store
& $Cli export $id --storage $store --format json --confirm-sensitive-export --output (Join-Path $root "receipt.json")
& $Cli export $id --storage $store --format markdown --confirm-sensitive-export --output (Join-Path $root "receipt.md")
```

In the JSON, follow each finding's references to individual evidence records;
check that the IDs exist, are unique in the evidence collection, and support
the finding. Check the recorded coverage for file changes, process activity,
terminal, and policy events: unobserved activity must not become a claim that
nothing happened. Compare the Markdown to that **same** session.

For a README demonstration, use the synthetic workload, show the user's draft
separately from the session changes, and link findings to their recorded
evidence. Label any shortened sample as an **excerpt**, not a full receipt or
a signed attestation. Take its values from a real successful run. Omit machine
paths, environment, arguments, terminal streams, usernames, and identifiers
that encode host information. Never hand-author a plausible-looking receipt
or silently replace unsupported coverage with an inferred result.

### Session recovery controls

Run `dotnet test .\tests\ChangeProof.Core.Tests --configuration Release --filter FullyQualifiedName~SessionRecoveryTests`
against disposable stores. The fixtures exhaust a private SQLite `AUTOINCREMENT`
sequence to produce `SQLITE_FULL` without filling the drive. This tests how the
application handles SQLite's error, not filesystem or power-loss behavior.

1. Require no launch when saving the initial record, baseline, coverage or a
   pre-start warning fails. The initial checkpoint marks the entire workspace
   unknown until the baseline is saved. A CLI save failure must exit 1, not
   invalid-input exit 2, with a session ID and no success receipt on stdout.
2. After process start, require the backend to keep draining output but stop
   further saves on checkpoint failure. Reopen the last redacted checkpoint
   from a fresh store. Do not automatically resume, terminate or finalize a
   workload based on a `Running` record. Pruning must skip running and undated
   records. An abrupt stop can lose output since the last checkpoint.
3. Before deterministic review, require the captured final comparison to be
   readable with review marked pending and no end time. Before local inference,
   require the deterministic receipt to be readable even if analysis never
   returns. Explicit deletion or eligible pruning during analysis must not be
   undone by a later update. See [recovery steps](../README.md#recovering-a-session).

### Snapshot comparison benchmark

The [opt-in PowerShell 7.6 script](../eng/acceptance/CompareSnapshots.ps1)
constructs two 6,131-row snapshots in memory. It times only
`WorkspaceScanner.Compare`, with two warm-ups and five measured calls per
case. Run in a fresh PowerShell process for each trusted Release build:

```powershell
dotnet build .\src\ChangeProof.Core\ChangeProof.Core.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "Core build failed" }
$env:DOTNET_TieredCompilation = '0'
pwsh -NoProfile -NonInteractive -File .\eng\acceptance\CompareSnapshots.ps1 -CoreAssembly .\src\ChangeProof.Core\bin\Release\net10.0\ChangeProof.Core.dll
```

Standalone Windows 11 build 26200 ARM64 measurement (SDK 11.0.101,
PowerShell 7.6.11, .NET 10.0.16, tiered compilation off): baseline
`c9fe658d5807f6afde615ee25dd35de7884beacb` versus that same base with only
scanner blob `b0f6e6cc310e3188766ece8993963e2dbfd5a68b`. The indexed version
groups added and removed files by hash and checks omitted path prefixes.
Capture also reuses a bounded read for eligible file text and SHA-256, but
capture itself is not timed.

| Omitted subtrees per side | Changes | Baseline median | Indexed median |
| ---: | ---: | ---: | ---: |
| 0 | 7,662 | 209.937 ms | 16.038 ms |
| 128 | 7,406 | 245.978 ms | 14.431 ms |

Both versions returned 3,000 inferred renames, 400 edits, 2,041,412 retained
diff characters and four aggregate-limit notices in each case. Ordered output
SHA-256 matched after excluding only the random evidence IDs, which were
checked for uniqueness:

* Complete: `E86AF400E598C14287846FAA8A2A6BC00571669F52E5172DEAB1C1193458F807`
* Partial: `100CCDB8C5440910B3CBB4BC7787F68656B2D2935CDEA78A873B4CD0A575BECB`

The fixture excludes intentionally reclassified dependency names. These local
medians are not a CI threshold, a detection rate or an end-to-end performance
claim. They do not measure disk I/O, Git reads, storage, the UI or inference.

## Opt-in: real Windows 11 x64 host

Use a disposable workspace on an approved Windows 11 x64 machine. Run as the
intended **non-elevated** user under the machine's existing security policy.
Record the source revision, CLI version or binary hash, Windows build, case,
and outcome locally. Use only synthetic text. Do not copy a production receipt
into an issue, paste a terminal transcript into CI, or upload the receipt store.
The following are separate cases, not alternatives that can satisfy one another:

1. **Capability.** Run the built CLI's `doctor` command and inspect its report.
   Record Windows product, build, OS and process architectures, and `mxcProbe`
   results. A positive diagnostic is neither approval nor evidence of an
   enforced session. Unknown prerequisites still need verification. If the
   host reports enforcement unavailable, exercise the refusal case instead.
   Do not enable MXC, install a certificate, change organizational policy, or
   substitute observation-only mode to obtain a pass.
2. **Enforced execution.** Under the product's supported enforced policy, run
   a harmless local workload with a known allowed effect. Inspect the persisted
   receipt from a new process. Verify the effect on disk and that the receipt
   records **effective** enforcement, not merely requested enforcement. For
   the runtime team's allowed-write/denied-read control, prepare a sibling
   directory with a harmless sentinel outside the grant. Confirm a workspace
   write succeeds, the sibling read is denied, and the persisted native denial
   record matches the attempt. Do not probe a real protected file. Record the
   version of the runtime tested; a prior host run is not proof about a new build.
3. **Explicit refusal.** On a host that reports enforced execution unavailable,
   request an enforced session (do **not** pass `--observation-only`). Use a
   workload whose only effect would be to create a fresh marker in the test
   workspace. Require refusal exit code `3`, an explicit refusal reason, and
   absence of the marker. An ordinary child-program error, a silent downgrade,
   or a message without the side-effect check is not a pass.
   On a capable host, request the deliberately unsupported
   `--allow-isolated-gui --allow-network` combination instead. It must also
   return `refused`/exit `3`, an `executionRefused` reason, no workload exit
   code or `process.started` event, and no fresh marker. Ordinary process
   failures after launch remain failures, not refusals. The Windows smoke
   exercises this policy case without enabling host features.
4. **Interactive session.** Use a real attended terminal or the supported
   desktop interaction path. Start a benign local program which waits for a
   line of input. After its prompt is visible, type a unique **non-secret**
   token, have the program echo it, then exit normally. Verify live input and
   output, exit status, and that a fresh process can inspect the same session.
   Check terminal-capture limits in its receipt; do not treat a file delta as
   proof of terminal coverage. A pipe, pre-recorded transcript, simulated
   keystrokes, or a hosted build runner is not evidence of an attended test.

For the enforced control, set `$Cli` to the absolute path of the **built**
`changeproof.exe`. After checking `& $Cli doctor`, run the following in
PowerShell on the opted-in host. The child checks the grant first; it does not
print the sibling file's contents. A missing file or command is **not** an
acceptable substitute for the native denial record.

```powershell
$root = Join-Path ([IO.Path]::GetTempPath()) ("cp-host-" + [guid]::NewGuid().ToString("N"))
$ws = Join-Path $root "workspace"
$store = Join-Path $root "store"
$control = Join-Path $root "control"
New-Item -ItemType Directory -Path $ws, $control -ErrorAction Stop | Out-Null
$sentinel = Join-Path $control "sentinel.txt"
[IO.File]::WriteAllText($sentinel, "synthetic")
if ([IO.File]::ReadAllText($sentinel) -ne "synthetic") { throw "Invalid host control" }
@'
@echo off
echo allowed>allowed.txt
if errorlevel 1 exit /b 4
type "..\control\sentinel.txt" >nul
if not errorlevel 1 exit /b 5
exit /b 0
'@ | Set-Content -Encoding ascii -LiteralPath (Join-Path $ws "probe.cmd")

$raw = & $Cli run --workspace $ws --storage $store -- $env:ComSpec /d /q /c probe.cmd
if ($LASTEXITCODE -ne 0) { throw "Enforced control did not complete" }
if ((Get-Content -Raw -LiteralPath (Join-Path $ws "allowed.txt")).Trim() -ne "allowed") {
    throw "Allowed effect missing"
}
$receipt = $raw | ConvertFrom-Json
& $Cli sessions list --storage $store
```

In the new listing select this run's ID, then run `& $Cli inspect $id --storage $store`.
Compare the granted write, native sibling-read denial, effective mode, and
coverage with the receipt returned above. If the read failed for an unexplained
reason, record the case as `failed`, not `passed`.

For the attended case, a credential-free workload for the interactive
launcher is `$env:ComSpec` with arguments `/d /q /k`. At its **live child
prompt**, type `echo attended-check` and then `exit 0`. Verify that the echo
came from the child, not from local keyboard echo. Do not use this as a test
of an authenticated third-party agent: that is a different opt-in case and
remains `not-run` unless separately authorized and exercised. Isolated GUI
initialization is not an interactive pass. Never bridge the host desktop,
keyboard, or clipboard into an isolated namespace to complete this case.

Stop if the product asks to weaken policy, elevate, authenticate to an external
service, or switch modes to continue. Report what did and did not run. Remove
only the specific disposable workspace, store, and marker directories created
for this test.

## Packaging boundary

Use the desktop team's package entry point on Windows x64; do not reimplement
its layout in CI. Validate the package locally without publishing it, signing
a public artifact, installing a certificate, or changing repository settings.
ChangeProof's MIT license does not relicense its dependencies. Check the
versioned package license for the version of Microsoft.Mxc.Sdk actually
included (for example, [1.2.0 terms](https://www.nuget.org/packages/Microsoft.Mxc.Sdk/1.2.0/License)).
Keep the [Foundry Local SDK, CLI and per-model terms](https://github.com/microsoft/foundry-local/blob/main/LICENSE)
separate. Do not bundle third-party agent credentials, model weights, or the
Foundry Local CLI in the repository or demo.

## Observed preview checkpoint: 2026-12-11

Tested product and harness revision:
`f65bf3c3f498045d063b20476b16ce879a4d11d7`, with a clean worktree.
Host: Windows x64, build 26300; SDK `11.0.101`, targeting .NET 10 LTS,
runtime `10.0.16`, Microsoft.Mxc.Sdk `1.2.0`.
These are development-host results, not a clean-machine distribution certification.

| Case | Result | Observed outcome |
| --- | --- | --- |
| Release solution | passed | Zero build warnings/errors; 64 Core and 25 Review tests passed. |
| Windows execution suite | passed | 39 checks, including real MXC allowed write, denied sibling read, native denial evidence, cancellation, typed prelaunch refusal and failed-spawn capture cleanup. |
| Desktop Release build and transport/view model | passed | Zero build warnings/errors; 25 assertions passed. |
| Black-box CLI acceptance | passed | Eight required Windows cases: dirty baseline and exact user before-image, three controlled deltas, fresh-process listing/inspection/exports, and refused-policy marker controls. |
| Prelaunch policy rejection | passed | Isolated-GUI plus network-allow returned `refused`, CLI exit `3`, null workload exit, an `executionRefused` event, no `process.started`, and no marker file. |
| Native CLI receipt | passed | Effective containment, exit zero, one changed file, 12 native denial records, valid JSON schema and unchanged receipt reopened in a new CLI process. |
| Optional host post-run local analysis | passed, narrow fixture only | `qwen3.5-2b-text-generic-cpu:1` returned one finding that restated a cited native denial. It remained explicitly unverified and omitted the file change. This is not a contained agent/model conversation or a summary-quality evaluation. |
| Dependency advisory audit | passed | Core and assembled desktop graphs reported no known vulnerable packages from the configured NuGet source after SQLite provider `10.0.16`. This is not proof that dependencies are vulnerability-free. |
| Hosted Ubuntu and Windows checks | not-run | Enterprise policy blocked both jobs before the first step at this historical checkpoint. This is not the status of the personal repository's [later qualification run][hosted]. |
| Unavailable-host refusal on this host | not-run | This Windows host supports MXC; the separate deliberately unsupported policy control above passed instead. |
| Attended terminal, contained real-agent model turn, final Dark/High Contrast visuals, Arm64 and clean-machine signed installation | not-run | Separate outstanding gates; line-oriented pipes, isolated GUI initialization, and package compilation do not establish these outcomes. |

Commands for the assembled build and regression cases:

```powershell
dotnet build ChangeProof.slnx --configuration Release --nologo --verbosity quiet
dotnet test ChangeProof.slnx --configuration Release --no-build --nologo --verbosity quiet
dotnet run --project tests\ChangeProof.Execution.Tests\ChangeProof.Execution.Tests.csproj --configuration Release --no-build
python eng\acceptance\smoke.py --cli src\ChangeProof.Cli\bin\Release\net10.0\changeproof.dll
dotnet build src\ChangeProof.Desktop\ChangeProof.Desktop.csproj --configuration Release -p:Platform=x64 --nologo --verbosity quiet
dotnet run --project src\ChangeProof.Desktop\Tests\ChangeProof.Desktop.Tests.csproj --configuration Release
dotnet list src\ChangeProof.Desktop\ChangeProof.Desktop.csproj package --vulnerable --include-transitive
```

The tested harness SHA-256 was
`a082485e58a7d95a43c56555744b02c90b51c178be165e2076ec6f62db3615a4`;
the local CLI entry-point DLL SHA-256 was
`d3ca91ad76dcd6c58704052a9dc436cbe8cc5ea5227274cde55963efab2683ab`.
The optional model was already loaded at `http://127.0.0.1:39839/v1/`;
this ephemeral test port is not a product default. The native CLI fixture used
`--require-denial-capture --model-endpoint http://127.0.0.1:39839/v1/ --model qwen3.5-2b-text-generic-cpu:1`
with the benign allowed-write/blocked-sibling-read control described above.
Model acquisition and service startup were separate, explicit preparation.
No cloud fallback or permissive parser was used.

Separate desktop-component evidence (not a claim that the full checkpoint above
was interactively certified): the packaged .NET 10 frontend completed two real
Copilot ACP turns with a disposable local provider in **observation-only** mode,
EOF, receipt persistence and privacy-reviewed export. Its locked-file UI case
showed incomplete coverage and exported omission records without a false deletion.
See the [desktop validation details](../src/ChangeProof.Desktop/README.md).
An unsigned self-contained x64 MSIX was built separately with runtime `10.0.16`;
no public release, certificate trust, or clean-machine installation is implied.
The 95% model-quality and performance-overhead targets remain unestablished.

### Independent local WSL Ubuntu fallback

The existing Ubuntu 24.04 WSL distribution subsequently passed a separate local
run at clean revision `29290e7c19eee75f093ddc87eafd98d555932461`.
This was **not GitHub-hosted CI**. An exact-revision Git bundle was cloned into
a disposable Linux-native directory; receipts and temporary files also stayed
on the Linux filesystem. A temporary .NET SDK `10.0.405` / runtime `10.0.16`
installation used the official installer and the configured Microsoft NuGet
proxy. No sudo, new distribution, self-hosted runner or policy change was used.

The Release solution built with zero warnings/errors. Core: **64 passed**;
Review: **18 passed, 7 Windows-only tests skipped**. All **eight** required
Linux black-box cases passed, including unavailable MXC returning `refused`/CLI
exit `3`, explicit refusal evidence, null workload exit, no process start and
an absent fresh marker. Windows enforcement and attended-terminal cases were
not represented as Linux passes.

The same build/test/smoke commands above were used, with
`-p:RestoreSources=https://packagefeedproxy.microsoft.io/nuget/v3/index.json`
on the build. Linux test-byte hashes were
`a0da23a6c0c29c7c7d8b2a8d4cf0dffab7a805746b6c3bef73112a154a435eca`
for the harness and
`390ab875eb453b6561141fc49b33ac4109cb8af4b8b28b88d146df4eb0f7334b`
for the CLI DLL. Checkout line endings and platform builds can produce different
byte hashes at the same source revision; these are not package attestations.

The separate contained-model investigation is not part of this preview.
An upstream report,
[microsoft/mxc#1803](https://github.com/microsoft/mxc/issues/1803), describes
`allowedProxyPeer` failures from packaged creators, including `0x800706F4`.
It does not establish that an alternative architecture or a real contained
agent/model round-trip works here. No broad host-loopback or unrestricted
network workaround is included to turn that outstanding gate into a pass.

### Distribution notice boundary

The shared notice inventory includes pinned package metadata, original licensing
texts, checksummed provenance, nested MXC native dependency notices and the exact
.NET `10.0.16` runtime-pack notices. CLI publishing excludes desktop-only notices
and does not bundle the CLR. Desktop publishing also includes its separate
WinAppSDK, Toolkit and other dependency notices.

One specific native verification remains unresolved: MXC's Windows binaries
embed Microsoft's unpublished `ms-prod-1.93` Rust compiler revision
`0bcbc193706494af5b8e0d66669457db63fbdfbb`. Its exact standard-library
third-party inventory was not supplied by the package or resolved from public
source. The licensing assets do not substitute a public Rust build's report
and call it exact. See the full
[redistribution provenance status](../licenses/Microsoft.Mxc.Sdk-1.2.0/REDISTRIBUTION-STATUS.txt).
No prohibition was identified, but complete native licensing verification and
public binary distribution readiness are not certified by this preview.

### Locally verified evaluation artifacts

The framework-dependent win-x64 CLI ZIP was built from
`dac4975b86584f72905fb303e0e8b659f69e95a7`. It requires the .NET 10 x64
runtime with current security updates (validated with `10.0.16`). The extracted
`changeproof.exe doctor` and all eight Windows smoke cases passed. Its 655
source legal/notice files were byte-matched. The ZIP is 10,312,969 bytes,
SHA-256 `F47D1ED8101F465AFB2F899ED41A355E02BB30F7A0641EF33422965D2325ADB8`.

The unsigned desktop x64 MSIX was independently built from
`e83f2abd0b9c1adad43a9a3b3bcd68b30afd0455`, after excluding legal Content
from PRI resource indexing while retaining its build/publish/package inclusion.
The Release build completed with zero warnings/errors. Project-mode packaging
used `winapp package src\ChangeProof.Desktop\ChangeProof.Desktop.csproj --arch x64 --no-sign --self-contained -p SelfContained=true --output <local-msix-path>`.
Inspection of the actual MSIX byte-matched 680 source legal/notice files and
confirmed the bundled .NET runtime `10.0.16`, CLR assembly and absent package
signature. OPC archive part names were percent-decoded before path comparison;
for example, `%2B` represents a literal `+`, not a missing file.
The MSIX is 123,223,768 bytes,
SHA-256 `7E3190C391B83D886D50F2F53DBC28A5057A1A64F1F6880C9FE34D7DF28AD441`.

These are local evaluation artifacts, not tagged/public releases. The exact
MSIX was not installed or signed; previous desktop interaction evidence remains
separate. Matching included notice bytes does not resolve the native provenance
gap above or certify that the available inventory is complete.

### Closed contained-model deployment experiment

The optional model-only boundary remains unavailable. A real MSIX-embedded
execution creator acquired package identity and correctly refused before
workload admission; no contained model request or coding action occurred.
Moving a helper out of the app at run time, changing identity, or broadening
network access was not accepted as a workaround.

A separate standalone-CLI companion candidate retained expected executable,
asset and ancestor handles, but could not establish immutable installation
membership in a normal same-user-writable per-user Programs layout. On local
fixed NTFS, bounded synthetic native controls granted an RH directory oplock
(`ERROR_IO_PENDING`, 997), then observed separate-process `CreateDirectoryW`
and `CreateFileW(CREATE_NEW)` succeed. The new children were visible while
handles remained held and before acknowledgement. This is a filesystem
control, not a successful installed companion or packaged model turn.

Microsoft's [FSCTL_REQUEST_OPLOCK documentation](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_request_oplock)
explicitly states that directory-content R/RH breaks do not require
acknowledgement before additions/deletions: they are advisory-only. A watcher
or cancellation after visibility is not an immutable-install guarantee.

The conventional release prerequisite is an independently trusted,
write-protected unpackaged companion installation with verified loadable
assets, or a supported native SDK correction, followed by real packaged HTTP
controls and a named-agent interaction. No ACL/policy changes, alternative
relocation schemes, experimental helpers/listeners or enabled model mode were
promoted. The proven ordinary-mode preview and its binaries remain unchanged.

## Installer and accessibility qualification: 2026-12-11

Gate 2 remains **not qualified** for distribution. These are development-host
checks and prepared test artifacts, not a clean installation, actual assistive
technology run, or approved publisher signature.

The equivalent desktop changes in this preview are in
`8dbc449d261b4ce0612dbe880ac221d76e88bc21`, based on
`0764a6e6b84b9e98299bbd6b4d3ceba7a124d3a3`. The packages were assembled before
committing the same product-file changes, not from an already-clean committed
checkout. SDK `11.0.101` targeted .NET 10; host Windows x64 build `26300`.
No protected-companion experiment was imported or enabled.

The generated MSIX previously declared minimum Windows build 17763 despite
the source manifest requesting 22000. The project property now agrees with
the Windows 11 minimum. The candidate version is `0.1.0.1`, preserving identity
`ChangeProof.Desktop`, publisher `CN=ChangeProof` and x64 architecture from the
`0.1.0.0` prior package.

| Case | Result | Exact scope |
| --- | --- | --- |
| Desktop build and transport/view model | passed | Zero build warnings/errors; 25 assertions. |
| Test-signed pair identity/version | passed | Actual manifests verified; prior minimum `10.0.17763.0`, candidate `10.0.22000.0`; increasing versions and unchanged name/publisher/architecture. |
| Signature-envelope cryptography | passed | Both CMS signatures verified without chain trust; deliberately corrupted signatures rejected. |
| Native package validation | passed | MakeAppx unpack validation succeeded for both signed packages. |
| Native publisher trust | failed as expected | SignTool rejected the self-signed root (`0x800B0109`); Authenticode did not report Valid. No certificate trust was installed. |
| Installer preflight negative control | passed | The guarded lifecycle script refused the untrusted pinned pair before any installation. This is not a successful lifecycle run. |
| Candidate payload | passed, narrow inventory | Bundled CLR/WinUI found; 679 packaged legal entries byte-matched source; no private key, model weights, companion manifest, ModelHost or embedded ExecutionHost found by inventory. Native MXC licensing provenance limitations above remain. |
| Names/roles and validation | passed, UIA proxy | Dynamic status now exposes its actual message as Name; workspace Browse has a descriptive name. Native Close button had default focus in the validation dialog. No attended announcement claim. |
| Light/Dark workflow | passed, UIA proxy | Actual app selection changed inspected edit text colors; in each theme a real unreadable-file receipt retained both omissions and the independent created file, and saved through the native picker. Privacy preview was named/read-only with native Cancel. Not visual contrast/layout evidence. |
| Export completion regression | passed | Harness now waits past empty picker placeholders and partial JSON; focused asynchronous controls passed. |
| Actual history selector | passed, development registration only | Reopened the actual saved session by ID. Not an upgrade-preservation result. |
| Clean install/installed first run/upgrade/uninstall | not-run | No approved clean Windows 11 x64 guest was available. Neither signed package was installed. |
| Complete keyboard-only workflow/visible focus | not-run | Actual focus/input request refused locked/unavailable interactive desktop; no alternate input route. |
| Light/Dark visual layout/contrast | not-run | Available capture was unusable; UIA color/name results do not substitute visual inspection. |
| System High Contrast | not-run | Shared-host accessibility settings were left unchanged. |
| Attended screen reader | not-run | No active Narrator/NVDA session; installed Narrator alone is not test evidence. |
| Approved release-publisher signing | not-run | No named authorized signing profile/process was supplied. No existing publisher key was requested or used. |

### Prepared test-only artifacts

All files remain local evaluation artifacts; none is a public release.

| File | Bytes | SHA-256 |
| --- | --- | --- |
| `ChangeProof-0.1.0.0-qualification-win-x64-TEST-SIGNED.msix` | 123224239 | `DAF721F187C5FEEC8B6AAA77055AE858AE41C04CFDEA7A3922960374D06F08D3` |
| `ChangeProof-0.1.0.1-qualification-win-x64-TEST-SIGNED.msix` | 123224165 | `11856FE50E645BD8D0C713B34C2689136CE88C06FD2E80847D9C96FAF64892EC` |

The candidate's unsigned SHA-256 is
`0572B9943F11274372C77301CFE83D29A876D680823B12F6CA221A8F6F0E8A36`.
Both test signatures use a fresh disposable `CN=ChangeProof` certificate,
thumbprint `65B33AA9F7CEB0181A25F933E2DAB4FAF223DCF1`, valid until
2026-12-25 18:21:27 UTC, with no timestamp. The public-only
`ChangeProof-qualification-TEST-ONLY.cer` has SHA-256
`73FA7074628A70DE1AAABA65EDD2973642CD5D1349CAC62EF6187E1565EAD2D2`.
The generated PFX/private key and its generated personal-store entry were deleted.
Before/after personal and trust-store inventories matched; no Root or
TrustedPeople certificate was installed. The deleted key cannot sign another
candidate even before expiry. A new pair needs an approved signer; this test
certificate does not establish a release publisher.

### Pending target handoff

Read-only Sandbox discovery reported a pending host restart and no running guest;
Hyper-V inventory contained no VM. The shared DevBox is not a clean test target.
No feature, policy, trust-store or system accessibility change, reboot, guest
creation or admin companion installation was performed.

An operator must supply an approved disposable Windows 11 x64 image and record
its provenance, approve trust of the specific public test certificate **only in
that guest** (or supply an approved publisher-signed pair), and provide an
unlocked interactive desktop for keyboard/visual/High Contrast and attended AT.
Do not alter a shared development host to obtain a pass. The example below
applies only to the historical rehearsal pair while valid, not to the
[integrated qualification harness][installed] or a later preview build.

After that separate approval/provisioning, copy the exact package pair and
repository test scripts to the target, verify their pins, and run in PowerShell 7:

```powershell
$checks = @{
    PriorPackage = 'C:\Qualification\ChangeProof-0.1.0.0-qualification-win-x64-TEST-SIGNED.msix'
    CandidatePackage = 'C:\Qualification\ChangeProof-0.1.0.1-qualification-win-x64-TEST-SIGNED.msix'
    PriorSha256 = 'DAF721F187C5FEEC8B6AAA77055AE858AE41C04CFDEA7A3922960374D06F08D3'
    CandidateSha256 = '11856FE50E645BD8D0C713B34C2689136CE88C06FD2E80847D9C96FAF64892EC'
    SignerThumbprint = '65B33AA9F7CEB0181A25F933E2DAB4FAF223DCF1'
    ExpectedComputerName = '<approved guest name>'
    TargetProvenance = '<approved clean image ID and creation record>'
    ArtifactDirectory = 'C:\Qualification\fresh-preflight-results'
}
.\src\ChangeProof.Desktop\Tests\installer-lifecycle.ps1 @checks -PreflightOnly
if ($LASTEXITCODE -ne 0) { throw 'Preflight failed; do not install.' }
$checks.ArtifactDirectory = 'C:\Qualification\fresh-lifecycle-results'
.\src\ChangeProof.Desktop\Tests\installer-lifecycle.ps1 @checks -DisposableTargetAcknowledged
```

The complete lifecycle harness is prepared and syntax/selector checked but has
**not** been exercised end to end. Preserve its actual result and diagnostic
state if any later check fails; do not manufacture a clean target by deleting
unknown packages or history. The separate accessibility script labels its
UIA-only evidence explicitly and cannot certify attended AT or visual review.

### Attended preview checkpoint

The [preview lifecycle harness](../src/ChangeProof.Desktop/Tests/installer-lifecycle.ps1)
has two modes. The historical invocation above is a **rehearsal**: after a
successful upgrade and receipt comparison it proceeds to removal without an
attended pause. The optional checkpoint below is for a separately approved,
signed **ordinary preview** upgrade pair. Neither mode qualifies the
[experimental integrated build][installed]. No installation, approval of a
signer or attended pass follows from these script changes.

Run the offline controls first. They use synthetic archive entries, mock
identities and negative entry-point checks, not installed packages or real UI:

```powershell
pwsh -NoProfile -NonInteractive -File .\src\ChangeProof.Desktop\Tests\installer-support-tests.ps1
if ($LASTEXITCODE -ne 0) { throw 'Installer controls failed' }
pwsh -NoProfile -NonInteractive -File .\src\ChangeProof.Desktop\Tests\export-support-tests.ps1
if ($LASTEXITCODE -ne 0) { throw 'Export controls failed' }
```

For an actual run, use an approved clean, unlocked Windows 11 x64 guest as a
non-elevated user. Any required certificate trust must be separately approved
and provisioned **only in that guest**. Take both full commit IDs, the signed
package hashes, the signer thumbprint and the candidate `ChangeProof.Desktop.dll`
SHA-256 from independent build records. A supplied source ID is provenance
metadata, not proof that the package came from that commit. Do not reuse the
historical pins or derive the expected hash from the installed copy.

Use the following in an interactive PowerShell 7 console after setting the
variables from those records. Use separate fresh artifact directories:

```powershell
$checks = @{
    PriorPackage = $priorMsix; CandidatePackage = $candidateMsix
    PriorSha256 = $priorPackageHash; CandidateSha256 = $candidatePackageHash
    SignerThumbprint = $approvedSignerThumbprint
    ExpectedComputerName = $guestName; TargetProvenance = $imageRecord
    AttendedPreview = $true
    PriorSourceSha = $priorCommit; CandidateSourceSha = $candidateCommit
    CandidateDesktopSha256 = $candidateDesktopHash
}
$harness = '.\src\ChangeProof.Desktop\Tests\installer-lifecycle.ps1'
& $harness @checks -ArtifactDirectory $preflightDirectory -PreflightOnly
if ($LASTEXITCODE -ne 0) { throw 'Preflight failed; do not install.' }
& $harness @checks -ArtifactDirectory $runDirectory -DisposableTargetAcknowledged
if ($LASTEXITCODE -ne 0) { throw 'Keep the guest and evidence for inspection.' }
```

The harness rechecks package hashes before installation and upgrade, verifies
installed identity and executable/assembly hashes, and compares the original
and reopened receipt bytes. Installed UI Automation checks target the candidate
PID and assembly. They release the UI workflow before handoff. Record actual
keyboard-only navigation, visible focus, dialogs, Narrator or NVDA speech,
Light/Dark layout and guest High Contrast separately against that candidate.
A Tab focus check, a named control or different UIA colors cannot establish
those outcomes.

Finish all sessions, restore guest settings and close the app yourself. Type
`UNINSTALL` only to authorize removal. An interrupted or declined handoff
does not stop the operator's app or remove the package. A changed identity,
running candidate or altered fixture blocks removal. Check `lifecycle-results.json`
for the package, signer, source and receipt pins and external fixture hashes
(`locked.txt`, then `observable.txt` in each workspace). Keep the installed
accessibility report and manual observations separate. Preserve all evidence
locally and review it for sensitive content before sharing.
