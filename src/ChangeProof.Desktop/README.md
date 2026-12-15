# ChangeProof desktop

Packaged x64 WinUI 3 / C# MVVM frontend. It calls the shared `SessionService`,
not a demo engine. Use Windows 11, .NET SDK 10 or newer that can target .NET 10 LTS,
and released WinApp CLI 0.7+ (validated with 0.8). Developer Mode is needed
for development registration; do not enable it or trust certificates silently.

From the repository root:

```powershell
dotnet build .\src\ChangeProof.Desktop\ChangeProof.Desktop.csproj -p:Platform=x64
winapp run .\src\ChangeProof.Desktop\ChangeProof.Desktop.csproj --arch x64 --unique-identity --detach --json
dotnet run --project .\src\ChangeProof.Desktop\Tests\ChangeProof.Desktop.Tests.csproj
```

For long worktree paths, add a unique short development layout directory:
`--output-appx-directory "$env:USERPROFILE\ChangeProof-dev-layouts\Desktop-Debug-x64"`.
The MSIX-installed WinApp CLI requires this layout to be outside AppData.
Do not share a registered layout between configurations or architectures.

## What is real

- Explicit launch configuration, exact JSON argument arrays, workspace picker,
  optional task text, and fail-closed enforced mode by default.
- Explicitly confirmed observation-only mode; no implied containment.
- Live evidence and bounded output, asynchronous line input, EOF and cancellation.
- Local searchable history, file/diff/evidence review, policy events, dependency
  file flags, model/coverage disclosure, and JSON/Markdown exports.
- Full export content is shown in a privacy review before choosing a destination.
- Theme selection follows Windows by default; Light, Dark and system High
  Contrast use native controls and semantic resource brushes.
- Appearance and retention preference are saved locally. Retention deletion
  requires explicit confirmation, as does deleting an individual receipt.

## Browse local history

Open **Session history** to load up to 50 summaries, newest first. Use
**Previous** and **Next** to page through results. Enter literal text in
**Search sessions** and choose **Refresh** to search the full stored receipts
from the first page. Clear the text and refresh to show all sessions again.
Refresh also shows newly recorded sessions. Search can match text that is
not displayed in a row.

Selecting a row reads that receipt from local storage and opens **Review
receipt**. If another process removed it, refresh the list. Changing search,
leaving history or selecting a different row prevents a delayed read from
opening an obsolete result. Explicit deletion and retention reset paging;
browsing does not change the stored receipts.

## Check a receipt against a task or claim

After a session finishes, or after reopening it from **Session history**, go
to **Review receipt > Check evidence**. The recorded task is context, not
proof. Both checks use only that receipt, without reading the current workspace,
starting a model or executing commands. Inputs and results are not stored or
exported. Selecting or clearing a receipt resets them.

- **Check claim:** Choose a file change, unchanged file, root process exit,
  package installation or other claim. Enter the requested subject when needed.
  The result shows the reason and available evidence IDs. A zero root exit
  does not establish an installation or task completion. This is a manual
  structured check, not automatic extraction of claims from agent prose.
- **Compare paths:** Enter optional literal workspace-relative file paths, one
  per line, matching case. Review expected changes, additional paths and paths
  with no reported net change. Check **Coverage** for omissions and **Files**
  or **Processes** for matching evidence IDs. An unreported change is not proof
  that a path was unchanged; an extra change is not proof of a violation.

Use Tab and Shift+Tab between controls, arrow keys for choices and results,
and Space or Enter to activate buttons. The native controls and view-model
checks do not establish a completed keyboard, visual or screen-reader review
of the installed app. See the [review rules](../../docs/review-integrity.md).

## Current boundaries

Agent names are command presets, **not certifications of compatibility**.
Redirected line-oriented input/output is **not ConPTY or terminal emulation**.
Fullscreen agents and interactive authentication may not work. The separate,
explicit **Copilot ACP** toggle supports plain-language task and follow-up
prompts rather than requiring users to enter protocol JSON. It appends the
stdio transport arguments to the recorded launch, retains raw protocol evidence,
and declines tool permission requests. The task becomes the initial prompt only
in this mode. Close input after a turn to finish cleanly, or Stop to cancel.
This does not grant containment, authentication or model access.

The validated named-agent profile is Copilot CLI 1.0.121-2 with a disposable,
credential-free profile and a preconfigured local Qwen provider, explicitly in
observation-only mode. Two real plain-language turns, readable replies, EOF and
export worked. The small model's prose was not always instruction-faithful;
an ACP `end_turn` is not proof of correctness. A model-backed **contained**
Copilot turn has not been demonstrated. No generic host-loopback grant or
automatic switch to observation-only is provided.

Actual containment support is the execution backend's responsibility. Missing
MXC support refuses enforced launches; the UI never retries without containment.
Observation-only mode cannot enforce filesystem/network policy or protect
receipt storage from a workload running as the same user.

No background desktop surveillance, shell-command interception or network packet
capture is performed. File differences may include concurrent external changes.
The desktop defaults to deterministic review without local model inference;
a model is not needed to execute or review sessions. Settings can opt into an
already-running Foundry Local service using its loopback endpoint and loaded
model name. The adapter rejects non-loopback endpoints and does not follow
redirects. Model download/runtime management remains outside this desktop.

The shared store is `%LOCALAPPDATA%\ChangeProof`. A packaged Windows process may
have filesystem redirection; Settings shows the logical path, not necessarily
the physical package-cache location. Workspace changes are never automatically applied, reverted or deleted.
Export redaction is best-effort; do not assume arbitrary secrets are removed.

## Packaging

Create an unsigned Release MSIX without registering a development package:

```powershell
winapp package .\src\ChangeProof.Desktop\ChangeProof.Desktop.csproj --arch x64 --no-sign
```

Use the output path printed by the tool. A framework-dependent package needs its
.NET 10 and Windows App SDK runtime dependencies. To bundle both runtime families:

```powershell
winapp package .\src\ChangeProof.Desktop\ChangeProof.Desktop.csproj --arch x64 --no-sign --self-contained -p SelfContained=true
```

Unsigned packages are build artifacts, **not a trusted public release**. Production
distribution needs a matching publisher certificate and an approved signing
pipeline or Store identity. For a development test certificate, `winapp cert
generate --manifest .\src\ChangeProof.Desktop\Package.appxmanifest` matches the
manifest publisher; generate it outside Git. Certificate trust requires separate
administrator approval on the intended test machine. Never commit PFX files,
private keys, generated MSIX packages or dependency binaries.

## Validation

The executable test project links the actual view models and line-input
transport. It checks all four verdicts, path comparisons and selection changes
against a reopened synthetic receipt. Failures return a nonzero exit code.

`Tests\ui-tests.ps1` exercises a locally activated, packaged desktop against a
fresh synthetic workspace. Run it only on a desktop where UI interaction is
permitted. It captures structured assertions and screenshots into a caller-owned
artifact directory. Windows Sandbox is preferred for manual/UI checks when ready;
a pending restart or unavailable Sandbox must be reported, not silently repaired.
The test does not constitute a real coding-agent, MXC-enforcement, authentication
or accessibility certification.

Focused packaged-app checks additionally exercised real MXC execution and
deny-and-record events, saved a JSON export through the privacy dialog and native
picker, and verified persisted receipts after restart. The earlier
view-model/transport run covered 25 assertions, including ACP argument
recording, chunk assembly, input EOF and control-byte visibility.

`Tests\agent-ui-tests.ps1` accepts a caller-supplied disposable launch JSON,
the known local app PID and a fresh artifact directory. It exercises two real
Copilot turns and a saved observation-only receipt. Optional `-AnalysisEndpoint`
and `-AnalysisModel` arguments test post-run review separately; they do not
configure the agent's provider. With both supplied, the analysis result is
`SKIP` if inference was skipped, `EMPTY` if no suggestions were returned, or
`FAIL` if analysis was unavailable or the evidence was inconsistent. Only
observed, cited model suggestions count as an analysis `PASS`; their accuracy
remains unverified. Conversation checks are separate. No agent binary, model
or credentials are downloaded by this script.

The shared CLI's host-side post-run analysis with
`qwen3.5-2b-text-generic-cpu:1` accepted one matching, explicitly unverified
native-denial finding on a small contained fixture. This does not establish
complete summaries or the 95% quality target. In desktop agent runs, the earlier
0.5B model returned invalid JSON; the 2B model timed out or returned an unknown
evidence ID. Those failures remained explicit limitations with deterministic
review intact, not cloud fallbacks or successful-model claims.

`Tests\collector-ui-tests.ps1` holds a synthetic file exclusively open during
both snapshots. The actual .NET 10 packaged UI displayed an INCOMPLETE coverage
warning; the privacy-reviewed export retained both omission records without
inventing a deletion, while still recording the independently observable change.

The initial packaged observation UI batch passed all eight scenarios and its
Light screenshots were inspected. Later focused window captures returned black
buffers and screen capture correctly refused a nonforeground window; no final
Dark or High Contrast visual certification is claimed. The UI is currently
English-only. Windows Sandbox was not ready (pending restart), so these checks
ran locally without enabling features, changing system themes or trusting a
certificate.

### Installer and accessibility qualification

The generated package now requires Windows 11 build 22000, matching the source
manifest. Preview version `0.1.0.1` provides a strictly increasing upgrade from
`0.1.0.0` without changing the package name or publisher. This is not a public
release or a completed clean-machine qualification.

`Tests\accessibility-ui-tests.ps1 -AppPid <local-development-PID>
-ArtifactDirectory <fresh-directory> -AttemptKeyboard` checks accessible names
and native roles, validation-dialog default focus, app-scoped Light/Dark
selection, real incomplete-coverage receipts and native privacy-reviewed exports.
Its report explicitly separates UIA proxies from actual keyboard input,
attended screen-reader announcements and visual/High Contrast review. It restores
the app's original appearance; it does not change Windows accessibility settings.
On a locked desktop, keyboard readiness is recorded as not-run, not bypassed.
These checks do not certify a complete keyboard-only workflow.

`Tests\export-support-tests.ps1` exercises the shared export reader against an
empty picker placeholder and a partial asynchronous write. Merely opening the
picker-created file is not proof that the app finished exporting a receipt.

`Tests\installer-lifecycle.ps1` is an **approved disposable Windows 11 x64 target**
harness, not a way to turn a shared development machine into a clean target.
It requires exact prior/candidate SHA-256 values, an already-trusted pinned
signer, the expected computer name, separately recorded image provenance and
a non-elevated test user. The generated candidate must require build 22000.
It never imports a certificate or deletes existing user history to make a target
appear clean. `-PreflightOnly` makes no installation changes; actual lifecycle
execution additionally requires `-DisposableTargetAcknowledged`. It exercises
installed AUMID activation, a real prior receipt, an increasing-version upgrade,
byte-identical receipt export from upgraded history and preservation of the
external fixture files across removal.

The default **rehearsal** does not pause before removal. For a newly signed
ordinary preview pair, [attended preview checks](../../docs/release-validation.md#attended-preview-checkpoint)
require `-AttendedPreview`, both source revisions and an independent desktop
assembly hash on both invocations. The harness verifies the installed candidate,
runs the UIA checks, then yields to the operator before removal. Closing the
app and typing `UNINSTALL` permits removal only, not an accessibility verdict.
Neither mode qualifies the separate experimental package. The installed
lifecycle and attended checks remain **not-run**.

Run `pwsh -NoProfile -NonInteractive -File .\src\ChangeProof.Desktop\Tests\installer-support-tests.ps1`
from the repository root for synthetic inventory, identity, preservation,
handoff and refusal controls without deployment, trust changes or live UI.

See [the dated qualification record](../../docs/release-validation.md#installer-and-accessibility-qualification-2026-12-11)
for the test-signed pair, hashes, cryptographic controls, actual results and
remaining prerequisites. Disposable self-signing is not release-publisher
signing. No test certificate was trusted on the shared host.
