using ChangeProof.Core;
using Xunit;

namespace ChangeProof.Core.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "changeproof-tests-" + Guid.NewGuid().ToString("N"));
    private string Workspace => Path.Combine(root, "workspace");
    private SessionStore Store => new(Path.Combine(root, "store"));
    public EngineTests() => Directory.CreateDirectory(Workspace);
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task DetectsEverySupportedChangeAndPreservesPreexistingState()
    {
        await File.WriteAllTextAsync(Path.Combine(Workspace, "modified.txt"), "pre-existing user content");
        await File.WriteAllTextAsync(Path.Combine(Workspace, "deleted.txt"), "deleted");
        await File.WriteAllTextAsync(Path.Combine(Workspace, "rename.txt"), "unique rename");
        var scanner = new WorkspaceScanner();
        var before = await scanner.CaptureAsync(Workspace);
        await File.WriteAllTextAsync(Path.Combine(Workspace, "modified.txt"), "agent changed");
        File.Delete(Path.Combine(Workspace, "deleted.txt"));
        File.Move(Path.Combine(Workspace, "rename.txt"), Path.Combine(Workspace, "renamed.txt"));
        await File.WriteAllTextAsync(Path.Combine(Workspace, "created.txt"), "created");
        var changes = WorkspaceScanner.Compare(before, await scanner.CaptureAsync(Workspace));
        Assert.Equal(4, changes.Count);
        Assert.Contains(changes, c => c.Kind == "created" && c.Path == "created.txt");
        Assert.Contains(changes, c => c.Kind == "deleted" && c.Path == "deleted.txt");
        Assert.Contains(changes, c => c.Kind == "renamed" && c.PreviousPath == "rename.txt");
        Assert.Contains(changes, c => c.Kind == "modified" && c.Diff!.Contains("pre-existing user content"));
        Assert.All(changes, c => Assert.Contains("cannot be attributed", c.Attribution));
    }

    [Fact]
    public async Task RequiredContainmentNeverLaunchesObservationBackend()
    {
        var backend = new FakeBackend(false);
        var result = await new SessionService(Store, backend).RunAsync(new()
            { Executable = "unused", WorkingDirectory = Workspace });
        Assert.False(backend.Started);
        Assert.Equal(SessionStatus.Refused, result.Status);
        Assert.False(result.Contained);
        Assert.Contains("Workload was not launched", result.Summary);
        Assert.Contains("containment not applied", result.Summary);
        Assert.Equal(result.Status, (await Store.GetAsync(result.Id))!.Status);
    }

    [Theory]
    [InlineData(false, SessionStatus.Refused)]
    [InlineData(true, SessionStatus.Failed)]
    public async Task ExplicitRefusalIsDistinctFromPostLaunchFailure(bool started, SessionStatus expected)
    {
        var result = await new SessionService(Store, new RefusingBackend(started), new FailingAnalyzer()).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(expected, result.Status);
        Assert.Null(result.ExitCode);
        Assert.False(result.Contained);
        Assert.Contains(result.Events, e => e.Kind == (started ? "collectorError" : "executionRefused")
            && e.Message.Contains("unsupported fixture policy"));
        Assert.Equal(started, result.Events.Any(e => e.Kind == "process.started"));
        if (!started)
        {
            Assert.Contains("Execution refused before launch: unsupported fixture policy", result.Summary);
            Assert.Contains("skipped (launch refused)", result.Summary);
            Assert.DoesNotContain(result.Limitations, l => l.Contains("Local analysis unavailable"));
        }
        Assert.Equal(expected, (await Store.GetAsync(result.Id))!.Status);
    }

    [Fact]
    public async Task PersistsEvidenceAndFinalStateWithoutModel()
    {
        await File.WriteAllTextAsync(Path.Combine(Workspace, "package.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(Workspace, "old.txt"), "move me");
        await File.WriteAllTextAsync(Path.Combine(Workspace, "remove.txt"), "remove me");
        var backend = new FakeBackend(true, async () =>
        {
            await File.WriteAllTextAsync(Path.Combine(Workspace, "package.json"), "{\"dependencies\":{\"example\":\"1\"}}");
            await File.WriteAllTextAsync(Path.Combine(Workspace, "package-lock.json"), "{}");
            File.Move(Path.Combine(Workspace, "old.txt"), Path.Combine(Workspace, "new.txt"));
            File.Delete(Path.Combine(Workspace, "remove.txt"));
        }, [
            new() { Kind = "policy.denied", Source = "MXC native captureDenials/block", Message = "Blocked read access to file: example" },
            new() { Kind = "policy.denied", Source = "agent-reported", Message = "Blocked write" },
            new() { Kind = "agent.protocol", Source = "Copilot ACP", Message = "policy.denied" }
        ]);
        var result = await new SessionService(Store, backend).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(SessionStatus.Completed, result.Status);
        Assert.Equal(4, result.Changes.Count);
        Assert.Equal(2, result.Findings.Count);
        Assert.All(result.Changes.Where(c => c.DependencyManifest || c.Lockfile),
            change => Assert.Contains(result.Findings, f => f.EvidenceIds.Contains(change.Id)));
        Assert.Contains("Requested: enforced; containment: confirmed by backend", result.Summary);
        Assert.Contains("1 created, 1 modified, 1 deleted, 1 renamed (inferred)", result.Summary);
        Assert.Contains("manifests: 1, lockfiles: 1", result.Summary);
        Assert.Contains("installation not established", result.Summary);
        Assert.Contains("Native MXC denial records: 1", result.Summary);
        Assert.Contains("does not prove authorship or task success", result.Summary);
        Assert.Contains("ChangeProof local analysis: not configured", result.Summary);
        Assert.DoesNotContain("No AI model", result.Summary);
        var restarted = new SessionStore(Path.Combine(root, "store"));
        var loaded = await restarted.GetAsync(result.Id);
        Assert.NotNull(loaded);
        Assert.Equal(result.Summary, loaded.Summary);
        Assert.Equal(4, loaded.Changes.Count);
        Assert.All(loaded.Final!.Files, f => Assert.Null(f.Text));
        Assert.Contains("schemaVersion", ReceiptExporter.ToJson(loaded));
        Assert.Contains("package.json", ReceiptExporter.ToMarkdown(loaded));
    }

    [Fact]
    public async Task ObservationOnlyDoesNotPromoteReportedDenialsOrTreatMissingEvidenceAsInactivity()
    {
        var backend = new FakeBackend(false, events: [
            new() { Kind = "policy.denied", Source = "MXC native captureDenials/block (agent-reported)", Message = "Blocked read" }
        ]);
        var result = await new SessionService(Store, backend).RunAsync(new()
        {
            Executable = "fixture", WorkingDirectory = Workspace, Policy = new() { Mode = ExecutionMode.ObservationOnly }
        });
        Assert.Contains("Requested: observation only; containment: not enforced", result.Summary);
        Assert.Contains("No native MXC denials recorded; attempts unknown", result.Summary);
        Assert.Contains("0 created, 0 modified, 0 deleted, 0 renamed", result.Summary);
    }

    [Fact]
    public async Task UnconfirmedEnforcementIsNotSummarizedAsContainedDespiteZeroExit()
    {
        var backend = new FakeBackend(true, reportedContainment: false);
        var result = await new SessionService(Store, backend).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(SessionStatus.Failed, result.Status);
        Assert.Contains("Failed (exit 0)", result.Summary);
        Assert.Contains("Requested: enforced; containment: not confirmed", result.Summary);
    }

    [Fact]
    public async Task MissingSnapshotsAreNotSummarizedAsZeroChanges()
    {
        var result = await new SessionService(Store, new FakeBackend(true)).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace }, cancellationToken: new CancellationToken(true));
        Assert.Equal(SessionStatus.Cancelled, result.Status);
        Assert.Null(result.Final);
        Assert.Contains("Workspace comparison unavailable", result.Summary);
        Assert.DoesNotContain("0 created", result.Summary);
    }

    [Fact]
    public async Task PartialSnapshotsDiscloseUnknownCoverageAlongsideObservedChanges()
    {
        var path = Path.Combine(Workspace, "locked.txt");
        await using var locked = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var backend = new FakeBackend(true, () => File.WriteAllTextAsync(Path.Combine(Workspace, "added.txt"), "new"));
        var result = await new SessionService(Store, backend).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Contains("1 created, 0 modified, 0 deleted", result.Summary);
        Assert.Contains("Snapshot coverage incomplete", result.Summary);
    }

    [Fact]
    public async Task CancellationPreservesPartialReceiptAndFinalSnapshot()
    {
        using var cts = new CancellationTokenSource();
        var backend = new FakeBackend(true, () =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var result = await new SessionService(Store, backend).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace }, cancellationToken: cts.Token);
        Assert.Equal(SessionStatus.Cancelled, result.Status);
        Assert.NotNull(result.Final);
        Assert.NotNull((await Store.GetAsync(result.Id))!.EndedAt);
    }

    [Fact]
    public async Task CollectorFailureIsExplicitAndPersisted()
    {
        var result = await new SessionService(Store, new FakeBackend(true, () => throw new IOException("fixture failure")))
            .RunAsync(new() { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(SessionStatus.Failed, result.Status);
        Assert.Contains(result.Events, e => e.Kind == "collectorError" && e.Message.Contains("fixture failure"));
    }

    [Theory]
    [InlineData("agent.error", SessionStatus.Failed)]
    [InlineData("collector.failure", SessionStatus.Interrupted)]
    public async Task SuccessfulProcessExitDoesNotHideAgentOrCaptureFailure(string kind, SessionStatus expected)
    {
        var result = await new SessionService(Store, new SemanticErrorBackend(kind)).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(expected, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains(result.Events, e => e.Kind == kind);
        Assert.Contains(kind == "agent.error" ? "Agent protocol reported an error" : "Capture incomplete", result.Summary);
        Assert.Equal(expected, (await Store.GetAsync(result.Id))!.Status);
    }

    [Fact]
    public async Task LiveCallbackFailureDoesNotPreventReceiptFinalization()
    {
        var calls = 0;
        var result = await new SessionService(Store, new FakeBackend(true)).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace }, _ =>
            {
                calls++;
                throw new InvalidOperationException("synthetic delivery error");
            });
        Assert.Equal(1, calls);
        Assert.Equal(SessionStatus.Interrupted, result.Status);
        Assert.NotNull(result.EndedAt);
        Assert.NotNull(result.Final);
        Assert.Contains(result.Events, e => e.Kind == "collector.failure" && e.Source == "live-callback");
    }

    [Fact]
    public async Task VerboseStdoutCannotConsumeDenialOrRootExitSlots()
    {
        var result = await new SessionService(Store, new VerboseBackend()).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(10_000, result.Events.Count(e => e.Kind == "stdout"));
        Assert.Contains(result.Events, e => e.Kind == "policy.denied" && e.Source == "independent-fixture");
        Assert.Contains(result.Events, e => e.Kind == "process.exited" && e.ExitCode == 0);
        Assert.Contains(result.Events, e => e.Kind == "collectorWarning" && e.Message.Contains("stream output"));
        Assert.Equal(SessionStatus.Interrupted, result.Status);
        Assert.Contains("Capture incomplete", result.Summary);
    }

    [Fact]
    public async Task RejectsStorageInsideWorkspace()
    {
        var service = new SessionService(new SessionStore(Path.Combine(Workspace, "store")), new FakeBackend(true));
        await Assert.ThrowsAsync<ArgumentException>(() => service.RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace }));
    }

    [Fact]
    public async Task ExcludedDirectoriesAndBinaryFilesDoNotBecomeText()
    {
        Directory.CreateDirectory(Path.Combine(Workspace, "node_modules"));
        await File.WriteAllTextAsync(Path.Combine(Workspace, "node_modules", "ignored.txt"), "private");
        await File.WriteAllBytesAsync(Path.Combine(Workspace, "binary"), [0, 1, 2]);
        var result = await new WorkspaceScanner().CaptureAsync(Workspace);
        Assert.Single(result.Files);
        Assert.Null(result.Files[0].Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingOrInventedReferencesRejectAllModelFindings(bool invented)
    {
        var backend = new FakeBackend(true, () => File.WriteAllTextAsync(Path.Combine(Workspace, "package.json"), "{}"));
        var result = await new SessionService(Store, backend, new InvalidAnalyzer(invented)).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.True(Assert.Single(result.Findings).Verified);
        Assert.Contains("ChangeProof local analysis: unavailable", result.Summary);
        Assert.Contains(result.Limitations, l => l.Contains(invented ? "missing or unknown evidence ID" : "without evidence references"));
    }

    [Fact]
    public async Task AlternateAnalyzerReceivesRedactedProcessOnlyReceiptButCannotVerifyItsProse()
    {
        var analyzer = new FalseAnalyzer();
        var result = await new SessionService(Store, new FakeBackend(true), analyzer).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace, Arguments = ["--token", "private-value"] });
        var input = Assert.IsType<SessionReceipt>(analyzer.Input);
        Assert.Equal("[REDACTED]", input.Launch.Arguments[1]);
        Assert.Equal("process.started", Assert.Single(input.Events).Kind);
        Assert.DoesNotContain(result.Limitations, l => l.Contains("Local analysis selection"));
        var finding = Assert.Single(result.Findings);
        Assert.False(finding.Verified);
        Assert.Equal(input.Events[0].Id, Assert.Single(finding.EvidenceIds));
        Assert.Contains("unverified suggestions included: 1", result.Summary);
        Assert.DoesNotContain("All tests passed", result.Summary);
        Assert.Contains("unverified", ReceiptExporter.ToMarkdown(result), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AlternateAnalyzerCannotCiteAmbiguousProcessEvidence()
    {
        var backend = new FakeBackend(true, events: [
            new() { Id = "duplicate", Kind = "process.exited" }, new() { Id = "duplicate", Kind = "stdout" }
        ]);
        var result = await new SessionService(Store, backend, new FalseAnalyzer()).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Empty(result.Findings);
        Assert.Contains(result.Limitations, l => l.Contains("ambiguous evidence ID"));
    }

    [Fact]
    public async Task UnreadablePathIsNotADeletionAndUnrelatedChangeRemainsVisible()
    {
        var blocked = Path.Combine(Workspace, "blocked.txt");
        var known = Path.Combine(Workspace, "known.txt");
        await File.WriteAllTextAsync(blocked, "before");
        await File.WriteAllTextAsync(known, "before");
        var scanner = new WorkspaceScanner();
        var before = await scanner.CaptureAsync(Workspace);
        await File.WriteAllTextAsync(known, "after");
        using var locked = new FileStream(blocked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var final = await scanner.CaptureAsync(Workspace);
        Assert.Contains("blocked.txt", final.IncompletePaths);
        var changes = WorkspaceScanner.Compare(before, final);
        Assert.Equal("known.txt", Assert.Single(changes).Path);
        Assert.DoesNotContain(WorkspaceScanner.Compare(final, before), c => c.Path == "blocked.txt");
    }

    [Fact]
    public void IncompleteSubtreeCannotSupplyRenameOrRollbackEvidence()
    {
        var before = new WorkspaceSnapshot { Files = [new("hidden/old.txt", "HASH", 1, "x")] };
        var final = new WorkspaceSnapshot
        {
            Files = [new("new.txt", "HASH", 1, "x")], Errors = ["Access denied"], IncompletePaths = ["hidden"]
        };
        var change = Assert.Single(WorkspaceScanner.Compare(before, final));
        Assert.Equal("created", change.Kind);
        Assert.Equal("new.txt", change.Path);
    }

    [Fact]
    public async Task SensitiveFilesAndSecretLikeContentsNeverBecomeDiffText()
    {
        await File.WriteAllTextAsync(Path.Combine(Workspace, ".env"), "innocent-looking but private");
        await File.WriteAllTextAsync(Path.Combine(Workspace, "source.txt"), "api_key = synthetic-fixture-value");
        var snapshot = await new WorkspaceScanner().CaptureAsync(Workspace);
        Assert.All(snapshot.Files, f => Assert.Null(f.Text));
        Assert.All(WorkspaceScanner.Compare(new(), snapshot), c => Assert.Null(c.Diff));
    }

    [Fact]
    public void AggregateDiffTextHasAHardBudget()
    {
        var files = Enumerable.Range(0, 40).Select(i => new FileState($"{i}.txt", i.ToString(), 100_000, new string('x', 100_000))).ToArray();
        var changes = WorkspaceScanner.Compare(new(), new() { Files = files });
        Assert.Equal(40, changes.Count);
        Assert.InRange(changes.Sum(c => c.Diff?.Length ?? 0), 1, 2 * 1024 * 1024);
    }

    [Fact]
    public async Task AnalysisFailureDoesNotLoseDeterministicReceipt()
    {
        var backend = new FakeBackend(true, () => File.WriteAllTextAsync(Path.Combine(Workspace, "package.json"), "{}"));
        var result = await new SessionService(Store, backend, new FailingAnalyzer()).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(SessionStatus.Completed, result.Status);
        Assert.Contains("manifests: 1", result.Summary);
        Assert.Contains("ChangeProof local analysis: unavailable", result.Summary);
        Assert.Contains(result.Limitations, l => l.Contains("Local analysis unavailable"));
        var loaded = Assert.IsType<SessionReceipt>(await Store.GetAsync(result.Id));
        Assert.True(Assert.Single(loaded.Findings).Verified);
        Assert.Equal(result.Summary, loaded.Summary);
    }

    [Fact]
    public async Task NoEligibleEvidenceSkipsFoundryAnalysis()
    {
        var backend = new FakeBackend(true, events: [
            new() { Kind = "policy.denied", Source = "agent-reported", Message = "Blocked read" }
        ]);
        var analyzer = new FoundryLocalAnalyzer(new Uri("http://127.0.0.1:1/v1"), "fixture-model");
        var result = await new SessionService(Store, backend, analyzer).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Contains("ChangeProof local analysis: skipped (no recorded file changes or native MXC denials", result.Summary);
        Assert.DoesNotContain(result.Limitations, l => l.Contains("Local analysis unavailable"));
        Assert.Empty(result.Findings);
    }

    [Theory]
    [InlineData("""{"findings":[]}""", "no suggestions returned", 0)]
    [InlineData("""{"findings":[{"id":"C1","kind":"created","detail":"Compare manifest"}]}""", "unverified suggestions included: 1", 1)]
    [InlineData("""{"findings":[{"id":"C13","kind":"created","detail":"Outside selection"}]}""", "unavailable", 0)]
    public async Task LocalAnalysisDisclosesSelectionAndActualOutcomeOnReopen(string response, string outcome, int suggestions)
    {
        await using var server = new StorageTests.LoopbackServer(response);
        var backend = new FakeBackend(true, async () =>
        {
            for (var i = 0; i < 12; i++)
                await File.WriteAllTextAsync(Path.Combine(Workspace, $"{i}.txt"), "PRIVATE-TEXT");
            await File.WriteAllTextAsync(Path.Combine(Workspace, "package.json"), "{}");
        });
        var result = await new SessionService(Store, backend, new FoundryLocalAnalyzer(server.Endpoint, "fixture-model"))
            .RunAsync(new() { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.DoesNotContain("PRIVATE-TEXT", await server.Request);
        var loaded = Assert.IsType<SessionReceipt>(await Store.GetAsync(result.Id));
        Assert.Equal(SessionStatus.Completed, loaded.Status);
        Assert.True(loaded.Contained);
        Assert.Equal(13, loaded.Changes.Count);
        Assert.Contains("13 created", loaded.Summary);
        Assert.Contains($"ChangeProof local analysis: {outcome}", loaded.Summary);
        Assert.Contains(loaded.Limitations, l => l.Contains("12 of 13 file changes") && l.Contains("0 of 0 native MXC"));
        Assert.Equal(outcome == "unavailable", loaded.Limitations.Any(l => l.Contains("Local analysis unavailable")));
        Assert.Single(loaded.Findings, f => f.Verified);
        Assert.Equal(suggestions, loaded.Findings.Count(f => !f.Verified));
        var manifest = Assert.Single(loaded.Changes, c => c.DependencyManifest);
        Assert.All(loaded.Findings, f => Assert.Equal(manifest.Id, Assert.Single(f.EvidenceIds)));
    }

    private sealed class InvalidAnalyzer(bool invented) : ILocalAnalyzer
    {
        public Task<IReadOnlyList<ReviewFinding>> AnalyzeAsync(SessionReceipt receipt, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ReviewFinding>>([
                new("Valid reference", "Review manifest", [receipt.Changes[0].Id]),
                new("Invented finding", "Invalid reference", invented ? ["not-evidence"] : [])
            ]);
    }

    private sealed class FailingAnalyzer : ILocalAnalyzer
    {
        public Task<IReadOnlyList<ReviewFinding>> AnalyzeAsync(SessionReceipt receipt, CancellationToken cancellationToken = default)
            => throw new HttpRequestException("Model unavailable");
    }

    private sealed class FalseAnalyzer : ILocalAnalyzer
    {
        public SessionReceipt? Input { get; private set; }

        public Task<IReadOnlyList<ReviewFinding>> AnalyzeAsync(SessionReceipt receipt, CancellationToken cancellationToken = default)
        {
            Input = receipt;
            var process = receipt.Events.Last(e => e.Kind is "process.started" or "process.exited");
            return Task.FromResult<IReadOnlyList<ReviewFinding>>([new("All tests passed",
                "False assertion citing an unrelated process event", [process.Id], true)]);
        }
    }

    private sealed class SemanticErrorBackend(string kind) : IExecutionBackend
    {
        public BackendCapability GetCapability() => new("fixture", true, true, false, []);
        public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            await onEvent(new() { Kind = kind, Source = "fixture", Message = "Synthetic protocol/capture failure" });
            return new(0, true, false, []);
        }

    }

    private sealed class RefusingBackend(bool started) : IExecutionBackend
    {
        public BackendCapability GetCapability() => new("fixture", true, true, false, []);
        public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            if (started) await onEvent(new() { Kind = "process.started", Source = "fixture" });
            throw new ExecutionRefusedException("unsupported fixture policy");
        }
    }

    private sealed class VerboseBackend : IExecutionBackend
    {
        public BackendCapability GetCapability() => new("fixture", true, true, false, []);
        public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            for (var i = 0; i < 10_005; i++)
                await onEvent(new() { Kind = "stdout", Source = "fixture", Message = "bounded output" });
            await onEvent(new() { Kind = "policy.denied", Source = "independent-fixture", Message = "Blocked synthetic read." });
            await onEvent(new() { Kind = "process.exited", Source = "fixture", ProcessId = 123, ExitCode = 0 });
            return new(0, true, false, []);
        }
    }

    private sealed class FakeBackend(bool containment, Func<Task>? action = null,
        IReadOnlyList<EvidenceEvent>? events = null, bool? reportedContainment = null) : IExecutionBackend
    {
        public bool Started { get; private set; }
        public BackendCapability GetCapability() => new("fixture", true, containment, false, []);
        public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            Started = true;
            await onEvent(new() { Kind = "process.started", Source = "fixture", Message = "Started fixture." });
            foreach (var item in events ?? []) await onEvent(item);
            if (action is not null) await action();
            return new(0, reportedContainment ?? containment, false, []);
        }
    }
}
