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

Run `changeproof doctor` before planning a disposable Windows guest test.
It adds these fields to the existing JSON (`observation`, `mxc`, `localAnalysis`
and `storage`). A successful diagnostic command is **not** guest approval, a
probe of a specific launch request, or evidence that containment or denial
collection worked. No workload is launched or setting changed.

| Field | Interpretation |
| --- | --- |
| `host` | `isWindows`, numeric version string `osVersion`, Windows `osBuild` (null elsewhere), `osArchitecture` and `processArchitecture`. An x64 process on ARM64 is not an x64 guest. |
| `host.windowsProduct` | `client`, `server` (including domain controllers), `unknown` if Windows product type is unreadable or unrecognized, or `notWindows`. A build number alone cannot distinguish Windows client from Server. |
| `mxcProbe.status` | `completed`, `windowsRequired`, `runtimeUnavailable`, `processContainerUnavailable` or `probeError`. Completion does not mean every prerequisite is present. |
| `mxcProbe.processContainer` | Whether the SDK listed the ProcessContainer backend. |
| `mxcProbe.baseContainerWithoutDaclAugmentation` | True only with a reported BaseContainer tier and an explicit negative DACL requirement. `baseContainer` and `needsDaclAugmentation` expose both facts separately. |
| `mxcProbe.captureDenials`, `mxcProbe.filesystemDeniedPaths` | Separate SDK advertisements for native deny-and-record and explicit path denials. Neither proves a specific operation was blocked. |
| `mxcProbe.isolatedGuiPrerequisites` | Whether all ten UI restrictions above were advertised, not permission to use the host desktop. |

For capability flags, `true` means reported, `false` means absent or not met,
and `null` means unknown or not assessed. In particular, an omitted DACL flag
is not proof that no changes are needed, even if the legacy `mxc.available`
predicate accepts the host. Treat unknown prerequisites as unverified. Use
the typed fields rather than parsing limitation text. Confirm actual behavior
with the [separate opt-in controls](release-validation.md#opt-in-real-windows-11-x64-host).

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

The expanded suite passes **35 checks** on this host, including real MXC
cancellation while awaiting stdin, explicit denied subtrees inside the
writable workspace, stdin EOF disposal, split-read secret redaction, capture
cleanup, and the original blocked-read boundary with isolated-GUI enabled.
Synthetic ACP tests separately cover initial/follow-up prompt translation,
permission rejection, protocol evidence, authentication failure and JSON-safe
redaction. They are labeled synthetic and do not stand in for a real agent.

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
