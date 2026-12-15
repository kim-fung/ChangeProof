using ChangeProof.Core;
using ChangeProof_Desktop;
using ChangeProof_Desktop.ViewModels;

var workspace = Path.Combine(Path.GetTempPath(), "ChangeProof-DesktopTests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workspace);
var count = 0;
void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    count++;
}
void Refuses(Action action, string message)
{
    try { action(); }
    catch (InvalidOperationException) { count++; return; }
    throw new InvalidOperationException(message);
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

    var selectedPath = Path.Combine(workspace, "selected.txt");
    File.WriteAllText(selectedPath, "synthetic");
    var edit = new MainPageViewModel
    {
        Workspace = workspace, Executable = Path.Combine(Path.GetTempPath(), "unverified-copilot.exe"),
        TaskDescription = "Edit the selected synthetic file.", UseCopilotAcp = true, AllowIsolatedGui = true
    };
    Require(!edit.UseSelectedCopilotEdit, "Selected-file mode must always start off.");
#if CONTAINED_COPILOT_QUALIFICATION
    edit.RequireSelectedEditAvailable();
    Require(QualificationSession.Endpoint("1234").AbsoluteUri == "http://127.0.0.1:1234/v1",
        "Only the loopback port should be configurable.");
    foreach (var port in new[] { "", "0", "65536", "http://example.org", "80/admin", "1234@host" })
        Refuses(() => QualificationSession.Endpoint(port), "Invalid endpoint override accepted.");
    var manifest = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ChangeProof.Companion.json"));
    QualificationSession.VerifyManifest(new MemoryStream(manifest));
    manifest[^1] ^= 1;
    Refuses(() => QualificationSession.VerifyManifest(new MemoryStream(manifest)), "Mismatched manifest accepted.");
    var marker = QualificationSession.MarkerRequest(workspace);
    Require(marker.Policy is { Mode: ExecutionMode.Enforced, AllowLocalModel: true, RequireDenialCapture: true, AllowNetwork: false } &&
        marker.Environment.Count == 0 && marker.WorkingDirectory != QualificationSession.MarkerRequest(workspace).WorkingDirectory &&
        !Directory.Exists(marker.WorkingDirectory), "Control must have a fresh, separate workspace and require native model-only execution.");
#else
    Require(!edit.SelectedEditAvailable, "Ordinary builds exposed qualification.");
    Refuses(edit.RequireSelectedEditAvailable, "A draft bypassed the protected companion/model compatibility gate.");
#endif
    edit.SelectEditFile(selectedPath);
    Require(edit.SelectedEditFile == "selected.txt" && edit.SelectedEditPolicy.Contains("ENTIRE SESSION") &&
        edit.SelectedEditPolicy.Contains(workspace) && edit.SelectedEditPolicy.Contains("INACTIVE"),
        "Selection must expose relative scope, repeated-session permission and inactive OS-policy preview.");
    Refuses(() => edit.CreateSelectedEditDraft(), "Selection was treated as write consent.");
    Refuses(() => edit.CreateRequest(), "Selecting a file with the mode off fell back to ordinary execution.");
    var draft = edit.CreateSelectedEditDraft(confirmSessionScopedWrite: true);
    Require(draft.Arguments.Count == 0 && draft.Environment.Count == 0 &&
        draft.Policy.WritablePaths.Count == 0 && draft.Policy.ReadOnlyPaths.Count == 0 && draft.Policy.DeniedPaths.Count == 0 &&
        draft.Policy.AllowLocalModel && draft.Policy.AllowIsolatedGui && draft.Policy.RequireDenialCapture && !draft.Policy.AllowNetwork,
        "The draft must match the dedicated native edit API, without an implicit whole-workspace write grant.");
    edit.UseSelectedCopilotEdit = true;
    Refuses(() => edit.CreateRequest(), "A forced selected-file toggle fell back to the ordinary workspace-write launch.");
    edit.Arguments = "[\"--allow-all-tools\"]";
    Refuses(() => edit.CreateSelectedEditDraft(true), "A custom agent permission flag was accepted.");
    edit.Arguments = "[]";
    edit.ObservationOnly = true;
    Refuses(() => edit.CreateSelectedEditDraft(true), "Selected-file policy was silently changed to observation-only.");
    edit.ObservationOnly = false;
    edit.AllowNetwork = true;
    Refuses(() => edit.CreateSelectedEditDraft(true), "Selected-file draft accepted general network access.");
    edit.AllowNetwork = false;
    edit.UseCopilotAcp = false;
    Refuses(() => edit.CreateSelectedEditDraft(true), "Selected-file draft accepted a raw process.");
    edit.UseCopilotAcp = true;
    edit.ClearSelectedEditFile();
    Require(edit.SelectedEditFile == "", "Clear retained a selected file.");
    Refuses(() => edit.CreateRequest(), "Clearing a selected file silently switched to workspace-wide execution.");
    Refuses(() => edit.CreateSelectedEditDraft(true), "Clear retained a selected-file permission request.");
    edit.SelectEditFile(selectedPath);
    edit.Workspace = workspace + Path.DirectorySeparatorChar;
    Require(edit.SelectedEditFile == "", "Workspace changes retained stale selected-file scope.");
    var patternPath = Path.Combine(workspace, "bad(name).txt");
    File.WriteAllText(patternPath, "synthetic");
    Refuses(() => edit.SelectEditFile(patternPath), "A permission-grammar filename was accepted.");
    Require(edit.SelectedEditFile == "", "Rejected selection retained a previous scope.");
    edit.SelectEditFile(selectedPath);
    File.Delete(selectedPath);
    Refuses(() => edit.CreateSelectedEditDraft(true), "A deleted selection produced a prepared draft.");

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
    File.Delete(Path.Combine(workspace, "selected.txt"));
    File.Delete(Path.Combine(workspace, "bad(name).txt"));
    Directory.Delete(workspace);
}
