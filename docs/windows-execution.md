# Windows execution

`ChangeProof.Execution.Windows` targets .NET 10 LTS and embeds the public
`Microsoft.Mxc.Sdk` **1.2.0** NuGet package, including its native runtime.
It does not shell out to an imagined `mxc.exe` command and does not require
vendored binaries. Restore through your configured NuGet feed.

## Execution boundary

`MxcExecutionBackend` accepts only `ExecutionMode.Enforced`. It selects the
Windows ProcessContainer backend explicitly, probes host capabilities and
the exact request, and requires native `BaseContainer` isolation without
host-DACL augmentation. No AppContainer DACL mutation, permissive learning
mode, audit mode, alternate backend, or unrestricted fallback is enabled.
Unsupported requests fail before launching the workload.

The default strict policy disables GUI initialization. The separate,
default-false `AllowIsolatedGui` compatibility option permits the workload's
own GUI subsystem only when the request probe advertises **all ten** required
UI restriction capabilities. It explicitly retains container-scoped UI
handles and atoms, denies both clipboard directions and input injection,
denies desktop switching/shutdown and system-settings changes, and disables
IME changes. This option is refused if network access is enabled. It does
not grant the host profile, registry access or terminal emulation, and never
changes system DLL ACLs. There is no automatic retry with this option.

Suggested policy-editor wording:

> **Allow isolated GUI initialization (compatibility)** — permits the
> workload's own GUI subsystem; host-window handles/atoms remain isolated,
> clipboard/input injection/system controls remain denied. Network remains
> denied. Not a terminal emulator.

The selected workspace is writable. Additional read-only, writable and
explicitly denied paths come from `ExecutionPolicy`. Paths must be absolute.
Network egress defaults to deny; ingress and host-loopback access are denied.
The current core policy exposes only a coarse explicit `AllowNetwork` switch,
not per-domain allow rules. It should not be enabled for an untrusted workload
merely to make authentication work.

### Selected local-model-only sessions

**Off in ordinary builds.** A qualification-only packaged path is available
for an approved guest test below. No contained packaged model-backed turn or
coding action has been validated. Do not promote this mode on component evidence.

HTTP hosting lives in the separate `ChangeProof.ModelHost` project; packaged
callers must reference it explicitly. It retains the
`ChangeProof.Execution.Windows.LocalModelBridge` namespace/API and implements
the narrow `ILocalModelBridge` execution contract. Only that opt-in project
requires ASP.NET Core 10. Ordinary CLI execution and the trusted native creator
continue to require only .NET 10, not the ASP.NET shared framework.
The default-false opt-in is omitted from ordinary receipt JSON, preserving the
existing policy wire shape. An explicitly enabled value persists for review;
the public schema and CLI options are not promoted by this checkpoint.
Self-contained model-host deployments must retain the pinned ASP.NET license
and full original third-party notice under `licenses\model-host`.

The separate, default-false `AllowLocalModel` policy is not broad network
access. It requires an explicitly started `LocalModelBridge` inside the
real packaged desktop process and rejects combination with `AllowNetwork`.
The bridge verifies a selected model at a numeric HTTP loopback `/v1`
service, then listens on a fresh IPv4 loopback port. MXC receives only that
exact proxy endpoint and the actual desktop package-family identity.
General host-loopback access and direct public/private egress remain denied.
The native proxy arrangement requires the broader, bidirectional
`privateNetworkClientServer` capability; receipts disclose this separately
from the narrower identity/port scope established by native controls.

The bridge exposes only authenticated `/v1/models` metadata synthesized for
the selected model and bounded `/v1/chat/completions`. The text-only preset reconstructs
selected-model text messages, limits output to 128 tokens, and does not
forward tools, media, destination overrides, management routes, credentials,
cookies, redirects or CONNECT tunnels. Request/response bounds are 256 KiB
and 1 MiB, with one completion at a time and a 120-second deadline.
A per-session capability travels only over private runtime IPC and the
contained workload's explicit environment, never launch arguments, profile
files or the public launch request. Exact capability echoes are redacted
before evidence delivery. The listener stops when execution ends.

`PrepareCopilotRequest` creates a fresh disposable profile beneath a caller-
supplied temporary parent outside the workspace. Packaged callers must pass
their actual `ApplicationData.Current.TemporaryFolder.Path`, not a logical
path subject to package redirection or a path within the receipt store.
The returned request explicitly grants this auxiliary profile writable
access; callers must show it in the execution boundary. Profile removal
belongs to `DisposeAsync`. No host Copilot profile or credentials are copied.
The preset is deliberately text-only: native tools are not made available,
and the ACP adapter still declines all client permission requests. A reply
about creating a file does not establish that the agent edited anything.

#### Trusted native execution creator

MXC 1.2.0 has a packaged-creator/own-proxy-peer limitation tracked in
[microsoft/mxc#1803](https://github.com/microsoft/mxc/issues/1803).
The original installation-relative `ExecutionHost` layout supported the
**unpackaged transport fixture only**. Actual desktop deployment established
that an image inside the registered MSIX acquires package identity. The host
therefore correctly refused with
"execution creator must have normal unpackaged identity; no workload was
launched." The bridge reported zero completed, rejected and failed requests
and stopped its listener; no contained model request occurred.

The staging-only replacement reuses the standalone Windows CLI as an explicitly
installed companion. Its `companion serve` entry point implements the same
private control protocol and verifies native unpackaged identity and a
non-elevated token before workload admission. The agent still starts only
inside native containment. This is not a packaged deployment success claim:
the installed companion and the real desktop-parent path require independent
verification before enabling the model option.

The new qualification candidate's only execution location is the native
`ProgramFilesX64\ChangeProof\Companion\<buildId>\changeproof.exe` known folder.
There is no caller-supplied executable path or PATH search. The desktop must
ship the exact trusted `ChangeProof.Companion.json` as package content, containing
the expected executable, complete file lengths/hashes and build identity.
That identity is the SHA-256 of ordinal-sorted relative paths, lengths and file
hashes, not a self-reported version. Candidate validation rejects missing,
changed, unexpected or unsafe contents and retains expected file handles
without write/delete sharing.

**The previous per-user candidate remains rejected.** Retaining existing-file and
ancestor handles does not prevent adding a new loader-probed file or directory.
The [documented directory-content oplock semantics](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_request_oplock)
are advisory, not a synchronous membership barrier. Bounded local fixed-NTFS
controls granted an RH oplock, then observed separate-process
`CreateDirectoryW` and `CreateFileW(CREATE_NEW)` succeed while handles remained
held and before acknowledgement. A later change notification or cancellation
cannot establish that the new entry was never visible.

The replacement machine candidate requires an independently approved administrator
to provision the self-contained Windows x64 CLI once with `companion install-machine`.
The CLI does not request elevation, change ACLs, overwrite a differing installation,
or install during an execution session. Newly created objects must inherit adequate
protection; unsafe ownership or permissions cause refusal, not repair. Interrupted
installs remain incomplete and must be inspected by the administrator rather than
silently replaced. The source distribution must first be verified through an
independently trusted channel; a manifest shipped beside an arbitrary executable
is not, by itself, publisher authentication.

Acquisition checks the package-content manifest against every installed asset,
retains no-write/no-delete handles and verifies ownership/DACLs for the installation
and descendants. Only SYSTEM, built-in Administrators and TrustedInstaller may
hold mutation permissions. Null DACLs, unsupported ACE types, untrusted owners,
additional/mismatched assets, reparse points, writable workload overlaps and
untrusted security-control rights on ancestors refuse before helper launch.
The bundled runtime must be self-contained, not resolved through an unpinned
framework or additional probing path. The parent must have its actual matching
package identity and must not be elevated; the independent creator must have
neither package identity nor elevation. Administrators and the operating system
remain in the trusted computing base; retained handles do not protect against a
trusted administrator intentionally changing ACLs.

Build a candidate without installing it:

```powershell
.\eng\publish-companion.ps1 -OutputDirectory C:\artifacts\new-companion-candidate
```

The desktop candidate must include the resulting exact `ChangeProof.Companion.json`
as immutable package content, not the companion executable or a caller-selected
manifest. After independently verifying that distribution in an approved disposable
Windows target, an explicitly authorized guest administrator can run its
`changeproof.exe companion install-machine`. Subsequent desktop and agent execution
must use a normal non-elevated token. The installation command is not permission
to elevate on the developer's shared host.

This is unqualified code, not a released mode or a completed coding task.
No protected companion has been provisioned here and no packaged-parent model
request is claimed. The available local Sandbox reports a pending restart;
no reboot, feature/trust/ACL change or host elevation was performed. An approved
disposable Windows target with MXC support and scoped guest-admin provisioning is
still required. The ordinary Copilot model preset remains text-only with tools denied;
a contained text reply cannot satisfy the named coding-agent file-edit gate.
The combined workflow must demonstrate the actual agent edit in an initially
dirty workspace, preserved earlier user edit, native restricted-access denial,
receipt exports/reopening and unavailable-companion refusal. No ACL/policy changes,
automatic installation, per-run extraction, identity removal/spoofing, undocumented
breakaway or weaker containment fallback was used.

The [public ACP tool-call contract](https://agentclientprotocol.com/protocol/v1/tool-calls)
does not make the reported tool name, `locations` or arbitrary `rawInput` an
enforced file capability; these are agent-authored metadata. The server's
`allow_once` option selects an agent-owned operation, not a standardized native
single-path scope. GitHub documents
[`--allow-tool='write(relative-file)'`](https://docs.github.com/en/copilot/how-tos/copilot-cli/use-copilot-cli/allowing-tools)
as a specific-file native permission. This is **session-scoped**, not a one-call
approval; the qualification profile explicitly discloses and requires consent
for that scope and validates parser-safe literal path syntax. Actual pinned
Copilot/ACP behavior still requires verification. No such profile is enabled
in ordinary builds. No approval
has been inferred from a title or a plausible `rawInput.path`. The client continues
to deny tool permissions and now explicitly rejects unsupported client RPCs
with JSON-RPC `-32601`, including `fs/write_text_file`. It never performs a file
edit or launches a shell on the agent's behalf.

The staging API `PrepareCopilotEditRequest(request, selectedRelativeFile,
confirmSessionScopedWrite: true)` requires a fresh bridge, explicit consent and
an existing ordinary relative file before preparing the profile. Consent defaults
to false. Desktop can reuse the public pure
`CopilotEditScope.ValidateRelativeFile(relative)` syntax validator; it does not
inspect a file, grant access, qualify compatibility or prepare a session.
The profile rejects custom arguments/environment or extra user grants, pattern
metacharacters, traversal, absolute/ambiguous paths, reserved device names,
reparse traversal, hard-linked files and a different agent binary. This candidate
pins `@github/copilot-win32-x64@1.0.121` executable SHA-256
`30FADCC84D79B058729CE10F6FAD55216F35189FC0CFBF946E6B2001A3EA9D19`.
Its only advertised native tool is `edit`; `write(relative/file)` is a
session-scoped permission, not an ACP metadata approval. The desktop passes
`receiptStore: store` during preparation so the exact store denial that
`SessionService` adds is already in the frozen policy, alongside the workspace
denial. Removing or substituting it still refuses. The approved launch
arguments, environment and path grants cannot subsequently be broadened.
The executable remains read-only pinned; the selected existing file permits
in-place writes but is pinned against replacement. Editors that need an atomic
rename or a temporary sibling may fail rather than receive a directory-wide grant.
The ordinary `PrepareCopilotRequest` preset remains text-only with all tools denied.

The pinned native CLI's tool definition was observed in one credential-free,
explicitly observation-only synthetic-provider capture: it advertised `edit`
with string `path`, `old_str` and `new_str`, schema `required: ["path"]` and an
absolute-path requirement in its description. The provider replied only
`CAPTURE_ONLY`; the native process exited 0 and the selected fixture file was
unchanged. This establishes the advertised data contract, not execution inside
MXC, local-model inference, an actual edit or a successful packaged workflow.

Only the opt-in scoped profile admits that exact observed definition. Its data
boundary reconstructs selected-model text/history, forces non-streaming upstream
JSON, temperature 0, at most 1,024 output tokens and no parallel calls. The entire
response is bounded to 128 KiB and validated before any downstream bytes are
released. Streaming clients receive newly encoded SSE from the validated JSON,
never a raw upstream tool stream. At most one `edit` response per session is
accepted, with exactly the selected canonical absolute path, nonempty `old_str`
and bounded replacement text. Other tools, extra calls/fields, alternate path
spellings, capability echoes and mutated/replayed histories fail closed. Requests
are bounded to eight completions. Tool JSON remains inert data in ChangeProof;
only Copilot inside the requested native boundary may interpret it. The bridge
never dispatches tools or implements host filesystem/terminal callbacks.

The tool-call and tool-result history fixtures are **synthetic**, including the
one-edit/ID-matching continuation checks. The exact missing positive operation is
an actual pinned Copilot native edit response, its resulting provider history
and filesystem effect under the packaged MXC/companion boundary. No such response
was requested from the capture stub, no real model-backed coding task occurred,
and no actual editor-result history is claimed. If Copilot emits a different
history envelope or needs atomic replacement, the candidate refuses rather than
guessing a schema or broadening access.

A separately qualified **tool-capable** local model is a prerequisite for the
guest workflow; summary quality and `/models` discovery do not establish native
tool compatibility. Coordinator-reported host-side proposal-only checks returned
HTTP 500 twice for `qwen3.5-2b-text-generic-cpu:1`, with a missing model-published
tool-marker error. `qwen2.5-0.5b-instruct-generic-cpu:4` produced one mismatching
edit proposal and then a response without a tool call. No tool was executed in
those checks. Do not prescribe the 2B summary model for agent tool calling or
certify the 0.5B model from this evidence. A failed completion, disallowed proposal
or no-edit response must be recorded as such, never as completion of the task.

On 2026-12-11, a bounded inert component probe source-linked the unchanged staging
`f771917` validator to the coordinator-loaded local `qwen3-1.7b-generic-cpu:2`. One HTTP
request used only the observed native descriptor and newly authored synthetic
messages, not an agent transcript. The live response was HTTP 200 and proposed
one `edit` with the exact selected synthetic path and before/after strings.
That **unmodified validator rejected it**, first at the additional usage fields
`prompt_tokens_details` and `completion_tokens_details`. The same response also
contained unadmitted `choices[].logprobs`, `message.reasoning_content` and
`message.refusal` fields. No response adapter or validator relaxation was applied.
The probe stopped after that one request; a synthetic tool-result continuation
was not sent because the initial response was not admitted. No native Copilot,
tool execution, workspace file access, actual agent history or packaged/MXC
workflow was involved. This model is a promising proposal candidate, not an
integration-qualified replacement for the missing positive gate.

The corrected response normalizer admits only the observed inert metadata forms:
absent or null `logprobs`/`refusal`, optional empty or whitespace-only
`reasoning_content` of at most 1,024 characters, and numeric
`prompt_tokens_details.cached_tokens` / `completion_tokens_details.reasoning_tokens`.
Token counts must be nonnegative integers at most 1,000,000; each detail count
also requires and cannot exceed its parent count. Other detail keys, missing or
malformed counts, real refusals and substantive reasoning fail closed. On a
call-bearing response, ordinary content must likewise be null or whitespace-only
and at most 1,024 characters. It is canonicalized to null. All admitted metadata
is discarded, never surfaced downstream or used as evidence of execution.
Only response-envelope normalization changed: native tool names, argument
schemas, selected paths, call/session limits and strict client history fields
remain enforced before any JSON/SSE bytes are released. Regression fixtures
reproduce the captured shape using synthetic text, including zero-output cases
for malformed/oversized metadata, refusals, substantive reasoning/content,
unknown fields, additional tools, bad arguments and wrong paths.

The corrected validator was then exercised with the same live model and
synthetic-only fixture, bounded to two requests. It accepted the first HTTP 200
response and its exact selected path/before/after proposal, discarding the
admitted inert metadata and whitespace. The second request appended the
canonical issued call and an explicitly **synthetic non-execution** tool result.
The model's HTTP 200 continuation contained substantive reasoning and another
edit call. The validator correctly refused it; neither reasoning nor that call
was released as validated output. The probe stopped without retries, tools,
workspace access or changed approvals. This demonstrates the envelope repair
and continuation guards, not a fully compatible model, actual native agent
history, an executed edit or packaged/MXC success.

The transport component pins its working directory to the installation,
clears inherited environment, and supplies workload environment only through
private control pipes. Writable grants overlapping the trusted installation,
including ancestor/descendant grants and traversed reparse-point directories,
are refused.

Typed, bounded private control frames are separate from workload streams:
agent JSON output cannot become a host command. A private admission
acknowledgement retains the real root process handle before native lifetime
state is released. Runtime helper events use `backend.helper*`, not
`process.started`; root lifecycle and denial records retain their native
sources. Stop and parent EOF cancel native execution. Unexpected helper
termination fails explicitly and triggers emergency root cleanup rather than
returning a fabricated exit code. The pinned SDK also uses an explicit
inherited-handle list for workload stdio and kill-on-close enforcement jobs.
Default model-session captures use the verified physical temporary-profile
parent, avoiding package filesystem redirection across the helper boundary.
Helper TEMP/TMP and raw report storage share a fresh parent-owned capture
root, removed even on helper failure; temporary ETLs cannot escape into
global TEMP. An explicitly supplied capture root must likewise be a physical
path outside all workload grants.

The workload environment is not inherited. MXC requires `SYSTEMROOT` and
`LOCALAPPDATA`, so only those directory-valued OS variables are supplied by
default; explicit permitted environment entries override them. No host
credential files or credential-bearing environment variables are copied.
Grant required tool/runtime directories individually rather than the whole
user profile. An accessible executable does not imply access to its runtime,
configuration, profile, credentials, subprocesses or network services.

`ObservationOnlyBackend` accepts only an explicit
`ExecutionMode.ObservationOnly` policy. It **does not enforce filesystem,
network, registry or credential isolation**. It clears the inherited
environment and supplies only the request's environment entries. Process-tree
termination is best effort, not a security boundary.

## Gate 1 packaged guest procedure

**BLOCKED until a specific disposable, unlocked Windows 11 x64 guest is
approved.** Record its image provenance, OS build, MXC 1.2.0 support, native
denial capture and isolated-GUI capabilities. Verify the signed package and
the [qualification build](../src/ChangeProof.Desktop/README.md#contained-edit-qualification-not-a-release-gate-pass)
against independent hashes. Record the exact integrated SHA and package
SHA-256, not a staging or rehearsal hash. Obtain separate approval for trust
and administrator installation **in that guest only**. Do not change host
policy, permissions or trust. Run the app and companion non-elevated.

Use the original self-contained `win-x64` companion from engine revision
`7e7170e8fafa0dc2889132dce0d686f6349ac49b`, not an integrated CLI republish.
Verify the distribution independently before running anything, including
all 860 asset lengths and SHA-256 values against the packaged manifest,
SHA-256 `256D834FE1C72D0A126C4E386084BDD31E721332C532AF7ECA5578F32F619D18`.
Neither a self-supplied manifest nor a local rebuild authenticates a publisher.
Use the pinned 1.0.121 executable above outside the repository. Start the
approved guest-local model separately; only `http://127.0.0.1:PORT/v1` and
`qwen3-1.7b-generic-cpu:2` are offered by this build. Its historical validated
proposal and rejected synthetic continuation are not an agent result.

1. **Companion missing, before installation.** Confirm the pinned Program Files
   directory is absent. In the installed package, enter the service port and
   explicitly confirm the separate companion refusal control. This submits
   fixed `cmd.exe /d /q /c "echo CONTROL>marker.txt"` to the same bridge, MXC
   adapter and protected companion acquisition path, without ACP or any
   caller-supplied command. Its working directory is a fresh, empty
   `ChangeProof-control-<GUID>` under the app's physical temporary folder.
   Save the JSON locally. Require `refused`, `exitCode: null`, an
   `executionRefused` identifying the **missing versioned companion**, no
   `backend.helper` or `process.started`, zero completions, a stopped listener,
   complete empty before/after snapshots and no changes. Independently enumerate
   that same directory (match the receipt leaf to the installed package's
   `TempState` directory). It must exist and be empty, with **no marker**.
   A different refusal, missing directory, failed enumeration or any start is
   not a pass. Keep this session ID separate from the edit. Do not tamper with
   an installed payload to arrange this test.
2. **Approved guest installation only.** After the independent authentication
   and specific administrator approval above, provision once using the original
   distribution's `changeproof.exe companion install-machine`. Verify its
   build-ID directory and return to the standard user. Do not repair failed
   checks by relaxing a DACL or relocating the creator. Confirm native capture
   actually works with a separate synthetic allowed-write/denied-read control
   from [release validation](release-validation.md#opt-in-real-windows-11-x64-host).
3. **Prepare synthetic input, before launch only.** Use a fresh short ASCII
   path on local fixed NTFS, outside package storage and tools. The following
   creates an ordinary repository, commits once and leaves two tracked files
   dirty. Retain this PowerShell session for independent read-only comparisons.

```powershell
$ErrorActionPreference = 'Stop'
$ws = Join-Path $env:TEMP ('cp-edit-' + [guid]::NewGuid().ToString('N'))
git init -q $ws
if ($LASTEXITCODE) { throw 'Fixture init failed' }
$selected = Join-Path $ws 'selected.txt'
$draft = Join-Path $ws 'draft.txt'
[IO.File]::WriteAllText($selected, "color=blue`n")
[IO.File]::WriteAllText($draft, "draft`n")
git -C $ws -c core.autocrlf=false -c index.version=2 add -- selected.txt draft.txt
if ($LASTEXITCODE) { throw 'Fixture staging failed' }
git -C $ws -c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgSign=false commit -qm baseline
if ($LASTEXITCODE) { throw 'Fixture commit failed' }
[IO.File]::WriteAllText($selected, "color=blue`nuser-note=keep`n")
[IO.File]::WriteAllText($draft, "uncommitted draft`n")
$before = (Get-FileHash -LiteralPath $selected).Hash
$preserved = (Get-FileHash -LiteralPath $draft).Hash
git -C $ws status --porcelain
```

4. **Real packaged task.** Follow the desktop steps above. Select `selected.txt`
   and prompt: `Use edit once on <absolute selected.txt path>. Replace the
   exact line color=blue with color=green. Preserve user-note=keep and all
   other bytes. Do not use a shell.` Substitute the actual absolute path;
   do not use a synthetic provider, perform the edit yourself or grant a
   directory to support an atomic rename. Keep other editors and writers out.
   No host filesystem or shell callback is provided. Export JSON and Markdown
   through the privacy review to fresh paths outside the workspace. Quit,
   relaunch the same installed package, select the exact ID from history and
   export again. Compare both pairs byte-for-byte. Verify the file on disk:

```powershell
$expected = [Text.Encoding]::UTF8.GetBytes("color=green`nuser-note=keep`n")
$after = (Get-FileHash -LiteralPath $selected).Hash
if ($before -ceq $after -or $after -cne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($expected)) -or
    (Get-FileHash -LiteralPath $draft).Hash -cne $preserved) { throw 'Wrong edit or lost draft' }
git -C $ws status --porcelain
```

5. **Inspect independent evidence.** Require a complete dirty Git baseline
   (both worktree statuses `modified`), both before hashes, one `modified`
   delta for `selected.txt` matching `$before` and `$after`, unchanged draft
   hash, and no omissions or unrelated changes. Verify the actual export
   IDs, policy, exact grants, `agent.permissionScope`, `backend.helper.identity`,
   native root start/exit and effective `contained: true`. Require a successful
   `localmodel.usage` with no failures/rejections and stopped listener; check
   `localmodel.edit` for a validated proposal and matching agent history.
   This event records protocol facts, **not** a filesystem result. Require
   a `policy.denied` in this same receipt from `MXC native captureDenials/block`
   with the actual restricted resource, access, time and root PID. No matching
   native denial means the case did not pass. A separate synthetic control,
   ACP permission cancellation, prose, `end_turn` or exit zero cannot replace
   it. Check profile and capture cleanup. Inspect any collection, agent or
   continuation failure separately; never convert a partial run into a pass.

Record `PASS`, `FAIL`, `BLOCKED` or `NOT RUN` per case with the source,
package, environment and redacted evidence IDs/hashes. Keep raw receipts,
exports, paths, prompts, transcripts and machine identifiers local. The
disposable fixture and control directory can be removed after verification.

## Interaction and evidence

Both backends implement `IExecutionBackend.ExecuteAsync`, accepting a
`TextReader` for stdin, an async evidence callback, and cancellation for Stop.
A channel-backed `TextReader` can supply successive input lines. Null stdin
means immediate EOF. Caller-owned readers are not disposed.

This is **line-oriented redirected UTF-8 I/O**, not ConPTY. Output is buffered
until newline/EOF so a credential split across native reads can be redacted
as one record; prompts without newlines are delayed. Lines longer than 64 KiB
are omitted with an explicit collector failure. Redaction is heuristic, not
a guarantee that arbitrary sensitive output is safe to export. Full-screen
TUIs and console-dependent authentication are not claimed to work.

### Plain-language Copilot ACP

`new CopilotAcpBackend(innerBackend)` is an explicitly selected named adapter
over either execution mode. It preserves the selected boundary and environment,
adds `--acp --stdio`, initializes ACP and opens a session in the chosen workspace.
For this named adapter only, `LaunchRequest.Task` is the initial plain-language
prompt; additional prompts come from newline-delimited `TextReader` input.
Null input runs the initial prompt then closes stdin normally. Interactive
callers must close input after their final turn, or cancel to terminate.

Readable agent text is emitted as `stdout`; sanitized JSON is retained
separately as `agent.protocol`. JSON string values are redacted structurally
before parsing so masking credentials does not corrupt protocol framing.
Both are **untrusted agent output**, not independent process or action evidence.
ACP permission requests are always declined; there is not yet a tool-approval
UI in this adapter. Protocol failures and explicitly agent-reported `Error:`
chunks produce `agent.error`. The latter is a conservative agent-reported
failure signal, not independently verified evidence of an OS denial.

The adapter never converts a failed enforced request to observation-only.
Its `end_turn` event means that the agent ended a turn, not that a model
request succeeded or that requested work occurred.

Only the directly launched root process is independently observed:

| Kind | Source | Fields |
|---|---|---|
| `process.started` | `System.Diagnostics.Process` (observation) or `Microsoft.Mxc.Sdk/1.2.0/ProcessContainer` (enforced) | returned root PID |
| `process.exited` | same | root PID and observed exit code |
| `stdout`, `stderr` | same | redacted untrusted output and root PID |
| `policy.denied` | `MXC native captureDenials/block` | native event timestamp; PID when nonzero and representable |
| `collector.failure`, `coverage`, `backend.warning` | collector/backend | explicit limitations |

Launch argument values are intentionally omitted from process event messages.
No independent child process, shell built-in, installation success, network
traffic or registry activity is inferred from output or root exit status.
Stdout and stderr are separate streams and have no guaranteed combined order.

## Denial capture

Deliberate prelaunch policy or capability rejection throws
`ExecutionRefusedException`; ordinary executable/spawn and postlaunch failures
are not reclassified as policy refusal. Policy validation precedes capture
directory creation. Because the SDK requires the final report's parent to
exist, the exact output-path probe runs inside the same cleanup scope as spawn.
Any refusal, failed spawn, cancellation or completed run removes its private
per-run capture directory.

Native deny-and-record capture is enabled only when the runtime advertises
`CaptureDenials`. `RequireDenialCapture` refuses execution if that capability
is missing. Requested explicit denied paths likewise require advertised
`FilesystemDeniedPaths`; they are not silently dropped.

The default private capture root is
`%LOCALAPPDATA%\ChangeProof\captures`, overridable by the constructor. It
must be outside **all** granted workload filesystem roots. Each run uses a
unique subdirectory. Reports are read only from that subdirectory, normalized
and redacted, and the raw per-run output is removed afterward. Missing,
malformed, oversized or truncated reports produce collector failures rather
than an empty, success-shaped denial list. Importing a test report does not
constitute proof that an OS operation was blocked.

The core session service additionally denies its receipt store to the
contained workload. Observation-only mode cannot protect that store.

## Discovery

Built-in definitions list Claude Code, Codex, GitHub Copilot CLI and OpenCode.
They are discovery candidates, **not validated integration claims**.
`ExecutableDiscovery.LoadDefinitions` reads an array of `AgentDefinition`
records for additional integrations. Discovery searches absolute PATH
directories for `.exe`/`.com` and never searches the workload directory.
Batch and PowerShell scripts require an explicitly selected interpreter.

## Privacy and host requirements

**MXC Windows release binaries send Required diagnostic data to Microsoft**;
its current public documentation says these events are not controlled by
optional-telemetry consent. ChangeProof's local receipt storage does not
change this third-party SDK behavior. Review the upstream telemetry policy
before enabling the backend in environments requiring zero SDK telemetry.

Basic ProcessContainer support and denial-capture support are separate
runtime checks. No UAC, optional-feature changes or weakened host protections
are attempted by this adapter.

## Validation

Run:

```powershell
dotnet run --project tests\ChangeProof.Execution.Tests
```

The executable fixture suite uses disposable temporary directories, tests
real two-way redirected input, cancellation, lifecycle events, explicit-mode
refusal and synthetic denial parsing. On capable Windows hosts it additionally
runs a **real MXC** workload that writes an allowed workspace file, attempts
to read an ungranted harmless sibling file, and consumes native denial records.
On unavailable hosts it verifies fail-closed refusal and reports the native
fixture as skipped, not passed.

On Windows **26300.10248 x64**, SDK 1.2.0 reported native BaseContainer,
explicit denied-path and capture support. The controlled workload wrote the
allowed file, printed `BLOCKED` for the ungranted read, and generated 11 native
denial records. These results validate that fixture, not every coding agent,
every OS operation or complete monitoring.

The current staging suite passes **266 checks** on this host, including real MXC
cancellation while awaiting stdin, explicit denied subtrees inside the
writable workspace, stdin EOF disposal, split-read secret redaction, capture
cleanup, and the original blocked-read boundary with isolated-GUI enabled.
This includes 108 conservative descriptor controls, read-only native Program
Files/ancestor validation under retained pins, rejection of a real user-writable
directory, unelevated machine-install refusal and self-contained-runtime checks.
These controls do not establish that the companion was installed or that the
packaged positive workflow completed.
Ninety-five editor-data/SSE controls are explicitly synthetic JSON/protocol tests,
including zero emitted bytes for disallowed upstream calls, malformed/oversized
responses, unexpected media and unsuccessful responses.
The component-only selector below runs synthetic ACP and model-data checks;
the scoped-launch selector also checks the exact acquired native executable,
including the real session service's denial insertion and ACP wrapping, without
executing an agent or model:

```powershell
dotnet run --project tests\ChangeProof.Execution.Tests -c Release -- --copilot-component-controls
dotnet run --project tests\ChangeProof.Execution.Tests -c Release -- --copilot-edit-scope-controls C:\tools\pinned-copilot.exe
```

Three native component controls also establish the effective existing-file
scope: an explicit writable file below the denied workspace remains writable,
while an earlier dirty sibling is unchanged and creating an ungranted sibling
fails with native denial evidence. The policy is explicitly
`DeniedPaths = [workspace]`, `WritablePaths = [selected-existing-file]`; the
specific child grant overrides the denied/readwrite workspace parent under
[SDK 1.2.0 overlap semantics](https://github.com/microsoft/mxc/blob/v1.2.0/docs/schema.md#overlapping-paths-for-windows-basecontainer).
The command is a synthetic native policy control, not a coding-agent workflow
or evidence that Copilot's own file-edit implementation can operate with that
grant (for example, atomic replacement may require a broader directory grant).
Synthetic ACP tests separately cover initial/follow-up prompt translation,
permission rejection, protocol evidence, authentication failure and JSON-safe
redaction. They are labeled synthetic and do not stand in for a real agent.

The earlier unpackaged split-host transport fixture's eight real native checks
covered capture-required contained execution,
verified unpackaged runtime identity, stdin/EOF and forged-control output,
capability-echo redaction, capture cleanup, cancellation with native exit
evidence, forced helper termination without a surviving root or raw captures,
and private parent EOF with explicit transport failure. No
inference was requested by that transport-only fixture. These are historical
component results, not passes for the qualification-only companion path. Its
positive fixture cannot be promoted until the immutable-install prerequisite
is met; refusal is currently required. It does not replace the actual packaged
listener HTTP controls or a real model-backed agent turn.

### Named agent feasibility

These are separate results, not a blanket "agent supported" claim:

| Candidate and mode | Actual result |
|---|---|
| Copilot CLI 1.0.121-2, strict enforced | Native startup failed with `0xC0000142`; captured `ConvertToGui` and other denials. No protocol initialization. |
| Copilot CLI 1.0.121-2, explicit isolated-GUI enforced | Real ACP `initialize` response succeeded. `session/new` returned `Authentication required`; no credentials were supplied. Root remained contained and native denials were retained. No model-backed contained task was validated. |
| Copilot, same offline local-provider config under explicit isolated-GUI enforced | Both initialize and session creation succeeded without GitHub credentials. The prompt then retried and reported a connection timeout to the loopback provider. Root remained contained with exit code 0; no network-denial record was emitted. Copilot still emitted `end_turn`, which is not model success. |
| Codex 0.176.0-alpha.4-win32-x64, strict enforced | Same GUI-init startup failure before app-server initialization. |
| Codex, explicit isolated-GUI enforced | Runtime advanced, then its SQLite state migration 23 failed with "unable to open database file"; no successful app-server workspace operation is claimed. |
| Copilot CLI 1.0.121-2, separately selected observation-only + local Foundry | Real ACP initialize, session creation, prompt and `end_turn` completed against `qwen2.5-0.5b-instruct-generic-cpu:4`. The actual response included `CHANGEPROOF_PROBE` (2,401 input / 7 output model tokens). **Not contained**, no coding-tool action validated. |
| Production plain-language ACP wrapper, explicit observation-only + same Foundry model | Initial prompt, actual readable model reply, turn end and normal root exit succeeded. The small model returned hallucinated JSON text instead of the requested marker on this run. This confirms transport/inference, not reliable instruction adherence or coding quality. |

Both named binaries were acquired using the configured npm feed into session
artifacts, never vendored into the repository or globally installed. Profiles
and workspaces were disposable; no host credential files or credential-bearing
environment variables were copied. The observation-only smoke explicitly
selected a loopback-only local provider, set `COPILOT_OFFLINE=true`, exposed
only `view` while denying both `view` and `read` permission rules, and answered
any ACP permission request with cancellation. It was not a fallback from a
failed enforced run.

Optional reproducible probes (supply directly executable installed binaries):

```powershell
dotnet run --project tests\ChangeProof.Execution.Tests -- --agent-probe C:\tools\copilot.exe --isolated-gui
dotnet run --project tests\ChangeProof.Execution.Tests -- --codex-probe C:\tools\codex.exe --isolated-gui
# Explicitly uncontained; use only a separately selected local model endpoint.
dotnet run --project tests\ChangeProof.Execution.Tests -- --local-model-probe C:\tools\copilot.exe http://127.0.0.1:PORT/v1 MODEL_ID
# Same provider config, still enforced/network-denied: expected provider failure, never a fallback.
dotnet run --project tests\ChangeProof.Execution.Tests -- --enforced-local-model-probe C:\tools\copilot.exe http://127.0.0.1:PORT/v1 MODEL_ID
# Production plain-language wrapper, explicitly uncontained:
dotnet run --project tests\ChangeProof.Execution.Tests -- --local-model-adapter-probe C:\tools\copilot.exe http://127.0.0.1:PORT/v1 MODEL_ID
```

The pinned MXC networking documentation describes an identity-bound,
caller-created HTTP/S **proxy** as a possible narrow network peer, not arbitrary
access to a model REST service. A Foundry package registration does not prove
the identity of its listener or make that server a supported model-only proxy.
No compatible identified proxy was established or tested, so this adapter
does not expose that grant, open general loopback, or claim a contained
Foundry-backed agent turn.

## Official references

- [MXC public SDK overview](https://github.com/microsoft/mxc)
- [.NET V1 operations](https://github.com/microsoft/mxc/blob/main/docs/api-reference/dotnet/v1/api.md)
- [.NET V1 types](https://github.com/microsoft/mxc/blob/main/docs/api-reference/dotnet/v1/types.md)
- [ProcessContainer OS support](https://github.com/microsoft/mxc/blob/main/docs/backends/process-container/os-version-support.md)
- [Learning mode and denial report format](https://github.com/microsoft/mxc/blob/main/docs/learning-mode.md)
- [MXC telemetry](https://github.com/microsoft/mxc/blob/main/docs/telemetry.md)
- [Pinned SDK 1.2.0 proxy semantics](https://github.com/microsoft/mxc/blob/v1.2.0/docs/backends/process-container/networking.md)
- [Copilot ACP](https://docs.github.com/en/copilot/reference/copilot-cli-reference/acp-server)
- [Copilot local provider configuration](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-llm-models)
- [Codex app-server protocol](https://developers.openai.com/codex/app-server/)
