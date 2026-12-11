# Windows execution

`ChangeProof.Execution.Windows` targets .NET 8 and embeds the public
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

## Official references

- [MXC public SDK overview](https://github.com/microsoft/mxc)
- [.NET V1 operations](https://github.com/microsoft/mxc/blob/main/docs/api-reference/dotnet/v1/api.md)
- [.NET V1 types](https://github.com/microsoft/mxc/blob/main/docs/api-reference/dotnet/v1/types.md)
- [ProcessContainer OS support](https://github.com/microsoft/mxc/blob/main/docs/backends/process-container/os-version-support.md)
- [Learning mode and denial report format](https://github.com/microsoft/mxc/blob/main/docs/learning-mode.md)
- [MXC telemetry](https://github.com/microsoft/mxc/blob/main/docs/telemetry.md)
