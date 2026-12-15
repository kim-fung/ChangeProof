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

## Contained edit qualification (not a release gate pass)

Ordinary builds keep the panel collapsed and disabled, do not reference
ModelHost and refuse a forced selection. Only the following **build-time**
opt-in includes the live builder and ASP.NET Core 10 model bridge. Use clean,
separate outputs; building does not register or install the app.

```powershell
$project = '.\src\ChangeProof.Desktop\ChangeProof.Desktop.csproj'
dotnet build $project -c Release -p:Platform=x64 -r win-x64 -p:EnableContainedCopilotQualification=true
dotnet run --project .\src\ChangeProof.Desktop\Tests\ChangeProof.Desktop.Tests.csproj -c Release -p:EnableContainedCopilotQualification=true
winapp package $project --arch x64 --no-sign --self-contained -p SelfContained=true -p EnableContainedCopilotQualification=true
```

Check the actual package root for `ChangeProof.Desktop.dll`,
`ChangeProof.ModelHost.dll` and the exact manifest below; verify the bundled
ASP.NET runtime and `licenses\model-host` notices. Do not package a creator,
agent, model or credentials. Record the clean SHA, switches, SDK and package
and desktop DLL hashes. Signing and guest trust are separate approvals.

On the specifically approved unlocked disposable Windows 11 x64 guest, use
the **installed** non-elevated package. In New session expand **Selected-file
Copilot edit**. Enter just the port of the already running guest-local
`qwen3-1.7b-generic-cpu:2` service. Settings for post-run review are unrelated.
Before installing the companion, run **Review companion refusal control**.
Check the actual reason and empty marker directory as described in the
[guest procedure](../../docs/windows-execution.md#gate-1-packaged-guest-procedure).
An unavailable model, unsupported host or invalid parent is not this control.

After separately approved guest provisioning, choose the disposable repository,
enter the absolute pinned Copilot path and task, explicitly select ACP and
isolated GUI, and leave observation, network and all custom options off.
Pick an existing file, turn on **Selected-file mode**, and use **Review boundary
and start**. Review the path, task and endpoint; Cancel is the default.
Approval permits repeated `write(file)` for the **entire session**, not one
tool call. Only the selected existing file and a disposable profile are writable;
the workspace root and receipt store are denied. ACP permission requests and
client filesystem/terminal callbacks remain denied. The single initial prompt
runs with automatic EOF, Stop and a five-minute cancellation deadline.
Selection, cancellation, workspace changes and launches never save consent.
Clearing the file does not turn off selected-file mode: turn it off explicitly
and clear the file to return to ordinary launches. No refusal retries a wider
policy. Inspect both exports and reopen the same receipt after restarting.

### Staging provenance

Only the exact trusted **text manifest**, not the creator payload, is included
in this separate stage: runtime `7e7170e8fafa0dc2889132dce0d686f6349ac49b`,
build ID `4c0469a17ce527f5b2abb8dd67c913a2ee96c53df10f96422b7d88f95ff7b23b`,
manifest SHA-256
`256D834FE1C72D0A126C4E386084BDD31E721332C532AF7ECA5578F32F619D18`.
The 860-file payload inventory was independently reconstructed and produced
the identical 178348-byte manifest. This is not an installed companion or an
approved signed release. The separate installer qualification branch and its
test-signed artifacts do not contain this experiment.

The staging view-model/transport harness passes 38 assertions, including scope
selection/clear, workspace changes, invalid filename grammar, vanished files,
explicit consent, extra-flag rejection and refusal before ordinary launch.
The WinUI build has zero warnings/errors. The panel was not activated or tested
with a live picker, keyboard, screen reader or guest; hidden/disabled source and
build-output checks are not an interactive UI pass.
The unsigned, uninstalled staging MSIX built from
`586bc5f0de55751ee6cb63576c2886955a490472` is 123355440 bytes, SHA-256
`7056F1B1701C132A4CE5D9596605A42958E3DF785A42F83BBEAB0576A2B61250`.
That superseded archive root contains the earlier `f771917` manifest, no companion creator
payload, and no ModelHost assembly. No certificate, registration, companion
installation, model listener or UI activation was performed for this stage.
Do not pair that earlier archive with the final `7e7170e` companion. The final
manifest was refreshed only on the disabled staging revision; qualification
artifacts and the separate installer branch remain unchanged.
The matched final unsigned MSIX built from
`bd0e32787ecf5ed367427fa33f326327d105a9e7` is 123355426 bytes, SHA-256
`CF6EF0C4669CAFE0B3CACEAE487C6843722269789C6434C5FEEDAC32C69ED08C`.
Its actual root manifest matches the final build ID/hash above; no creator,
ModelHost or private-key payload is present. Both signed qualification package
hashes were rechecked unchanged. This final staging pair was not installed or
activated, and its selector remains unavailable. Those historical binaries
are not the qualification-enabled build described above.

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

The dependency-free executable test project links the actual view model and
line-input transport; failures return a nonzero exit code.

`Tests\ui-tests.ps1` exercises a locally activated, packaged desktop against a
fresh synthetic workspace. Run it only on a desktop where UI interaction is
permitted. It captures structured assertions and screenshots into a caller-owned
artifact directory. Windows Sandbox is preferred for manual/UI checks when ready;
a pending restart or unavailable Sandbox must be reported, not silently repaired.
The test does not constitute a real coding-agent, MXC-enforcement, authentication
or accessibility certification.

Focused packaged-app checks additionally exercised real MXC execution and
deny-and-record events, saved a JSON export through the privacy dialog and native
picker, and verified persisted receipts after restart. The view-model/transport
harness has 25 assertions, including ACP argument recording, chunk assembly,
input EOF and control-byte visibility.

`Tests\agent-ui-tests.ps1` accepts a caller-supplied disposable launch JSON,
the known local app PID and a fresh artifact directory. It exercises two real
Copilot turns and a saved observation-only receipt. Optional `-AnalysisEndpoint`
and `-AnalysisModel` arguments test post-run review separately; they do not
configure the agent's provider. No agent binary, model or credentials are
downloaded by this script.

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
signer, the expected computer name and separately recorded image provenance.
It never imports a certificate or deletes existing user history to make a target
appear clean. `-PreflightOnly` makes no installation changes; actual lifecycle
execution additionally requires `-DisposableTargetAcknowledged`. It exercises
installed AUMID activation, a real prior receipt, an increasing-version upgrade,
byte-identical receipt export from upgraded history, and uninstall while
preserving the external synthetic workspace. The lifecycle remains **not-run**
until the target and any guest-only certificate trust are approved.

See [the dated qualification record](../../docs/release-validation.md#installer-and-accessibility-qualification-2026-12-11)
for the test-signed pair, hashes, cryptographic controls, actual results and
remaining prerequisites. Disposable self-signing is not release-publisher
signing. No test certificate was trusted on the shared host.
