using ChangeProof.Core;
using ChangeProof.Execution.Windows;

internal static class CopilotEditScopeFixtures
{
    internal static void RunPathControls(Action<bool, string> check)
    {
        foreach (var path in new[] { "selected-edit.txt", @"src\ordinary-file.cs" })
            CopilotEditScope.ValidateRelativeFile(path);
        check(true, "scoped edit accepts only ordinary literal relative file syntax");
        foreach (var path in new[]
                 {
                     "", @"..\selected.txt", @"C:\selected.txt", @"\\host\selected.txt", "a/b.txt",
                     "a*.txt", "a?.txt", "a,b.txt", "a(b).txt", "a:b.txt", "a b.txt", "a\"b.txt",
                     "a\nb.txt", "CON.txt", @"LPT1\file.txt", ".git", "a.txt.", "a.txt ", @"src\\a.txt"
                 })
        {
            try
            {
                CopilotEditScope.ValidateRelativeFile(path);
                throw new Exception("Ambiguous scoped edit path was accepted.");
            }
            catch (ExecutionRefusedException) { }
        }
        check(true, "scoped edit rejects traversal, wildcards, permission grammar, devices and aliases");
        try
        {
            CopilotEditScope.Create(new(), "selected-edit.txt");
            throw new Exception("Scoped edit accepted implicit consent.");
        }
        catch (ExecutionRefusedException error)
        {
            check(error.Message.Contains("session-scoped", StringComparison.Ordinal),
                "scoped edit defaults to denial before inspecting a file or executable");
        }
    }

    internal static async Task RunPinnedControlsAsync(string executable, string workspace, Action<bool, string> check)
    {
        var selected = Path.Combine(workspace, "selected-edit.txt");
        File.WriteAllText(selected, "unchanged fixture");
        var initial = new LaunchRequest
        {
            Executable = executable, WorkingDirectory = workspace, Task = "Edit only selected-edit.txt in this synthetic fixture.",
            Policy = new() { AllowLocalModel = true, AllowIsolatedGui = true }
        };
        using var scope = CopilotEditScope.Create(initial, "selected-edit.txt", confirmSessionScopedWrite: true);
        var profile = Path.Combine(Path.GetDirectoryName(workspace)!, "profile");
        var store = new SessionStore(Path.Combine(Path.GetDirectoryName(workspace)!, "store"));
        var launch = scope.Apply(initial with
        {
            Arguments = ["--acp", "--stdio", "--available-tools", "view", "--deny-tool", "view", "--deny-tool", "read"],
            Environment = new Dictionary<string, string> { ["SYNTHETIC"] = "value" },
            Policy = initial.Policy with { WritablePaths = [profile] }
        }, store);
        scope.ValidateExecution(launch);
        check(launch.Arguments.Contains("write(selected-edit.txt)") &&
            launch.Arguments[3] == "edit" && launch.Policy.RequireDenialCapture &&
            launch.Policy.DeniedPaths.SequenceEqual([workspace, store.Root]) &&
            launch.Policy.WritablePaths.SequenceEqual([profile, selected]) &&
            launch.Policy.ReadOnlyPaths.SequenceEqual([executable]),
            "actual pinned agent scope constructs explicit selected-file OS grants and session native-write permission");
        var service = new SessionService(store, new CopilotAcpBackend(new ScopeOnlyBackend(scope)));
        var receipt = await service.RunAsync(launch);
        check(receipt.Status == SessionStatus.Refused && receipt.Summary.Contains("fixture stopped after validation") &&
            receipt.Events.All(item => item.Kind != "process.started") &&
            receipt.Launch.Policy.DeniedPaths.Count == 2,
            "SessionService store denial and ACP transport preserve the exact frozen scope before synthetic refusal");
        foreach (var changed in new[]
                 {
                     launch with { Arguments = launch.Arguments.Append("--allow-all").ToArray() },
                     launch with { Policy = launch.Policy with { WritablePaths = [workspace] } },
                     launch with { Policy = launch.Policy with { DeniedPaths = [workspace] } },
                     launch with { Policy = launch.Policy with { DeniedPaths = [workspace, profile] } },
                     launch with { Environment = new Dictionary<string, string> { ["SYNTHETIC"] = "changed" } }
                 })
        {
            try
            {
                scope.ValidateExecution(changed);
                throw new Exception("Modified scoped execution was accepted.");
            }
            catch (ExecutionRefusedException) { }
        }
        check(true, "scoped execution refuses argument, grant and environment changes after consent");
        File.WriteAllText(selected, "in-place fixture write");
        check(File.ReadAllText(selected) == "in-place fixture write",
            "selected-file pin permits in-place fixture writes without enabling file replacement");
        var mismatch = Path.Combine(Path.GetDirectoryName(workspace)!, "mismatched-agent.exe");
        File.WriteAllText(mismatch, "not a Copilot binary");
        foreach (var invalid in new[]
                 {
                     initial with { Executable = mismatch },
                     initial with { Arguments = ["--allow-all"] },
                     initial with { Environment = new Dictionary<string, string> { ["TOKEN"] = "synthetic" } },
                     initial with { Policy = initial.Policy with { WritablePaths = [workspace] } }
                 })
        {
            try
            {
                using var unexpected = CopilotEditScope.Create(invalid, "selected-edit.txt", true);
                throw new Exception("Unqualified native edit launch accepted.");
            }
            catch (ExecutionRefusedException) { }
        }
        check(true, "scoped edit refuses a mismatched binary and additional arguments/environment/grants");
        try
        {
            using var unexpected = CopilotEditScope.Create(initial, "missing.txt", true);
            throw new Exception("Nonexistent selected file accepted.");
        }
        catch (ExecutionRefusedException)
        {
            check(true, "scoped edit requires an existing selected file before launch");
        }
    }

    private sealed class ScopeOnlyBackend(CopilotEditScope scope) : IExecutionBackend
    {
        public BackendCapability GetCapability() => new("scope fixture", true, true, false, []);

        public Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            scope.ValidateExecution(request);
            throw new ExecutionRefusedException("fixture stopped after validation");
        }
    }
}
