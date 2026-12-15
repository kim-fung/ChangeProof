# Disk and history benchmark

On the [paged-history build](#paged-history-build), the first 50 summaries
returned **17,496 bytes** in **236.8 ms** (median), while the default list
returned **10,440,068 bytes** in **515.0 ms** for all 1,000 full receipts.
These are different requests against the same synthetic store, not a speedup
for equivalent work. These local observations are not CI thresholds.

## Reproduce

Use a trusted Release CLI, Python 3 with SQLite, and Git. From the repository
root with dependencies already restored:

```powershell
dotnet build .\src\ChangeProof.Cli\ChangeProof.Cli.csproj -c Release --no-restore --no-incremental -m:1 --disable-build-servers
if ($LASTEXITCODE) { throw "Release build failed" }
$cli = '.\src\ChangeProof.Cli\bin\Release\net10.0\changeproof.dll'
python -B .\eng\acceptance\performance.py --cli $cli --summary
if ($LASTEXITCODE) { throw "Benchmark failed" }
```

The Python `--summary` switch adds **two separate pages** (`--limit 50`, then
`--cursor`) for both list and search. The harness checks all six summary fields,
ordered IDs and cursor continuation, including the terminal 33-match page.
Omit `--summary` to measure a pre-paging CLI. The baseline CLI ignores these
flags and returns full receipts; the harness rejects that response rather than
reporting a page time.

The [benchmark](../eng/acceptance/performance.py) uses the [smoke fixture](../eng/acceptance/smoke.py)
and its trusted Python worker. Observation-only is **not containment**. All
workspaces, stores, exports, home and Git setup are temporary. No agent, model,
network request or existing session store is needed. Keep raw receipts local;
the script prints file digests, counts, timings and sizes, not receipt contents.

## Paged-history build

Clean measurement revision `90aa2a3cccb677a5d64ce2aea072e3f606f276e1`,
Windows 11 build 26200 ARM64, .NET SDK 11.0.101 / runtime 10.0.16,
Python 3.13.17, Git 2.56.1.windows.1. The Release build and `--summary`
invocation above produced these SHA-256 values:

| Measured file | SHA-256 |
| --- | --- |
| CLI `changeproof.dll` | `4bb62a24c5e5166deebede74db92b44fffe4729674480232f6f35c70266af263` |
| Core `ChangeProof.Core.dll` | `044e7295ed22922fdda9af317e552fa7fe05232775fc8bfb126af1b9539257b8` |
| Benchmark `performance.py` | `c838b5cc79d4b1d9ae81044879f71985f73d5e8bbc4edfc5b5cbbf09105ef9db` |
| Imported harness `smoke.py` | `1bc42815539d6ce64383defed9c7c8010b04ab7cbd44859e0b5134d789cdab21` |

| Fresh CLI process | Median ms | Median output bytes |
| --- | ---: | ---: |
| History: list all 1,000 full receipts | 515.0 | 10,440,068 |
| History: list page 1, 50 summaries | 236.8 | 17,496 |
| History: list page 2, 50 summaries | 243.6 | 17,496 |
| History: search all 83 full matches | 292.4 | 866,608 |
| History: search page 1, 50 summaries | 255.1 | 17,496 |
| History: search page 2, last 33 summaries | 243.6 | 11,531 |
| History: inspect original by ID | 277.1 | 9,967 |
| Disk: run and persist | 6,442.0 | 1,506,918 |
| Disk: inspect by ID | 642.9 | 1,506,918 |
| Disk: export JSON | 644.9 | 1,506,916 |
| Disk: export Markdown | 643.9 | 715,273 |

SQLite occupied 10,358,784 bytes for history and a median 3,031,040 bytes
per disk run. The full-list check covered all 1,000 receipts; the paged list
covered only the first 100 summaries. Search matched the same 83 receipts in
both modes. The last search page had a null cursor. Page timings include a
new process per page, not scrolling or opening receipts in the desktop app.
Literal searches can still scan full receipt text. Differences between the
two builds' disk timings cannot be attributed to any one change: these were
separate runs with no control for machine load or cache state.

## Pre-paging baseline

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

## Method and limits

Both measurements used three sequential samples per operation, with no
discarded warm-up or cache flush.
Wall time includes startup through exit and stdout collection. Bytes are stdout
including its newline, or the new file for exports. Setup, fixture resets, Python
validation and cleanup are outside the timers. Measured commands have a 60 s
timeout and a 16 MiB stdout cap; oversized exports also fail validation.

**Disk.** The same Git workspace starts each sample with two unstaged edits
and 2,045 unchanged filler files (26,649 total input bytes). The worker
preserves one draft, appends to the other, creates a file and deletes another.
`run` includes both scans and Git reads, the worker, review, SQLite checkpoints
and receipt serialization. Each store starts empty (median final database
3,031,040 bytes on both builds). Checks cover every snapshot hash and Git path status, final
disk bytes, changes and evidence IDs, stored/reopened JSON equality and Markdown
evidence. This is not a separate Git, scanner or SQLite timing.

**History.** One verified three-file observation plus 999 direct SQLite copies
with distinct IDs and synthetic tasks populated a separate database
(10,317,824 bytes on the baseline). All timestamps tie, deliberately exercising ID ordering. Every 12th
copy matches the search. Full list and search must return the exact ordered
receipts. This measures reads, not 1,000 launches, a mix of receipt sizes or
typical session chronology. Summary paging was **not measured** on the baseline.
