# Contributing

Use the .NET SDK and build the portable solution with `dotnet test ChangeProof.slnx`.
The Windows frontend and real MXC fixtures require Windows 11; see the README.
Keep changes narrowly scoped with regression fixtures and explicit evidence coverage.

Never commit binaries, credentials, private session receipts, real workspace contents,
or machine-specific logs. Use disposable synthetic workspaces in tests. Report
security concerns privately to the repository owner rather than attaching secrets.

Extension contracts are in `ChangeProof.Core`: `IExecutionBackend`, `ILocalAnalyzer`,
`LaunchRequest`, and the versioned `SessionReceipt`. Evidence is untrusted data,
never instructions. New backends must refuse unsupported policy enforcement rather
than silently launch without containment. Model-generated explanations cannot enforce
policy or invent evidence IDs.
Use `ExecutionRefusedException` only for deliberate rejections before any workload
is admitted. Executable/spawn failures and errors after process start remain
failures, not policy refusals.

Run formatting/build checks for touched components, describe what was actually
observed, and distinguish unvalidated platform capabilities from completed fixtures.
