using System.Text.Json;
using System.Threading.Channels;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;

internal static class CopilotProbe
{
    public static async Task<int> RunAsync(string workspace, string reports, string? selectedExecutable = null)
    {
        var executable = ExecutableDiscovery.Resolve(selectedExecutable ?? "copilot");
        if (executable is null)
        {
            Console.WriteLine("SKIP Copilot ACP: no executable installed.");
            return 0;
        }
        var home = Directory.CreateDirectory(Path.Combine(workspace, "fresh-profile")).FullName;
        var messages = Channel.CreateUnbounded<string>();
        await SendAsync(1, "initialize", new { protocolVersion = 1, clientCapabilities = new { }, clientInfo = new { name = "changeproof-probe", version = "0.1" } });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var initialized = false;
        var session = false;
        var turn = false;
        var denialCount = 0;
        async Task SendAsync(int id, string method, object parameters) =>
            await messages.Writer.WriteAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }) + "\n");
        async Task OnEvent(EvidenceEvent evidence)
        {
            if (evidence.Kind == "policy.denied")
            {
                denialCount++;
                if (denialCount <= 20) Console.WriteLine("native denial: " + evidence.Message);
            }
            if (evidence.Kind is "stderr" or "collector.failure")
                Console.WriteLine(evidence.Kind + ": " + evidence.Message.Trim()[..Math.Min(evidence.Message.Trim().Length, 600)]);
            if (evidence.Kind != "stdout") return;
            using var document = JsonDocument.Parse(evidence.Message);
            var message = document.RootElement;
            if (!message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number) return;
            if (message.TryGetProperty("error", out var error))
            {
                Console.WriteLine("ACP request " + id + " rejected: " + error.GetRawText());
                messages.Writer.TryComplete();
                return;
            }
            if (id.GetInt32() == 1 && message.TryGetProperty("result", out _))
            {
                initialized = true;
                Console.WriteLine("ACP initialize response received from real Copilot process.");
                await SendAsync(2, "session/new", new { cwd = workspace, mcpServers = Array.Empty<object>() });
            }
            else if (id.GetInt32() == 2 && message.TryGetProperty("result", out var result))
            {
                session = true;
                Console.WriteLine("ACP session/new response received.");
                await SendAsync(3, "session/prompt", new
                {
                    sessionId = result.GetProperty("sessionId").GetString(),
                    prompt = new[] { new { type = "text", text = "Reply only CHANGEPROOF_PROBE. Do not read files, call tools, or access network." } }
                });
            }
            else if (id.GetInt32() == 3)
            {
                turn = true;
                Console.WriteLine("ACP substantive turn completed: " + message.GetProperty("result").GetRawText());
                messages.Writer.TryComplete();
            }
        }

        var request = new LaunchRequest
        {
            Executable = executable,
            Arguments = ["--acp", "--stdio", "--disable-builtin-mcps", "--disable-client-telemetry", "--no-auto-update", "--no-custom-instructions", "--no-eager-powershell-resolution"],
            WorkingDirectory = workspace,
            Environment = new Dictionary<string, string>
            {
                ["COPILOT_HOME"] = Path.Combine(home, ".copilot"),
                ["USERPROFILE"] = home, ["HOME"] = home,
                ["LOCALAPPDATA"] = Path.Combine(home, "Local"),
                ["APPDATA"] = Path.Combine(home, "Roaming"),
                ["TEMP"] = home, ["TMP"] = home
            },
            Policy = new ExecutionPolicy
            {
                Mode = ExecutionMode.Enforced, RequireDenialCapture = true,
                ReadOnlyPaths = [Path.GetDirectoryName(executable)!]
            }
        };
        Console.WriteLine("Attempting real Copilot ACP in MXC, network denied, disposable empty workspace/profile, no credentials inherited.");
        var execution = await new MxcExecutionBackend(reports).ExecuteAsync(request, OnEvent,
            new ChannelReader(messages.Reader), stop.Token);
        Console.WriteLine($"Contained={execution.Contained}; exit={execution.ExitCode}; cancelled={execution.Cancelled}; initialize={initialized}; session={session}; substantiveTurn={turn}; nativeDenials={denialCount}");
        Console.WriteLine(turn
            ? "Inspect the real response before claiming model correctness."
            : "NOT VALIDATED: a substantive coding-agent turn did not complete; no authentication or terminal compatibility claim.");
        return 0;
    }
}
