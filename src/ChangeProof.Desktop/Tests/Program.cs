using ChangeProof.Core;
using ChangeProof.Review;
using ChangeProof_Desktop.ViewModels;

var workspace = Path.Combine(Path.GetTempPath(), "ChangeProof-DesktopTests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workspace);
var count = 0;
void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    count++;
}
try
{
    var vm = new MainPageViewModel { Workspace = workspace, Executable = "example", Arguments = "[\"space in one arg\",\";not shell\"]" };
    var request = vm.CreateRequest();
    Require(request.Policy.Mode == ExecutionMode.Enforced, "Default must require containment.");
    Require(request.Policy.RequireDenialCapture, "Enforced UI runs must require denial capture.");
    Require(!request.Policy.AllowIsolatedGui, "GUI compatibility must remain off by default.");
    Require(request.Arguments.Count == 2 && request.Arguments[1] == ";not shell", "Arguments must remain exact values without shell parsing.");
    vm.UseCopilotAcp = true;
    var acpRequest = vm.CreateRequest();
    Require(acpRequest.Arguments.Contains("--acp") && acpRequest.Arguments.Contains("--stdio"),
        "ACP transport arguments must appear in the recorded launch request.");
    vm.Arguments = "[\"--acp\",\"--stdio\"]";
    Require(vm.CreateRequest().Arguments.Count == 2, "ACP transport arguments must not be duplicated.");
    vm.UseCopilotAcp = false;
    vm.ObservationOnly = true;
    Require(vm.CreateRequest().Policy.Mode == ExecutionMode.ObservationOnly, "Observation must be explicitly requested.");
    vm.Arguments = "[null]";
    try { vm.CreateRequest(); throw new Exception("Null argument accepted."); }
    catch (InvalidOperationException) { count++; }
    vm.Arguments = "{}";
    try { vm.CreateRequest(); throw new Exception("Non-array accepted."); }
    catch (System.Text.Json.JsonException) { count++; }

    vm.SelectReceipt(new SessionReceipt
    {
        Id = "test-receipt", Summary = "Recorded changes", Contained = false,
        Changes = [new FileChange("file-1", "modified", "package.json", null, "before", "after", "diff", "potentially unattributed", true, false)],
        Events = [new EvidenceEvent { Id = "denial-1", Kind = "policy-denial", Source = "test", Message = "Blocked write" }],
        Findings = [new ReviewFinding("Review", "Check manifest", ["file-1"], false)],
        Limitations = ["Collector unavailable"]
    });
    Require(vm.Coverage.Contains("NOT contained") && vm.Coverage.Contains("Collector unavailable"), "Missing coverage disclosure.");
    Require(vm.PolicyEvidence.Contains("denial-1") && vm.Findings.Contains("unverified") && vm.Findings.Contains("file-1"), "Evidence IDs and uncertainty must remain visible.");
    Require(vm.DependencyEvidence.Contains("not proof"), "Manifest must not imply installation.");
    Require(vm.Changes.Single().Change.Diff == "diff", "File diff was not exposed.");
    vm.SelectReceipt(new SessionReceipt
    {
        Baseline = new WorkspaceSnapshot { IncompletePaths = new[] { "locked.txt" }, Errors = new[] { "Read failed: locked.txt" } },
        Final = new WorkspaceSnapshot { IncompletePaths = new[] { "locked.txt" } }
    });
    Require(vm.SnapshotCoverage.Contains("INCOMPLETE") && vm.Coverage.Contains("locked.txt"),
        "Snapshot omissions must remain explicit and inspectable.");
    Require(vm.Changes.Count == 0, "Presenting snapshot omissions must not invent file deletions.");

    var before = new FileState("src/app.cs", new string('A', 64), 4, null);
    var after = before with { Hash = new string('B', 64) };
    var same = new FileState("draft.txt", new string('C', 64), 5, null);
    var extra = new FileState("extra.txt", new string('D', 64), 3, null);
    var start = new EvidenceEvent { Id = "started", Source = "System.Diagnostics.Process", Kind = "process.started", ProcessId = 42 };
    var retained = new SessionReceipt
    {
        Status = SessionStatus.Completed, ExitCode = 0, Summary = "Agent says the package was installed.",
        Launch = new() { Task = "Edit the app.", Policy = new() { Mode = ExecutionMode.ObservationOnly } },
        Baseline = new() { Files = [before, same], IncompletePaths = ["unreadable"] },
        Final = new() { Files = [after, same, extra] },
        Changes = [
            new("edit-id", "modified", before.Path, null, before.Hash, after.Hash, null, "Observed", false, false),
            new("extra-id", "created", extra.Path, null, null, extra.Hash, null, "Observed", false, false)
        ],
        Events = [start, start with { Id = "exited", Kind = "process.exited", ExitCode = 0 }]
    };
    var store = new SessionStore(Path.Combine(workspace, "history"));
    await store.SaveAsync(retained);
    var reopened = await store.GetAsync(retained.Id) ?? throw new Exception("Cannot reopen fixture.");
    var original = ReceiptExporter.ToJson(reopened);
    vm.SelectReceipt(reopened);
    var checks = vm.Checks ?? throw new Exception("Missing receipt checks.");
    Require(checks.RecordedTask == "Edit the app." && vm.SnapshotCoverage.Contains("INCOMPLETE"),
        "Review must show the saved task and snapshot omissions, not current launch inputs.");
    checks.Subject = @"src\app.cs";
    await checks.CheckClaim.ExecuteAsync(null);
    Require(checks.ClaimReport.Contains("Supported by evidence") && checks.ClaimReport.Contains("edit-id") &&
        checks.ClaimReport.Contains("not who made it"), "Changed-file evidence or its attribution limit was lost.");
    checks.Subject = "draft.txt";
    Require(checks.ClaimReport == "", "Changing the subject must clear the previous verdict.");
    await checks.CheckClaim.ExecuteAsync(null);
    Require(checks.ClaimReport.Contains("Contradicted by evidence") && checks.ClaimReport.Contains("snapshot:baseline:draft.txt") &&
        checks.ClaimReport.Contains("snapshot:final:draft.txt"), "Unchanged bytes need both snapshot references.");
    checks.SelectedClaim = checks.ClaimOptions.Single(c => c.Kind == ClaimKind.FileUnchanged);
    Require(checks.Subject == "" && checks.ClaimReport == "", "Claim types must not inherit stale inputs or results.");
    checks.Subject = "unreadable/file.txt";
    await checks.CheckClaim.ExecuteAsync(null);
    Require(checks.ClaimReport.Contains("Insufficient evidence"), "An omitted file is not evidence of unchanged content.");
    checks.SelectedClaim = checks.ClaimOptions.Single(c => c.Kind == ClaimKind.RootCommandSucceeded);
    await checks.CheckClaim.ExecuteAsync(null);
    Require(!checks.NeedsSubject && checks.ClaimReport.Contains("Supported by evidence") &&
        checks.ClaimReport.Contains("started, exited"), "Root claim requires the actual start/exit references.");
    checks.SelectedClaim = checks.ClaimOptions.Single(c => c.Kind == ClaimKind.PackageInstalled);
    checks.Subject = "example";
    await checks.CheckClaim.ExecuteAsync(null);
    Require(checks.ClaimReport.Contains("Insufficient evidence"), "An agent summary and zero exit do not prove installation.");
    checks.SelectedClaim = checks.ClaimOptions.Single(c => c.Kind == ClaimKind.Other);
    checks.Subject = "Everything works";
    await checks.CheckClaim.ExecuteAsync(null);
    Require(checks.ClaimReport.Contains("Not independently verifiable"), "Other claims must not become verified.");

    checks.ExpectedPaths = "src\\app.cs\r\n\nmissing.txt\nunreadable/file.txt";
    await checks.ComparePaths.ExecuteAsync(null);
    Require(checks.Comparisons.Count == 4 && checks.Comparisons.Any(row => row.Contains("Review expected path") && row.Contains("edit-id")) &&
        checks.Comparisons.Any(row => row.Contains("Review additional path") && row.Contains("extra-id")) &&
        checks.Comparisons.Any(row => row.Contains("missing.txt") && row.Contains("no net change")) &&
        checks.ComparisonStatus.Contains("unknown coverage"), "Path review must distinguish unreported and extra paths with coverage limits.");
    checks.ExpectedPaths = "../outside.txt";
    Require(checks.Comparisons.Count == 0 && checks.ComparisonStatus == "", "Editing expected paths must clear obsolete results.");
    await checks.ComparePaths.ExecuteAsync(null);
    Require(checks.Comparisons.Count == 0 && checks.ComparisonStatus.Contains("literal workspace-relative"),
        "Invalid input must not leave a successful comparison.");
    Require(original == ReceiptExporter.ToJson(reopened) && await store.GetAsync(retained.Id) is { } saved &&
        original == ReceiptExporter.ToJson(saved),
        "Manual checks must not change either the active or the stored receipt.");
    checks.ExpectedPaths = "draft.txt";
    var pendingComparison = checks.ComparePaths.ExecuteAsync(null);
    vm.SelectReceipt(new SessionReceipt());
    await pendingComparison;
    var next = vm.Checks ?? throw new Exception("Missing new receipt checks.");
    Require(next.Subject == "" && next.ExpectedPaths == "" && next.ClaimReport == "" && next.Comparisons.Count == 0 &&
        next.ComparisonStatus == "", "A new receipt must not inherit inputs or late comparison results.");
    next.ExpectedPaths = "unknown.txt";
    await next.ComparePaths.ExecuteAsync(null);
    Require(next.Comparisons.Count == 0 && next.ComparisonStatus.Contains("Final snapshot unavailable"),
        "A missing final snapshot must not suggest a clean comparison.");
    vm.ClearReceipt();
    Require(vm.Checks is null && !vm.HasReceipt, "Clearing history selection must remove the review state.");

    var historyStore = new SessionStore(Path.Combine(workspace, "paged-history"));
    var history = new SessionHistory(historyStore);
    for (var i = 0; i < 52; i++)
        await historyStore.SaveAsync(retained with { Id = $"row-{i:00}", Summary = $"search fixture {i:00}" });
    await history.RefreshAsync();
    Require(history.Rows.Count == 50 && !history.CanGoBack && history.CanGoForward && !vm.HasReceipt,
        "The first history page should only hold summaries.");
    await history.NextAsync();
    Require(history.Rows.Count == 2 && history.Rows[0].Summary.Id == "row-50" && history.CanGoBack && !history.CanGoForward,
        "Next must replace the first page, not append to it.");
    await history.PreviousAsync();
    Require(history.Rows.Count == 50 && history.Rows[0].Summary.Id == "row-00" && !history.CanGoBack,
        "Previous should restore the first page.");
    await history.NextAsync();
    history.Search = "SEARCH FIXTURE 51";
    Require(history.Rows.Count == 0 && !history.CanGoBack && !history.CanGoForward && history.NeedsRefresh,
        "Changing the query must invalidate prior pages.");
    await history.RefreshAsync();
    var only = history.Rows.Single();
    Require(only.Detail.Contains("row-51") && !history.CanGoBack && !history.CanGoForward,
        "Search must start from the first matching page and preserve the history selector.");
    await historyStore.SaveAsync(retained with { Id = only.Summary.Id, Summary = "updated after listing" });
    await history.OpenAsync(only, vm.SelectReceipt);
    Require(vm.Summary == "updated after listing" && vm.Checks?.RecordedTask == "Edit the app.",
        "Opening a history row must fetch the current full receipt by ID.");
    vm.ClearReceipt();
    await historyStore.DeleteAsync(only.Summary.Id);
    try { await history.OpenAsync(only, vm.SelectReceipt); throw new Exception("Deleted receipt was selected."); }
    catch (InvalidOperationException error) when (error.Message.Contains("no longer available")) { count++; }
    Require(history.NeedsRefresh && history.Rows.Count == 0 && !vm.HasReceipt && vm.Checks is null,
        "A deleted receipt must not leave a stale row or active checks.");
    history.Search = "";
    await history.RefreshAsync();
    Require(history.CanGoForward, "Clearing search must list all remaining sessions.");
    await new SessionStore(historyStore.Root).DeleteAsync("row-50");
    await history.NextAsync();
    Require(history.Rows.Count == 50 && !history.CanGoBack && !history.CanGoForward &&
        history.PageStatus.Contains("History changed") && history.Rows[0].Summary.Id == "row-00",
        "Deleting the entire next page from a second store must return to a fresh first page.");

    var slowPage = new TaskCompletionSource<SessionSummaryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
    var pageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var slowOpen = new TaskCompletionSource<SessionReceipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var openStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var timely = new SessionSummaryPage([only.Summary with { Id = "slow" }, only.Summary with { Id = "fast" }], null);
    var racing = new SessionHistory((query, _, _) =>
    {
        if (query == "fresh") return Task.FromResult(timely);
        pageStarted.SetResult();
        return slowPage.Task;
    }, (id, _) =>
    {
        if (id == "fast") return Task.FromResult<SessionReceipt?>(retained with { Id = id });
        openStarted.SetResult();
        return slowOpen.Task;
    });
    var oldPage = racing.RefreshAsync();
    await pageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    racing.Search = "fresh";
    await racing.RefreshAsync();
    slowPage.SetResult(new([], "obsolete"));
    await oldPage;
    Require(racing.Rows.Count == 2 && !racing.CanGoForward, "A late page must not replace fresh search results.");
    var oldOpen = racing.OpenAsync(racing.Rows[0], vm.SelectReceipt);
    await openStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await racing.OpenAsync(racing.Rows[1], vm.SelectReceipt);
    slowOpen.SetResult(retained with { Id = "slow" });
    await oldOpen;
    Require(vm.SelectedReceipt?.Id == "fast", "A delayed selection must not override a newer one.");
    vm.ClearReceipt();
    var obsolete = racing.Rows[0];
    racing.Reset();
    await racing.OpenAsync(obsolete, vm.SelectReceipt);
    Require(!vm.HasReceipt && !racing.CanGoBack && !racing.CanGoForward,
        "Resetting for deletion or retention must invalidate queued selections.");

    var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelled = new SessionHistory((_, _, _) => Task.FromResult(timely), async (_, token) =>
    {
        readStarted.SetResult();
        await Task.Delay(TimeSpan.FromSeconds(5), token);
        return retained;
    });
    await cancelled.RefreshAsync();
    var leaving = cancelled.OpenAsync(cancelled.Rows[0], vm.SelectReceipt);
    await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    cancelled.CancelPending();
    await leaving;
    Require(!vm.HasReceipt && cancelled.Rows.Count == 2, "Navigating away must cancel opening, not discard the current page.");

    var failedRead = new TaskCompletionSource<SessionReceipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var failedReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var errors = new SessionHistory((_, _, _) => Task.FromResult(timely), (id, _) =>
    {
        if (id == "fast") return Task.FromResult<SessionReceipt?>(retained with { Id = id });
        failedReadStarted.TrySetResult();
        return failedRead.Task;
    });
    await errors.RefreshAsync();
    var obsoleteFailure = errors.OpenAsync(errors.Rows[0], vm.SelectReceipt);
    await failedReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await errors.OpenAsync(errors.Rows[1], vm.SelectReceipt);
    failedRead.SetException(new IOException("fixture read failure"));
    await obsoleteFailure;
    Require(vm.SelectedReceipt?.Id == "fast", "An obsolete read failure must not surface over the latest selection.");
    try { await errors.OpenAsync(errors.Rows[0], vm.SelectReceipt); throw new Exception("Active read failure hidden."); }
    catch (IOException error) when (error.Message == "fixture read failure") { count++; }
    vm.ClearReceipt();

    vm.AddEvent(new EvidenceEvent { Kind = "stdout", Message = new string('x', 110_000) });
    Require(vm.Output.Length < 100_000 && vm.Output.Contains("omitted"), "Live output must be bounded and disclose truncation.");
    vm.Output = "";
    vm.AddEvent(new EvidenceEvent { Kind = "stderr", Message = "before\0after" });
    Require(vm.Output.Contains("before\\u0000after"), "Control bytes must not conceal the rest of untrusted output.");
    vm.Output = "";
    vm.AddEvent(new EvidenceEvent { Kind = "stdout", Source = "Copilot ACP (agent-reported)", Message = "hel" });
    vm.AddEvent(new EvidenceEvent { Kind = "stdout", Source = "Copilot ACP (agent-reported)", Message = "lo" });
    Require(vm.Output == "hello", "ACP text chunks must remain a readable reply without injected newlines.");
    vm.AddEvent(new EvidenceEvent { Kind = "agent.status", Message = "ACP turn ended: end_turn." });
    Require(vm.AgentStatus.Contains("end_turn"), "Agent turn status must be visible separately from raw protocol.");

    using var input = new SessionInput();
    var read = input.ReadLineAsync();
    input.Send("hello");
    Require(await read == "hello", "Input transport failed to deliver pending input.");
    input.Complete();
    Require(await input.ReadLineAsync() is null, "Closing input must return EOF.");
    using var cancelledInput = new SessionInput();
    using var cancellation = new CancellationTokenSource();
    var pending = cancelledInput.ReadLineAsync(cancellation.Token);
    cancellation.Cancel();
    try { await pending; throw new Exception("Input cancellation ignored."); }
    catch (OperationCanceledException) { count++; }
    using var characterInput = new SessionInput();
    var characters = new char[2];
    var characterRead = characterInput.ReadAsync(characters.AsMemory());
    characterInput.Send("abc");
    Require(await characterRead == 2 && new string(characters) == "ab", "Backend ReadAsync must wait for and deliver actual characters.");
    var remainder = new char[8];
    var remaining = await characterInput.ReadAsync(remainder.AsMemory());
    Require(new string(remainder, 0, remaining) == "c" + Environment.NewLine, "Chunk boundaries must preserve the appended newline.");
    characterInput.Complete();
    Require(await characterInput.ReadAsync(remainder.AsMemory()) == 0, "Character transport must return EOF after draining.");
    Console.WriteLine($"Passed {count} desktop view-model/transport assertions.");
}
finally
{
    Directory.Delete(workspace, recursive: true);
}
