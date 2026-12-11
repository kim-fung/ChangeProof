# Review, receipt integrity, and selective acceptance

`src/ChangeProof.Review` targets .NET 10 LTS and references `ChangeProof.Core`. The deterministic review does not run code from a workspace, evaluate build files, use a model, install packages, or need a network connection.

## What changed, and what can be verified?

Pass `ReceiptReview.Analyze` as the `reviewer` argument to `SessionService`. It runs **before** the engine removes snapshot text. Findings keep the corresponding `FileChange.Id`; the UI can display them from a stored receipt without reopening the workspace. Calling `Analyze` later on a redacted receipt cannot reconstruct the inventories. `DependencyReview.Compare(receipt)` returns structured declared-package deltas separately from limitations.

Both sides must agree with the scanner's path, change kind, byte length, and SHA-256 evidence. Parsing uses only complete UTF-8 snapshot text (including a supported UTF-8 BOM), never a rendered diff or the current contents of a file at the receipt's path. Paths with incomplete coverage, duplicate/case-ambiguous entries, inferred renames, missing text, or inconsistent hashes are not treated as an empty manifest. Format-specific ambiguities skip that manifest rather than reporting false removals. The scanner's file-size/text-budget exclusions also apply.

| Ecosystem | Compared declarations | Boundaries |
|---|---|---|
| npm | String specs in `package.json`: `dependencies`, `devDependencies`, `optionalDependencies`, `peerDependencies`, including scoped names | Each section is its own scope; moving a package between scopes is a removal and addition. No workspace resolution, overrides, or transitive graph. |
| Python | `requirements.txt`, `requirements-*.txt`, and PEP 621 `pyproject.toml` `[project].dependencies` and optional dependency groups. Simple names and comma-separated version comparisons; names normalized case-insensitively with `-`, `_`, `.` runs treated equally. | No recursive includes, pip options/hashes, extras, markers, direct references, dynamic dependencies, Poetry-specific or build-system dependencies. The inventory is not a resolved environment. |
| NuGet | Literal `PackageReference Include` in `.csproj`, `.fsproj`, `.vbproj`; literal `PackageVersion Include` in `Directory.Packages.props`. Reads `Version` attribute or element. | An omitted project version is unspecified/centrally managed, not resolved. No MSBuild execution, property evaluation, conditional/Update/Remove references, `VersionOverride`, imported projects, or `packages.config`. Non-version metadata is not compared. |
| Cargo | `Cargo.toml`: `dependencies`, `dev-dependencies`, `build-dependencies`, `workspace.dependencies`. Version strings or tables with version, dependency alias, features, optional/default-features, path/git/branch/tag/rev/registry, or workspace reference. | Tomlyn parses TOML, not Cargo resolution. Table options are compared even if version display stays the same. Target-specific declarations are not evaluated. Patch/replace sections and transitives are outside the comparison. |

These are **manifest declarations**, not proof of installation. A changed lockfile is also not a successful install. Source references are compared locally; URLs/paths are not reproduced as version strings. Even a collector-observed zero root-process exit is not a package inventory, successful child command, or proof of task completion. The current backends supply no independent successful-install event, so `PackageInstalled` is always *insufficient evidence*.

`ReceiptReview.Suggest(receipt, expectedPaths)` accepts literal user-specified relative file paths. `Analyze` also considers single-backtick path hints in `Launch.Task`. Expected, missing, and additional paths are prompts for human review, never verified intent, guilt by omission, permission to write, or a verdict that the task is done. A task may contain prose/backticks that are not in fact file names.

`ReceiptReview.VerifyClaim(receipt, new ReviewClaim(kind, subject))` returns `Verdict`, `Detail`, and `EvidenceIds`. Claims and evidence are deliberately separate:

| Claim | Possible result |
|---|---|
| `FileChanged` / `FileUnchanged` with literal relative path | Supported or contradicted by consistent before/after hashes and the corresponding change; unchanged content cites `snapshot:baseline:<path>` and `snapshot:final:<path>`. Ambiguous or unobserved paths are insufficient. Net bytes are not authorship, metadata, or a record of every transient write. |
| `RootCommandSucceeded` (no subject) | A known collector's single, ordered `process.started` and `process.exited` pair for the same positive PID, with a consistent exit code, supports zero or contradicts success for nonzero. A string naming a specific command is **not** bound by those records. |
| `PackageInstalled` | Insufficient; no independent install collector. |
| `Other` | Not independently verifiable. In particular, agent output, model assertions, instructions in files, and human intent are not evidence of their own truth. |

## Hash chains and optional receipt signatures

Seal the **final, redacted receipt actually retained or exported**. Redaction, editing a finding, or changing event order after sealing changes the evidence. `ReceiptIntegrity.Seal(receipt)` emits `IntegritySeal`; pass an `ECDsa` named P-256 private key to sign. No key is created, stored, or exported by this library. Store a checkpoint, seal, or trusted public key somewhere the workload cannot rewrite.

```csharp
// Streams for verify-file must contain the exported receipt and its separate seal.
IntegrityResult result = ReceiptIntegrity.Verify(receiptJson, sealJson, trustedPublicKey);
if (!result.Valid) throw new InvalidDataException(result.Detail);
```

`ReadReceipt(Stream)` and `ReadSeal(Stream)` are strict readers. They reject unknown properties, duplicates, omitted serialized fields and other lossy deserialization, including inside nested objects. Input must match this export schema; this is not a permissive reader for future/earlier field sets. JSON whitespace and object-property order are not signed. Use these readers (or `Verify(Stream,Stream,...)`) for files, **not** a permissive `JsonSerializer.Deserialize` followed by typed verification. `Verify(SessionReceipt, IntegritySeal, ...)` covers only the supplied materialized objects, not their original JSON envelope, database pages, neighboring files, or export Markdown.

Format `changeproof-integrity-v1`: each link hashes the format/domain, receipt ID, zero-based index, predecessor (64 zeroes at genesis), and all typed event fields. The seal retains event IDs/hashes, count via its ordered links, chain head, and a digest over the **entire typed receipt**. The domain-separated encoding is UTF-8 compact JSON `[format,domain,[fields...]]` using `ReceiptJson` field names/enum encodings, sorting object property names ordinally and preserving array order and JSON types. Digests are lowercase SHA-256 hex (scanner file digests are uppercase hex). A signature covers the receipt ID, receipt digest, event count, and head using ECDSA P-256/SHA-256; it is base64 of the 64-byte IEEE P1363 signature. A signed seal needs a separately trusted verifying key; supplying a trusted key rejects unsigned/downgraded seals.

**Integrity is not completeness.** The integrated seal starts at **seal creation**, which may be after capture or session finalization. It can detect mutations relative to that seal, not a pre-seal forgery, a collector that missed something, or truncation before sealing. An unsigned receipt and seal that an attacker can both replace can be recomputed together. Even a valid trusted signature only authenticates what the signer sealed. `ChainEvent` is also available for an append-time collector; it does not mean the current CLI checkpoints during capture.

## Selective file acceptance and rollback

Use one expressly chosen isolated working copy for the session and a **different, disjoint** target directory. The explicit isolated root must agree with the recorded launch path and both snapshots' `RootPathHash` when present. A redacted home path is accepted only with both matching fingerprints; `~` is never expanded or guessed. Legacy receipts without fingerprints need a matching unredacted absolute path. A path hash binds a supplied location, not a secret, volume, or signature. Creating a copy or attesting its isolation is the caller's responsibility. The library never derives a write target from a receipt, manifest, or agent instruction.

```csharp
WorkspacePreview preview = WorkspaceAcceptance.Preview(receipt, isolatedRoot, targetRoot, candidatePaths);
// Show Items (including CanApply, Detail, hashes, EvidenceId linking the receipt diff).
// Ask the user which exact paths to accept; do not preselect or accept by default.
WorkspaceApplyResult accepted = WorkspaceAcceptance.Apply(preview, userSelectedPaths);
// Inspect every outcome; keep this result only for the lifetime of the review.
IReadOnlyList<WorkspaceOutcome> undone = WorkspaceAcceptance.Rollback(accepted, userSelectedUndoPaths);
```

- Preview does not modify either tree. It compares isolated bytes to the recorded final state and target bytes/absence to the baseline. The user must select 1–16 distinct literal paths explicitly. An unreviewed path, duplicate selection, empty selection, or selection containing a preview-only item causes no write. A preview is single-use.
- Apply reopens the two locations, checks parent identities, file IDs, timestamps, attributes, and SHA-256, then reads the proposed bytes only from the verified isolated file. An existing destination is checked and written through the **same exclusive handle**. A new file uses create-new/no-overwrite. Replaced files with identical bytes are not interchangeable. Rollback rechecks the exact accepted state through an exclusive handle and refuses newer, missing, or replaced targets.
- Guarded writes support only regular-file **creations and modifications** up to 4 MiB each under existing directories on fixed local NTFS. A modification restores original bytes in place; an accepted creation can be removed by its verified handle. Original deletions, inferred renames, directory creation/moves, or reconstructing ACLs, timestamps, links, or arbitrary filesystem metadata are not supported. They are not silently approximated by delete-and-copy.
- Drive ancestors are pinned and checked. Each component is opened relative to its actual parent handle with no-reparse semantics. Device/UNC paths, drive roots, aliases, traversal, reserved names, repository metadata paths, reparse links/junctions, case-sensitive directories, hardlinked files, alternate data streams, special/read-only attributes, and inaccessible/ambiguous states are refused. There is no less-safe path-based fallback.
- Operations are **per-file**, not transactional across the selection or crash-safe backups. A conflict found during application can coexist with successful outcomes for other chosen files. Check each outcome. Normal write failures attempt to restore the prior bytes on the same handle; a failed recovery is reported for inspection. Use on quiescent workspaces, not live builds or machines with hostile privileged writers.
- Undo bytes and identity tickets are process-local, not serialized to a receipt or included in public result JSON. A later CLI process cannot recover them. Do not retry by inverting a diff or copying from a stale path. For a required verification policy, verify the held seal/trusted signature first; applying is a separate **user** decision and not an attestation of the receipt's origin.

Run the component tests with `dotnet test tests\ChangeProof.Review.Tests\ChangeProof.Review.Tests.csproj -c Release`. The Windows write tests use only newly created disposable fixture trees and cover selected/unselected files, stale source/target, same-content replacement, incomplete/tampered evidence, rollback conflicts, junctions, hardlinks, and named streams. Non-Windows hosts can run the read-only review/integrity tests; they do not get a weaker write implementation.
