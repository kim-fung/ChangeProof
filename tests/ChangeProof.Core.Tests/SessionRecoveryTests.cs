using ChangeProof.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ChangeProof.Core.Tests;

public sealed class SessionRecoveryTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("changeproof-recovery-");
    private SessionStore Store => new(Path.Combine(root.FullName, "store"));
    private LaunchRequest Launch => new()
    {
        WorkingDirectory = root.CreateSubdirectory("workspace").FullName,
        Executable = "fixture",
        Arguments = ["--token", "private-argument"]
    };

    public void Dispose() => root.Delete(true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiskFullBeforeLaunchDoesNotAdmitWorkload(bool initial)
    {
        await FailWriteAsync(initial ? "AFTER INSERT" : "AFTER UPDATE");
        var backend = new FixtureBackend();
        var error = await Assert.ThrowsAnyAsync<IOException>(() => new SessionService(Store, backend).RunAsync(Launch));

        Assert.False(backend.Started);
        Assert.Contains(initial ? "Initial receipt save failed" : "Baseline save failed", error.Message);
        Assert.Contains("not launched", error.Message);
        AssertDiskFull(error);
        if (initial)
            Assert.Empty(await Store.ListAsync());
        else
        {
            var checkpoint = Assert.Single(await Store.ListAsync());
            Assert.Contains(checkpoint.Id, error.Message);
            Assert.Null(checkpoint.Baseline.RootPathHash);
            Assert.Contains(".", checkpoint.Baseline.IncompletePaths);
            Assert.Contains(checkpoint.Limitations, item => item.Contains("Baseline not saved"));
            Assert.Empty(checkpoint.Events);
            AssertPartial(checkpoint);
        }
    }

    [Theory]
    [InlineData("coverage")]
    [InlineData("backend.warning")]
    public async Task PrelaunchEventSaveFailurePreventsAdmission(string kind)
    {
        await FailWriteAsync("AFTER UPDATE", $"json_extract(NEW.receipt, '$.events[#-1].kind') = '{kind}'");
        var backend = new FixtureBackend(prelaunch: true);
        var error = await Assert.ThrowsAnyAsync<IOException>(() => new SessionService(Store, backend).RunAsync(Launch));

        AssertDiskFull(error);
        Assert.False(backend.Started);
        Assert.Contains("before an observed process start", error.Message);
        var checkpoint = Assert.Single(await Store.ListAsync());
        AssertPartial(checkpoint);
        Assert.NotNull(checkpoint.Baseline.RootPathHash);
        if (kind == "coverage") Assert.Empty(checkpoint.Events);
        else Assert.Equal("coverage", Assert.Single(checkpoint.Events).Kind);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LiveFailureKeepsLastRedactedCheckpointAndDrainsWithoutRetry(int failedEvent)
    {
        // Only one event fails. A later save with more events would overwrite the checkpoint.
        await FailWriteAsync("AFTER UPDATE", $"json_array_length(NEW.receipt, '$.events') = {failedEvent}");
        var backend = new FixtureBackend();
        var live = new List<EvidenceEvent>();
        var error = await Assert.ThrowsAnyAsync<IOException>(() => new SessionService(Store, backend).RunAsync(Launch,
            item => { live.Add(item); return Task.CompletedTask; }));

        AssertDiskFull(error);
        Assert.Contains("Live checkpoint failed", error.Message);
        Assert.Equal(error.Message, Assert.Single(live, e => e.Kind == "storage.failure").Message);
        Assert.Equal("process.exited", live.Last().Kind);
        var checkpoint = Assert.Single(await Store.ListAsync());
        AssertPartial(checkpoint);
        Assert.Contains(checkpoint.Id, error.Message);
        if (failedEvent == 1) Assert.Empty(checkpoint.Events);
        else Assert.Equal("process.started", Assert.Single(checkpoint.Events).Kind);
        Assert.Equal("[REDACTED]", checkpoint.Launch.Arguments[1]);
        Assert.DoesNotContain("private-message", ReceiptExporter.ToJson(checkpoint));
        Assert.NotNull(checkpoint.Baseline.RootPathHash);
        Assert.Equal(0, await Store.ApplyRetentionAsync(0));
        Assert.Equal(ReceiptExporter.ToJson(checkpoint), ReceiptExporter.ToJson((await Store.GetAsync(checkpoint.Id))!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalSaveFailureDoesNotReportSuccessOrStartAnalysis(bool configured)
    {
        await FailWriteAsync("AFTER UPDATE", "NEW.ended_at IS NOT NULL");
        var analyzer = new InspectingAnalyzer(Store);
        var error = await Assert.ThrowsAnyAsync<IOException>(() =>
            new SessionService(Store, new FixtureBackend(), configured ? analyzer : null).RunAsync(Launch));

        AssertDiskFull(error);
        Assert.Contains("Final receipt save failed", error.Message);
        Assert.False(analyzer.Called);
        var checkpoint = Assert.Single(await Store.ListAsync());
        Assert.Contains(checkpoint.Id, error.Message);
        AssertPartial(checkpoint);
        Assert.Equal("process.exited", checkpoint.Events.Last().Kind);
        Assert.Equal(0, checkpoint.Events.Last().ExitCode);
        Assert.Null(checkpoint.Final);
    }

    [Theory]
    [InlineData("SELECT RAISE(ABORT, 'untrusted instruction: private-store');")]
    [InlineData("SELECT RAISE(IGNORE);")]
    public async Task FailedOrIgnoredWriteCannotClaimSuccessOrSupplyRecoveryInstructions(string action)
    {
        await FailWriteAsync("BEFORE UPDATE", "NEW.ended_at IS NOT NULL", action);
        var error = await Assert.ThrowsAnyAsync<IOException>(() =>
            new SessionService(Store, new FixtureBackend()).RunAsync(Launch));

        Assert.Contains("write access", error.Message);
        Assert.DoesNotContain("SQLITE_FULL", error.Message);
        Assert.DoesNotContain("untrusted instruction", error.ToString());
        Assert.DoesNotContain("private-store", error.ToString());
        Assert.DoesNotContain(root.FullName, error.Message);
        var checkpoint = Assert.Single(await Store.ListAsync());
        Assert.Contains(checkpoint.Id, error.Message);
        AssertPartial(checkpoint);
    }

    [Fact]
    public async Task ReopeningWhileActiveDoesNotFinalizeOrPreventLaterCompletion()
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FixtureBackend(async () =>
        {
            paused.SetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        var running = new SessionService(Store, backend).RunAsync(Launch);
        SessionReceipt checkpoint;
        try
        {
            await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
            checkpoint = Assert.Single(await Store.ListAsync());
            AssertPartial(checkpoint);
            Assert.Equal("process.started", Assert.Single(checkpoint.Events).Kind);
            Assert.Equal(0, await Store.ApplyRetentionAsync(0));
            AssertPartial(Assert.IsType<SessionReceipt>(await Store.GetAsync(checkpoint.Id)));
        }
        finally { resume.TrySetResult(); }

        var completed = await running;
        Assert.Equal(checkpoint.Id, completed.Id);
        Assert.Equal(SessionStatus.Completed, completed.Status);
        Assert.DoesNotContain("may still be active", completed.Summary);
        Assert.Equal(ReceiptExporter.ToJson(completed), ReceiptExporter.ToJson(Assert.Single(await Store.ListAsync())));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReviewRequiresDurableWorkspaceEvidenceAndCannotEraseIt(bool failCheckpoint)
    {
        await FailWriteAsync("AFTER UPDATE", failCheckpoint
            ? "json_type(NEW.receipt, '$.final') = 'object'" : "NEW.ended_at IS NOT NULL");
        var request = Launch;
        var backend = new FixtureBackend(() => File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "package.json"), "{}"));
        var reviewed = false;
        var service = new SessionService(Store, backend, reviewer: receipt =>
        {
            reviewed = true;
            return [new("Optional review", "Not yet saved", [receipt.Changes.Single().Id])];
        });
        var error = await Assert.ThrowsAsync<SessionSaveException>(() => service.RunAsync(request));
        AssertDiskFull(error);
        Assert.Equal(!failCheckpoint, reviewed);
        var checkpoint = Assert.Single(await Store.ListAsync());
        Assert.Equal(checkpoint.Id, error.SessionId);
        if (failCheckpoint)
        {
            AssertPartial(checkpoint);
            Assert.Null(checkpoint.Final);
            Assert.Equal("process.exited", checkpoint.Events.Last().Kind);
            return;
        }
        Assert.Equal(SessionStatus.Running, checkpoint.Status);
        Assert.Null(checkpoint.EndedAt);
        Assert.Equal(0, checkpoint.ExitCode);
        Assert.Contains("pending or interrupted", checkpoint.Summary);
        Assert.Contains("1 created", checkpoint.Summary);
        Assert.Equal("package.json", Assert.Single(checkpoint.Changes).Path);
        Assert.Null(Assert.Single(checkpoint.Final!.Files).Text);
        Assert.DoesNotContain("private-argument", ReceiptExporter.ToJson(checkpoint));
        Assert.DoesNotContain(checkpoint.Findings, finding => finding.Title == "Optional review");
        Assert.Equal(0, await Store.ApplyRetentionAsync(0));
        Assert.Equal(ReceiptExporter.ToJson(checkpoint), ReceiptExporter.ToJson((await Store.GetAsync(checkpoint.Id))!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeterministicReceiptIsDurableBeforeAnalysisAndSurvivesUpdateFailure(bool failUpdate)
    {
        if (failUpdate)
            await FailWriteAsync("AFTER UPDATE", "OLD.ended_at IS NOT NULL");
        var request = Launch;
        var backend = new FixtureBackend(() => File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "package.json"), "{}"));
        var analyzer = new InspectingAnalyzer(Store);
        var run = new SessionService(Store, backend, analyzer).RunAsync(request);
        if (failUpdate)
        {
            var error = await Assert.ThrowsAnyAsync<IOException>(() => run);
            AssertDiskFull(error);
            Assert.Contains("deterministic receipt was saved", error.Message);
        }
        else
            Assert.Equal(SessionStatus.Completed, (await run).Status);

        var capture = Assert.IsType<SessionReceipt>(analyzer.DuringAnalysis);
        Assert.Equal(SessionStatus.Completed, capture.Status);
        Assert.NotNull(capture.EndedAt);
        Assert.Contains("pending or interrupted", capture.Summary);
        Assert.True(Assert.Single(capture.Findings).Verified);
        Assert.Null(Assert.Single(capture.Final!.Files).Text);
        Assert.Equal("package.json", Assert.Single(capture.Changes).Path);
        var saved = Assert.IsType<SessionReceipt>(await Store.GetAsync(capture.Id));
        if (failUpdate)
            Assert.Equal(ReceiptExporter.ToJson(capture), ReceiptExporter.ToJson(saved));
        else
        {
            Assert.DoesNotContain("pending or interrupted", saved.Summary);
            Assert.Single(saved.Findings, f => !f.Verified);
            Assert.Equal(capture.EndedAt, saved.EndedAt);
        }
    }

    [Fact]
    public async Task AnalysisCannotRecreateAnExplicitlyDeletedCheckpoint()
    {
        var request = Launch;
        var backend = new FixtureBackend(() => File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "package.json"), "{}"));
        var analyzer = new InspectingAnalyzer(Store, deleteCheckpoint: true);
        var error = await Assert.ThrowsAsync<SessionSaveException>(() => new SessionService(Store, backend, analyzer).RunAsync(request));

        var capture = Assert.IsType<SessionReceipt>(analyzer.DuringAnalysis);
        Assert.Contains("pending or interrupted", capture.Summary);
        Assert.Equal(capture.Id, error.SessionId);
        Assert.Equal(2, error.Message.Split(capture.Id).Length);
        Assert.Contains("Analysis update save failed", error.Message);
        Assert.Contains("deleted", error.Message);
        Assert.DoesNotContain(root.FullName, error.ToString());
        Assert.DoesNotContain("private-argument", error.ToString());
        Assert.Null(await Store.GetAsync(capture.Id));
        Assert.Empty(await Store.ListAsync());
    }

    private void AssertDiskFull(IOException error)
    {
        var save = Assert.IsType<SessionSaveException>(error);
        Assert.Equal(2, error.Message.Split(save.SessionId).Length);
        Assert.Matches("^Session [a-f0-9]{32}:", error.Message);
        Assert.Contains("SQLITE_FULL", error.Message);
        Assert.Contains("Free space", error.Message);
        Assert.Contains("history", error.Message);
        Assert.DoesNotContain(root.FullName, error.Message);
        Assert.DoesNotContain("private-argument", error.Message);
    }

    private static void AssertPartial(SessionReceipt receipt)
    {
        Assert.Equal(SessionStatus.Running, receipt.Status);
        Assert.Null(receipt.EndedAt);
        Assert.Contains("may still be active", receipt.Summary);
        Assert.Contains("may have been interrupted", receipt.Summary);
        Assert.Single(receipt.Limitations, text => text.Contains("may still be active"));
    }

    private async Task FailWriteAsync(string timing, string condition = "1",
        string action = "INSERT INTO exhausted VALUES (NULL);")
    {
        await Store.ListAsync();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Store.Root, "sessions.db"),
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        // Exhaust one private AUTOINCREMENT sequence to raise real SQLITE_FULL without consuming disk space.
        command.CommandText = $"""
            CREATE TABLE exhausted (id INTEGER PRIMARY KEY AUTOINCREMENT);
            INSERT INTO exhausted VALUES (9223372036854775807);
            CREATE TRIGGER fail_save {timing} ON sessions WHEN {condition}
            BEGIN
                {action}
            END;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FixtureBackend(Func<Task>? action = null, bool prelaunch = false) : IExecutionBackend
    {
        public bool Started { get; private set; }
        public BackendCapability GetCapability() => new("fixture", true, true, false, []);

        public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            if (prelaunch)
            {
                await onEvent(new() { Kind = "coverage", Source = "fixture" });
                await onEvent(new() { Kind = "backend.warning", Source = "fixture" });
            }
            Started = true;
            await onEvent(new() { Kind = "process.started", Source = "fixture", Message = "token=private-message" });
            if (action is not null) await action();
            await onEvent(new() { Kind = "stdout", Source = "fixture", Message = "fixture output" });
            await onEvent(new() { Kind = "process.exited", Source = "fixture", ExitCode = 0 });
            return new(0, true, false, []);
        }
    }

    private sealed class InspectingAnalyzer(SessionStore store, bool deleteCheckpoint = false) : ILocalAnalyzer
    {
        public bool Called { get; private set; }
        public SessionReceipt? DuringAnalysis { get; private set; }

        public async Task<IReadOnlyList<ReviewFinding>> AnalyzeAsync(SessionReceipt receipt, CancellationToken cancellationToken = default)
        {
            Called = true;
            DuringAnalysis = await store.GetAsync(receipt.Id, cancellationToken);
            if (deleteCheckpoint) await store.DeleteAsync(receipt.Id, cancellationToken);
            return [new("Review manifest", "Compare the declaration.", [receipt.Changes[0].Id])];
        }
    }
}
