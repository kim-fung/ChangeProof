using System.Text.Json;
using System.Threading.Channels;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;

internal static class CodexProbe
{
    public static async Task<int> RunAsync(string workspace, string reports, string? selectedExecutable, bool isolatedGui = false)
    {
        var executable = ExecutableDiscovery.Resolve(selectedExecutable ?? "codex");
        if (executable is null)
        {
            Console.WriteLine("SKIP Codex app-server: no executable installed.");
            return 0;
        }
        var home = Directory.CreateDirectory(Path.Combine(workspace, "fresh-profile")).FullName;
        var codexHome = Directory.CreateDirectory(Path.Combine(home, ".codex")).FullName;
        var messages = Channel.CreateUnbounded<string>();
        await SendAsync(new { id = 0, method = "initialize", @params = new { clientInfo = new { name = "changeproof_probe", version = "0.1" } } });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var initialized = false;
        var thread = false;
        var substantiveTurn = false;
        var denialCount = 0;
        async Task SendAsync(object message) => await messages.Writer.WriteAsync(JsonSerializer.Serialize(message) + "\n");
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
            if (message.TryGetProperty("error", out var error))
            {
                Console.WriteLine("Codex protocol error: " + error.GetRawText());
                messages.Writer.TryComplete();
                return;
            }
            if (message.TryGetProperty("method", out var method) && method.GetString() == "turn/completed")
            {
                var turn = message.GetProperty("params").GetProperty("turn");
                substantiveTurn = turn.GetProperty("status").GetString() == "completed";
                Console.WriteLine("Codex turn completed status: " + turn.GetRawText());
                messages.Writer.TryComplete();
                return;
            }
            if (!message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number) return;
            if (id.GetInt32() == 0 && message.TryGetProperty("result", out _))
            {
                initialized = true;
                Console.WriteLine("Codex initialize response received from real process.");
                await SendAsync(new { method = "initialized", @params = new { } });
                await SendAsync(new { id = 1, method = "thread/start", @params = new { cwd = workspace, approvalPolicy = "never", sandbox = "read-only" } });
            }
            else if (id.GetInt32() == 1 && message.TryGetProperty("result", out var result))
            {
                thread = true;
                Console.WriteLine("Codex thread/start workspace operation completed.");
                await SendAsync(new
                {
                    id = 2, method = "turn/start",
                    @params = new
                    {
                        threadId = result.GetProperty("thread").GetProperty("id").GetString(),
                        input = new[] { new { type = "text", text = "Reply only CHANGEPROOF_PROBE. Do not read files, call tools, or access network." } }
                    }
                });
            }
            else if (id.GetInt32() == 2)
                Console.WriteLine("Codex turn/start accepted; awaiting real completion.");
        }
        var request = new LaunchRequest
        {
            Executable = executable, Arguments = ["app-server"],
            WorkingDirectory = workspace,
            Environment = new Dictionary<string, string>
            {
                ["CODEX_HOME"] = codexHome, ["USERPROFILE"] = home, ["HOME"] = home,
                ["LOCALAPPDATA"] = Path.Combine(home, "Local"), ["APPDATA"] = Path.Combine(home, "Roaming"),
                ["TEMP"] = home, ["TMP"] = home
            },
            Policy = new ExecutionPolicy
            {
                Mode = ExecutionMode.Enforced, RequireDenialCapture = true, AllowIsolatedGui = isolatedGui,
                ReadOnlyPaths = [Path.GetDirectoryName(executable)!]
            }
        };
        Console.WriteLine("Attempting real Codex app-server in MXC; network denied, disposable empty workspace/profile, no credentials inherited.");
        Console.WriteLine("Explicit isolated-GUI compatibility: " + isolatedGui);
        var execution = await new MxcExecutionBackend(reports).ExecuteAsync(request, OnEvent,
            new ChannelReader(messages.Reader), stop.Token);
        Console.WriteLine($"Contained={execution.Contained}; exit={execution.ExitCode}; cancelled={execution.Cancelled}; initialize={initialized}; thread={thread}; substantiveTurn={substantiveTurn}; nativeDenials={denialCount}");
        Console.WriteLine(substantiveTurn
            ? "Inspect the real response before claiming model correctness."
            : "NOT VALIDATED: authenticated/model-backed conversation did not complete.");
        return 0;
    }
}
