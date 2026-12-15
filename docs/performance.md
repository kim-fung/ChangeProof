# Disk and history benchmark

On the Windows ARM64 host below, a 2,048-file observation-only run took
**12.56 s** (median). Listing 1,000 small receipts returned **10.44 MB**;
inspecting one returned **9.97 kB**. These are local end-to-end observations,
not CI thresholds or a breakdown of where the engine spends its time.

## Reproduce

Use a trusted Release CLI, Python 3 with SQLite, and Git. From the repository
root with dependencies already restored:

```powershell
dotnet build .\src\ChangeProof.Cli\ChangeProof.Cli.csproj -c Release --no-restore -m:1 --disable-build-servers
if ($LASTEXITCODE) { throw "Release build failed" }
$cli = '.\src\ChangeProof.Cli\bin\Release\net10.0\changeproof.dll'
python -B .\eng\acceptance\performance.py --cli $cli
if ($LASTEXITCODE) { throw "Benchmark failed" }
```

On a build that implements `sessions list --summary`, append `--summary` to
the Python command. This also times **two separate pages** (`--limit 50`, then
`--cursor`) for both list and search. The harness checks all six summary fields,
ordered IDs and cursor continuation, including the terminal 33-match page.
The baseline CLI ignores these flags and returns full receipts; the harness
rejects that response rather than reporting a page time.

The [benchmark](../eng/acceptance/performance.py) uses the [smoke fixture](../eng/acceptance/smoke.py)
and its trusted Python worker. Observation-only is **not containment**. All
workspaces, stores, exports, home and Git setup are temporary. No agent, model,
network request or existing session store is needed. Keep raw receipts local;
the script prints file digests, counts, timings and sizes, not receipt contents.

## Baseline

Clean product build at `4573a41a49e041381a4d610b01953ce004fbb6e3`, Windows 11
build 26200 ARM64, .NET SDK 11.0.101 / runtime 10.0.16, Python 3.13.17,
Git 2.56.1.windows.1. Packages came from the local cache. Benchmark Git blob
`5e1fa87bee4ed06ce53c678e0eb325008fc6f78e`; CLI DLL SHA-256
`302424df3da85727cfc3049023dab0f6c4665e2a07cc48f44497531064e88f9e`.

| Fresh CLI process | Median ms | Median output bytes |
| --- | ---: | ---: |
| Disk: run and persist | 12,564.5 | 1,506,916 |
| Disk: inspect by ID | 644.3 | 1,506,916 |
| Disk: export JSON | 648.7 | 1,506,914 |
| Disk: export Markdown | 643.5 | 715,261 |
| History: list all 1,000 | 593.4 | 10,439,068 |
| History: search 83 matches | 311.4 | 866,525 |
| History: inspect original by ID | 314.3 | 9,966 |

Three sequential samples per operation, no discarded warm-up or cache flush.
Wall time includes startup through exit and stdout collection. Bytes are stdout
including its newline, or the new file for exports. Setup, fixture resets, Python
validation and cleanup are outside the timers. Measured commands have a 60 s
timeout and a 16 MiB stdout cap; oversized exports also fail validation.

**Disk.** The same Git workspace starts each sample with two unstaged edits
and 2,045 unchanged filler files (26,649 total input bytes). The worker
preserves one draft, appends to the other, creates a file and deletes another.
`run` includes both scans and Git reads, the worker, review, SQLite checkpoints
and receipt serialization. Each store starts empty (median final database
3,031,040 bytes). Checks cover every snapshot hash and Git path status, final
disk bytes, changes and evidence IDs, stored/reopened JSON equality and Markdown
evidence. This is not a separate Git, scanner or SQLite timing.

**History.** One verified three-file observation plus 999 direct SQLite copies
with distinct IDs and synthetic tasks populated a separate 10,317,824-byte
database. All timestamps tie, deliberately exercising ID ordering. Every 12th
copy matches the search. Full list and search must return the exact ordered
receipts. This measures reads, not 1,000 launches, a mix of receipt sizes or
typical session chronology. Summary paging was **not measured** on this revision.
