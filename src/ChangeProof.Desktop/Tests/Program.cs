using ChangeProof.Core;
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
    Require(!request.Policy.AllowLocalModel, "Local model access must remain off by default.");
    Require(request.Arguments.Count == 2 && request.Arguments[1] == ";not shell", "Arguments must remain exact values without shell parsing.");
    vm.UseCopilotAcp = true;
    var acpRequest = vm.CreateRequest();
    Require(acpRequest.Arguments.Contains("--acp") && acpRequest.Arguments.Contains("--stdio"),
        "ACP transport arguments must appear in the recorded launch request.");
    vm.Arguments = "[\"--acp\",\"--stdio\"]";
    Require(vm.CreateRequest().Arguments.Count == 2, "ACP transport arguments must not be duplicated.");
    vm.AllowLocalModel = true;
    try { vm.CreateRequest(); throw new Exception("Local-model mode accepted without explicit GUI compatibility."); }
    catch (InvalidOperationException) { count++; }
    vm.AllowIsolatedGui = true;
    Require(vm.CreateRequest().Policy.AllowLocalModel, "The local-model-only policy must be explicitly recorded.");
    vm.AllowNetwork = true;
    try { vm.CreateRequest(); throw new Exception("General networking accepted with local-model-only mode."); }
    catch (InvalidOperationException) { count++; }
    vm.AllowNetwork = false;
    vm.ObservationOnly = true;
    try { vm.CreateRequest(); throw new Exception("Observation-only accepted with contained model mode."); }
    catch (InvalidOperationException) { count++; }
    vm.ObservationOnly = false;
    vm.UseCopilotAcp = false;
    try { vm.CreateRequest(); throw new Exception("Raw process accepted with Copilot-only model mode."); }
    catch (InvalidOperationException) { count++; }
    vm.AllowLocalModel = false;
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
    Directory.Delete(workspace);
}
