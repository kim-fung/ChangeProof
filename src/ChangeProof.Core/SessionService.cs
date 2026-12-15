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
            "Git baseline uses bounded managed index-v2/loose-object reads only; repository hooks, filters and helpers are never executed. Unsupported metadata and normalization remain unknown.",
            "Sensitive-pattern files and text matching redaction rules have hash evidence only; aggregate diff text is capped at 2 Mi characters.",
            "Unreadable or unstable paths/subtrees are excluded from definitive change classification.",
            "Live output checkpoints are throttled to two seconds; abrupt termination can lose the latest output interval.",
            "No system-wide process, shell builtin, registry or network monitoring is claimed.",
            "File contents are not retained in snapshots; exported text and arguments are best-effort redacted.",
            "Observation-only workloads have the current user's permissions and can access session storage."
        };
        using var gate = new SemaphoreSlim(1);
        var lastCheckpoint = DateTimeOffset.MinValue;
        var callbackFailed = false;
        var counts = new Dictionary<string, int>();
        var truncated = new HashSet<string>();
        async Task Record(EvidenceEvent item)
        {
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
                if (events.Count <= 10 || item.Kind is not ("stdout" or "stderr" or "agent.protocol") ||
                    DateTimeOffset.UtcNow - lastCheckpoint >= TimeSpan.FromSeconds(2))
                {
                    receipt = receipt with { Events = events.ToArray() };
                    await store.SaveAsync(receipt, CancellationToken.None);
                    lastCheckpoint = DateTimeOffset.UtcNow;
                }
            }
            finally { gate.Release(); }
            if (onEvent is not null && !callbackFailed)
            {
                try { await onEvent(item); }
                catch (Exception ex)
                {
                    callbackFailed = true;
                    await Record(new() { Kind = "collector.failure", Source = "live-callback",
                        Message = $"Live event delivery stopped: {ex.GetType().Name}: {ex.Message}. Evidence capture continues locally." });
                }
            }
        }
        await store.SaveAsync(receipt, CancellationToken.None);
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
                await store.SaveAsync(receipt, CancellationToken.None);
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
        catch (ExecutionRefusedException ex) when (!events.Any(e => e.Kind == "process.started"))
        {
            receipt = receipt with { Status = SessionStatus.Refused, ExitCode = null,
                Summary = $"Execution refused before launch: {ex.Message}" };
            await Record(new() { Kind = "executionRefused", Source = backend.GetType().Name,
                Message = receipt.Summary });
        }
        catch (Exception ex)
        {
            receipt = receipt with { Status = SessionStatus.Failed };
            await Record(new() { Kind = "collectorError", Source = "engine",
                Message = $"Execution or collection failed: {ex.GetType().Name}: {ex.Message}" });
        }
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
            Summary = receipt.Status == SessionStatus.Refused ? receipt.Summary :
                $"{receipt.Changes.Count} workspace changes observed. Status: {receipt.Status}. " +
                "Changes reflect the session interval, not proven agent attribution or successful completion of the intended task. " +
                (request.Policy.AllowLocalModel
                    ? "Local model access was requested. Review bridge usage and independent evidence separately."
                    : "No AI model was used."),
            Findings = receipt.Changes.Where(c => c.DependencyManifest || c.Lockfile)
                .Select(c => new ReviewFinding("Dependency file changed",
                    $"{c.Path} changed; a manifest/lockfile change does not establish a successful installation.", [c.Id])).ToArray()
        };
        if (reviewer is not null)
        {
            try { receipt = receipt with { Findings = receipt.Findings.Concat(reviewer(receipt)).ToArray() }; }
            catch (Exception ex)
            {
                receipt = receipt with { Limitations = receipt.Limitations.Append(
                    $"Deterministic review unavailable: {Redactor.Redact(ex.Message)}").ToArray() };
            }
        }
        if (analyzer is not null && receipt.Status != SessionStatus.Refused)
        {
            receipt = receipt with { Limitations = receipt.Limitations.Append(
                "Local AI reviews a bounded evidence subset (Foundry adapter: first 12 file changes and last 8 denial records); it is not a complete audit.").ToArray() };
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var findings = await analyzer.AnalyzeAsync(Redactor.RedactReceipt(receipt), timeout.Token);
                findings = findings.Select(f => f with { Verified = false }).ToArray();
                receipt = receipt with { Findings = receipt.Findings.Concat(findings).ToArray(),
                    Summary = receipt.Summary.Replace("No AI model was used.", "Local AI review suggestions are included; evidence remains authoritative.") };
            }
            catch (Exception ex)
            { receipt = receipt with { Limitations = receipt.Limitations.Append($"Local analysis unavailable: {Redactor.Redact(ex.Message)}").ToArray() }; }
        }
        await store.SaveAsync(receipt, CancellationToken.None);
        return Redactor.RedactReceipt(receipt);
    }
}
