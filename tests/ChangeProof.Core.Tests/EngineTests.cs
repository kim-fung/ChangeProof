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
        Assert.Equal(result.Status, (await Store.GetAsync(result.Id))!.Status);
    }

    [Theory]
    [InlineData(false, SessionStatus.Refused)]
    [InlineData(true, SessionStatus.Failed)]
    public async Task ExplicitRefusalIsDistinctFromPostLaunchFailure(bool started, SessionStatus expected)
    {
        var result = await new SessionService(Store, new RefusingBackend(started)).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(expected, result.Status);
        Assert.Null(result.ExitCode);
        Assert.False(result.Contained);
        Assert.Contains(result.Events, e => e.Kind == (started ? "collectorError" : "executionRefused")
            && e.Message.Contains("unsupported fixture policy"));
        Assert.Equal(started, result.Events.Any(e => e.Kind == "process.started"));
        Assert.Equal(expected, (await Store.GetAsync(result.Id))!.Status);
    }

    [Fact]
    public async Task PersistsEvidenceAndFinalStateWithoutModel()
    {
        var backend = new FakeBackend(true, async () =>
        {
            await File.WriteAllTextAsync(Path.Combine(Workspace, "package.json"), "{\"dependencies\":{\"example\":\"1\"}}");
        });
        var result = await new SessionService(Store, backend).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(SessionStatus.Completed, result.Status);
        Assert.Single(result.Changes);
        Assert.Contains(result.Findings, f => f.EvidenceIds.Contains(result.Changes[0].Id));
        Assert.Contains("No AI model", result.Summary);
        var restarted = new SessionStore(Path.Combine(root, "store"));
        var loaded = await restarted.GetAsync(result.Id);
        Assert.NotNull(loaded);
        Assert.Single(loaded.Changes);
        Assert.All(loaded.Final!.Files, f => Assert.Null(f.Text));
        Assert.Contains("schemaVersion", ReceiptExporter.ToJson(loaded));
        Assert.Contains("package.json", ReceiptExporter.ToMarkdown(loaded));
    }

    [Fact]
    public async Task ScopedModelReceiptDistinguishesRequestedAccessFromObservedUsage()
    {
        var result = await new SessionService(Store, new FakeBackend(true)).RunAsync(new()
        {
            Executable = "fixture", WorkingDirectory = Workspace,
            Policy = new() { AllowLocalModel = true, DeniedPaths = [Workspace] }
        });
        var reopened = await Store.GetAsync(result.Id);
        Assert.NotNull(reopened);
        Assert.DoesNotContain("No AI model was used", reopened.Summary);
        var markdown = ReceiptExporter.ToMarkdown(reopened);
        Assert.Contains("Local model access was requested", markdown);
        Assert.Contains("Workspace root explicitly denied", markdown);
        Assert.DoesNotContain("Selected workspace requested writable", markdown);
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

    [Fact]
    public async Task InvalidModelEvidenceCannotBeMarkedVerified()
    {
        var result = await new SessionService(Store, new FakeBackend(true), new InvalidAnalyzer()).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.False(Assert.Single(result.Findings).Verified);
    }

    [Fact]
    public async Task ValidButIrrelevantEvidenceCannotVerifyModelProse()
    {
        var result = await new SessionService(Store, new FakeBackend(true), new FalseAnalyzer()).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        var finding = Assert.Single(result.Findings);
        Assert.False(finding.Verified);
        Assert.Contains(result.Events, e => finding.EvidenceIds.Contains(e.Id));
        Assert.Contains("unverified", ReceiptExporter.ToMarkdown(result), StringComparison.OrdinalIgnoreCase);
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
        var result = await new SessionService(Store, new FakeBackend(true), new FailingAnalyzer()).RunAsync(new()
            { Executable = "fixture", WorkingDirectory = Workspace });
        Assert.Equal(SessionStatus.Completed, result.Status);
        Assert.Contains(result.Limitations, l => l.Contains("Local analysis unavailable"));
        Assert.NotNull(await Store.GetAsync(result.Id));
    }

    private sealed class InvalidAnalyzer : ILocalAnalyzer
    {
        public Task<IReadOnlyList<ReviewFinding>> AnalyzeAsync(SessionReceipt receipt, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ReviewFinding>>([new("Invented finding", "Unknown reference", ["not-evidence"])]);
    }

    private sealed class FailingAnalyzer : ILocalAnalyzer
    {
        public Task<IReadOnlyList<ReviewFinding>> AnalyzeAsync(SessionReceipt receipt, CancellationToken cancellationToken = default)
            => throw new HttpRequestException("Model unavailable");
    }

    private sealed class FalseAnalyzer : ILocalAnalyzer
    {
        public Task<IReadOnlyList<ReviewFinding>> AnalyzeAsync(SessionReceipt receipt, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ReviewFinding>>([new("All tests passed",
                "False assertion citing an unrelated process start", [receipt.Events[0].Id], true)]);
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

    private sealed class FakeBackend(bool containment, Func<Task>? action = null) : IExecutionBackend
    {
        public bool Started { get; private set; }
        public BackendCapability GetCapability() => new("fixture", true, containment, false, []);
        public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            Started = true;
            await onEvent(new() { Kind = "process.started", Source = "fixture", Message = "Started fixture." });
            if (action is not null) await action();
            return new(0, containment, false, []);
        }
    }
}
