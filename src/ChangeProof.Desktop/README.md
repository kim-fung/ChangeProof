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

Contained-model agent execution is not included in this preview.
Actual packaged validation failed with MXC error `0x800706F4` when the creator
and allowed peer shared the package identity. An installation-embedded creator
helper also acquired package identity and correctly refused before launching
any workload; no model requests completed. No temporary helper relocation,
identity rewrite, capture relaxation or unrestricted fallback is used.
The separately installed companion route was also stopped: native directory
handle/oplock controls did not prevent new installation members from appearing
while the pin was held. No trusted companion, runtime extraction, watcher/ACL
workaround or alternate identity deployment is supplied. Neither a contained
model conversation nor a contained coding edit is claimed.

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
.NET 10 and Windows App SDK runtime dependencies. To bundle them:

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

The package includes ChangeProof's `LICENSE.txt`, the shared
`THIRD-PARTY-NOTICES.txt`, and original pinned dependency license/notice texts
under `licenses`, including desktop-specific components in `licenses\desktop`.
Those components retain their own terms; ChangeProof's MIT license does not
relicense bundled Microsoft runtimes or the MXC SDK.
`licenses\Microsoft.Mxc.Sdk-1.2.0\REDISTRIBUTION-STATUS.txt` records a remaining
upstream Windows-native Rust standard-library notice provenance gap.
The inventory is not a full native redistribution compliance certification.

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
harness has 25 assertions, including explicit GUI compatibility gating,
ACP argument recording, chunk assembly, input EOF and control-byte visibility.

`Tests\agent-ui-tests.ps1` accepts a caller-supplied disposable launch JSON,
the known local app PID and a fresh artifact directory. It exercises two real
Copilot turns and a saved observation-only receipt. Optional `-AnalysisEndpoint`
and `-AnalysisModel` arguments test post-run review separately; they do not
configure the agent's provider. No agent binary, model or credentials are
downloaded by this script.

Real host-side post-run analysis with `qwen3.5-2b-text-generic-cpu:1` returned
evidence-linked, explicitly unverified process/file findings on a small receipt.
The earlier 0.5B model returned invalid JSON, and the 2B model timed out on a
protocol-heavy agent receipt. A compact-request retry rejected an unknown
evidence reference. These failures remained explicit limitations with
deterministic review intact, not cloud fallbacks or successful-model claims.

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
