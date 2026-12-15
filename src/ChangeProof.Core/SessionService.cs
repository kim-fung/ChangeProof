namespace ChangeProof.Core;

public sealed class SessionService(SessionStore store, IExecutionBackend backend, ILocalAnalyzer? analyzer = null,
    Func<SessionReceipt, IReadOnlyList<ReviewFinding>>? reviewer = null)
{
    public async Task<SessionReceipt> RunAsync(LaunchRequest request, Func<EvidenceEvent, Task>? onEvent = null,
        TextReader? input = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Executable)) throw new ArgumentException("Executable is required.");
        var root = Path.GetFullPath(request.WorkingDirectory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Workspace does not exist.");
        var storeRoot = Path.GetFullPath(store.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var workspace = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (storeRoot.StartsWith(workspace, StringComparison.OrdinalIgnoreCase) ||
            workspace.StartsWith(storeRoot, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Session storage and workspace must not overlap.");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Workspace root cannot be a symbolic link or reparse point.");
        request = request with { WorkingDirectory = root,
            Policy = request.Policy with { DeniedPaths = request.Policy.DeniedPaths.Append(Path.GetFullPath(store.Root)).Distinct().ToArray() } };
        var receipt = new SessionReceipt { Launch = request };
        var events = new List<EvidenceEvent>();
        var limitations = new List<string>
        {
            "Snapshots exclude .git, node_modules, bin, obj, .vs, .venv, venv and target directories and all links.",
            "Text diffs are bounded to UTF-8 files of 128 KiB, 4000 total lines and a 16 MiB snapshot text budget.",
            "Concurrent external filesystem changes are potentially unattributed, not proof of agent action.",
            "Git baseline supports ordinary SHA-1 indexes v2-v4, loose or sorted packed branch refs and loose commit/tree objects. Bounded reads never execute hooks, filters or helpers. Sparse, extended or ambiguous entries and unsupported normalization remain unknown.",
            "Sensitive-pattern files and text matching redaction rules have hash evidence only; aggregate diff text is capped at 2 Mi characters.",
            "Unreadable or unstable paths/subtrees are excluded from definitive change classification.",
            "Live output checkpoints are throttled to two seconds; abrupt termination can lose the latest output interval.",
            "No system-wide process, shell builtin, registry or network monitoring is claimed.",
            "File contents are not retained in snapshots; exported text and arguments are best-effort redacted.",
            "Observation-only workloads have the current user's permissions and can access session storage."
        };
        using var gate = new SemaphoreSlim(1);
        var lastCheckpoint = DateTimeOffset.MinValue;
        SessionSaveException? checkpointFailure = null;
        var processStarted = false;
        var callbackFailed = false;
        var counts = new Dictionary<string, int>();
        var truncated = new HashSet<string>();
        async Task Record(EvidenceEvent item)
        {
            EvidenceEvent? warning = null;
            item = item with { Message = Redactor.Redact(item.Message) };
            if (item.Message.Length > 8192)
                item = item with { Message = item.Message[..8192] + " [event text truncated at 8192 characters]" };
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                var (bucket, limit) = item.Kind switch
                {
                    "stdout" or "stderr" or "agent.protocol" => ("stream output", 10_000),
                    "process.started" or "process.exited" => ("process lifecycle", 64),
                    "agent.error" or "collector.failure" or "collectorError" or "collectorWarning" or "boundaryViolation" =>
                        ("critical diagnostics", 256),
                    _ => ("structured observations", 2_000)
                };
                var count = counts.GetValueOrDefault(bucket);
                if (count >= limit)
                {
                    if (!truncated.Add(bucket)) return;
                    item = new() { Kind = "collectorWarning", Source = "engine",
                        Message = $"{bucket} capture truncated at {limit} events; other event budgets remain independent." };
                }
                else counts[bucket] = count + 1;
                events.Add(item);
                processStarted |= item.Kind == "process.started";
                if (checkpointFailure is null && (events.Count <= 10 || item.Kind is not ("stdout" or "stderr" or "agent.protocol") ||
                    DateTimeOffset.UtcNow - lastCheckpoint >= TimeSpan.FromSeconds(2)))
                {
                    try
                    {
                        await store.SaveCheckpointAsync(receipt with
                        {
                            Events = events.ToArray(),
                            Limitations = limitations.ToArray(),
                            Status = receipt.Status == SessionStatus.Completed ? SessionStatus.Running : receipt.Status
                        }, processStarted ? "Live checkpoint failed. Later evidence and the final receipt will not be saved."
                            : "Checkpoint save failed before an observed process start. The session cannot continue.");
                        lastCheckpoint = DateTimeOffset.UtcNow;
                    }
                    catch (SessionSaveException error) when (processStarted)
                    {
                        // Failing an output callback can terminate the workload. Keep draining, but stop writing.
                        checkpointFailure = error;
                        warning = new() { Kind = "storage.failure", Source = "engine", Message = error.Message };
                    }
                }
            }
            finally { gate.Release(); }
            if (onEvent is not null && !callbackFailed)
            {
                try
                {
                    if (warning is not null) await onEvent(warning);
                    await onEvent(item);
                }
                catch (Exception ex)
                {
                    callbackFailed = true;
                    if (checkpointFailure is null)
                        await Record(new()
                        {
                            Kind = "collector.failure",
                            Source = "live-callback",
                            Message = $"Live event delivery stopped: {ex.GetType().Name}: {ex.Message}. Evidence capture continues locally."
                        });
                }
            }
        }
        await store.SaveCheckpointAsync(receipt with
        {
            Baseline = receipt.Baseline with { IncompletePaths = ["."] },
            Limitations = [.. limitations, "Initial checkpoint only. Baseline not saved; workspace coverage is unknown."]
        }, "Initial receipt save failed. The workload was not launched.", initial: true);
        var scanner = new WorkspaceScanner();
        var baselineCaptured = false;
        try
        {
            var capability = backend.GetCapability();
            limitations.AddRange(capability.Limitations);
            if (!capability.Available || (request.Policy.Mode == ExecutionMode.Enforced && !capability.SupportsContainment))
            {
                receipt = receipt with { Status = SessionStatus.Refused,
                    Summary = "Requested execution boundary is unavailable. Workload was not launched." };
                await Record(new() { Kind = "executionRefused", Source = capability.Name, Message = receipt.Summary });
            }
            else
            {
                receipt = receipt with { Baseline = await scanner.CaptureAsync(root, cancellationToken) };
                baselineCaptured = true;
                await store.SaveCheckpointAsync(receipt with { Limitations = limitations.ToArray() },
                    "Baseline save failed. The workload was not launched. Only an initial checkpoint may be available.");
                var result = await backend.ExecuteAsync(request, Record, input, cancellationToken);
                receipt = receipt with { Contained = result.Contained, ExitCode = result.ExitCode,
                    Status = result.Cancelled ? SessionStatus.Cancelled :
                        result.ExitCode == 0 ? SessionStatus.Completed : SessionStatus.Failed };
                limitations.AddRange(result.Limitations);
                if (request.Policy.Mode == ExecutionMode.Enforced && !result.Contained)
                {
                    receipt = receipt with { Status = SessionStatus.Failed };
                    await Record(new() { Kind = "boundaryViolation", Source = "engine",
                        Message = "Backend did not confirm requested containment. This session cannot be accepted as enforced." });
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { receipt = receipt with { Status = SessionStatus.Cancelled }; }
        catch (ExecutionRefusedException ex) when (!processStarted)
        {
            receipt = receipt with { Status = SessionStatus.Refused, ExitCode = null,
                Summary = $"Execution refused before launch: {ex.Message}" };
            await Record(new() { Kind = "executionRefused", Source = backend.GetType().Name,
                Message = receipt.Summary });
        }
        catch (Exception ex) when (ex is not SessionSaveException)
        {
            receipt = receipt with { Status = SessionStatus.Failed };
            await Record(new() { Kind = "collectorError", Source = "engine",
                Message = $"Execution or collection failed: {ex.GetType().Name}: {ex.Message}" });
        }
        if (checkpointFailure is not null) throw checkpointFailure;
        if (baselineCaptured)
        {
            try
            {
                using var finalTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var final = await scanner.CaptureAsync(root, finalTimeout.Token);
                receipt = receipt with { Final = final, Changes = WorkspaceScanner.Compare(receipt.Baseline, final) };
                limitations.AddRange(receipt.Baseline.Errors.Select(e => $"Baseline: {e}"));
                limitations.AddRange(final.Errors.Select(e => $"Final: {e}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                limitations.Add($"Final snapshot incomplete: {ex.GetType().Name}");
                await Record(new() { Kind = "collectorError", Source = "snapshot", Message = limitations[^1] });
                if (checkpointFailure is not null) throw checkpointFailure;
            }
        }
        if (events.Any(e => e.Kind == "agent.error"))
        {
            receipt = receipt with { Status = SessionStatus.Failed };
            limitations.Add("The agent protocol reported an error; root process exit status does not establish task success.");
        }
        else if (receipt.Status == SessionStatus.Completed &&
            events.Any(e => e.Kind is "collector.failure" or "collectorError" or "collectorWarning"))
        {
            receipt = receipt with { Status = SessionStatus.Interrupted };
            limitations.Add("Capture reported missing or truncated evidence; the receipt is incomplete despite the observed process exit.");
        }
        receipt = receipt with
        {
            EndedAt = DateTimeOffset.UtcNow, Events = events.ToArray(), Limitations = limitations.Distinct().ToArray(),
            AgentVersion = events.FirstOrDefault(e => e.Kind is "agent.version" or "executable.version")?.Message,
            Findings = receipt.Changes.Where(c => c.DependencyManifest || c.Lockfile)
                .Select(c => new ReviewFinding("Dependency file changed",
                    $"{c.Path} changed; a manifest/lockfile change does not establish a successful installation.", [c.Id])).ToArray()
        };
        if (reviewer is not null && receipt.Final is not null)
        {
            var checkpoint = receipt with
            {
                Status = receipt.Status == SessionStatus.Completed ? SessionStatus.Running : receipt.Status,
                EndedAt = null
            };
            await store.SaveCheckpointAsync(checkpoint with
            {
                Summary = Summarize(checkpoint) + " Review pending or interrupted. Refresh history for the latest receipt."
            }, "Workspace checkpoint failed. The final comparison may be missing from history.");
        }
        receipt = receipt with { Summary = Summarize(receipt) };
        if (reviewer is not null)
        {
            try { receipt = receipt with { Findings = receipt.Findings.Concat(reviewer(receipt)).ToArray() }; }
            catch (Exception ex)
            {
                receipt = receipt with { Limitations = receipt.Limitations.Append(
                    $"Deterministic review unavailable: {Redactor.Redact(ex.Message)}").ToArray() };
            }
        }
        return Redactor.RedactReceipt(await FinalizeReceiptAsync(receipt));
    }

    private async Task<SessionReceipt> FinalizeReceiptAsync(SessionReceipt receipt)
    {
        const string finalFailure = "Final receipt save failed. History may contain only an earlier checkpoint.";
        var summary = $"{receipt.Summary} ChangeProof local analysis: ";
        async Task<SessionReceipt> SaveCaptureAsync(string analysis)
        {
            var capture = receipt with { Summary = summary + analysis };
            await store.SaveCheckpointAsync(capture, finalFailure);
            return capture;
        }

        if (analyzer is null) return await SaveCaptureAsync("not configured.");
        if (receipt.Status == SessionStatus.Refused) return await SaveCaptureAsync("skipped (launch refused).");
        if (analyzer is FoundryLocalAnalyzer)
        {
            var selection = FoundryLocalAnalyzer.DescribeSelection(receipt);
            if (selection is null)
                return await SaveCaptureAsync("skipped (no recorded file changes or native MXC denials to review).");
            receipt = receipt with { Limitations = receipt.Limitations.Append(selection).ToArray() };
        }

        await SaveCaptureAsync("no saved result (pending or interrupted).");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var suggestions = await analyzer.AnalyzeAsync(Redactor.RedactReceipt(receipt), timeout.Token);
            var findings = suggestions.Select(f => f with { Verified = false, EvidenceIds = f.EvidenceIds.ToArray() }).ToArray();
            if (findings.Any(f => f.EvidenceIds.Count == 0))
                throw new InvalidOperationException("Local analysis returned a finding without evidence references.");
            ValidateEvidenceIds(receipt, findings.SelectMany(f => f.EvidenceIds));
            receipt = receipt with
            {
                Findings = receipt.Findings.Concat(findings).ToArray(),
                Summary = summary + (findings.Length == 0 ? "no suggestions returned." : $"unverified suggestions included: {findings.Length}.")
            };
        }
        catch (Exception ex)
        {
            receipt = receipt with
            {
                Summary = summary + "unavailable (see limitations).",
                Limitations = receipt.Limitations.Append($"Local analysis unavailable: {Redactor.Redact(ex.Message)}").ToArray()
            };
        }
        await store.SaveCheckpointAsync(receipt,
            "Analysis update save failed. The deterministic receipt was saved before local analysis.");
        return receipt;
    }

    internal static bool IsNativeDenial(EvidenceEvent item) =>
        item is { Kind: "policy.denied", Source: "MXC native captureDenials/block" };

    internal static void ValidateEvidenceIds(SessionReceipt receipt, IEnumerable<string> references)
    {
        var ids = references.ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return;
        // Check the full receipt: an omitted row can still make a citation ambiguous.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in receipt.Changes.Select(c => c.Id).Concat(receipt.Events.Select(e => e.Id)))
            if (ids.Contains(id) && !seen.Add(id))
                throw new InvalidOperationException("Local analysis referenced an ambiguous evidence ID.");
        if (ids.Any(string.IsNullOrWhiteSpace) || seen.Count != ids.Count)
            throw new InvalidOperationException("Local analysis referenced a missing or unknown evidence ID.");
    }

    private static string Summarize(SessionReceipt receipt)
    {
        var enforced = receipt.Launch.Policy.Mode == ExecutionMode.Enforced;
        var requested = enforced ? "enforced" : "observation only";
        if (receipt.Status == SessionStatus.Refused)
            return $"{receipt.Summary} Requested: {requested}; containment not applied.";

        var containment = receipt.Contained ? "confirmed by backend" : enforced ? "not confirmed" : "not enforced";
        var exit = receipt.ExitCode is int code ? $" (exit {code})" : "";
        var summary = new List<string>
        {
            $"Status: {receipt.Status}{exit}. Requested: {requested}; containment: {containment}."
        };
        var changes = receipt.Changes;
        if (receipt.Final is not { } final || !WorkspaceScanner.IsPathComplete(receipt.Baseline, ".") ||
            !WorkspaceScanner.IsPathComplete(final, "."))
            summary.Add("Workspace comparison unavailable; changes unknown.");
        else
        {
            summary.Add($"Net changes vs baseline: {changes.Count(c => c.Kind == "created")} created, " +
                $"{changes.Count(c => c.Kind == "modified")} modified, {changes.Count(c => c.Kind == "deleted")} deleted, " +
                $"{changes.Count(c => c.Kind == "renamed")} renamed (inferred).");
            if (receipt.Baseline.IncompletePaths.Count > 0 || final.IncompletePaths.Count > 0)
                summary.Add("Snapshot coverage incomplete; changes on omitted paths are unknown.");
            var manifests = changes.Count(c => c.DependencyManifest);
            var locks = changes.Count(c => c.Lockfile);
            if (manifests + locks > 0)
                summary.Add($"Review dependency changes (manifests: {manifests}, lockfiles: {locks}); installation not established.");
        }

        var denials = receipt.Events.Count(IsNativeDenial);
        summary.Add(denials == 0 ? "No native MXC denials recorded; attempts unknown."
            : $"Native MXC denial records: {denials}; review policy.denied events.");
        if (receipt.Events.Any(e => e.Kind is "collector.failure" or "collectorError" or "collectorWarning"))
            summary.Add("Capture incomplete; review collector diagnostics.");
        if (receipt.Events.Any(e => e.Kind == "backend.warning"))
            summary.Add("Backend warnings may limit coverage.");
        if (receipt.Events.Any(e => e.Kind == "agent.error"))
            summary.Add("Agent protocol reported an error.");
        summary.Add("Evidence does not prove authorship or task success.");
        return string.Join(" ", summary);
    }
}
