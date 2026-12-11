using System.Text.Json;
using System.Threading.Channels;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;

internal static class CopilotProbe
{
    public static async Task<int> RunAsync(string workspace, string reports, string? selectedExecutable = null,
        bool isolatedGui = false, Uri? localEndpoint = null, string? localModel = null, bool enforceLocal = false,
        bool useAdapter = false)
    {
        var executable = ExecutableDiscovery.Resolve(selectedExecutable ?? "copilot");
        if (executable is null)
        {
            Console.WriteLine("SKIP Copilot ACP: no executable installed.");
            return 0;
        }
        var home = Directory.CreateDirectory(Path.Combine(workspace, "fresh-profile")).FullName;
        if (localEndpoint is not null &&
            (localEndpoint.Scheme != "http" || localEndpoint.Host != "127.0.0.1" || string.IsNullOrWhiteSpace(localModel)))
            throw new ArgumentException("Local model probe requires an explicit HTTP 127.0.0.1 endpoint and model identifier.");
        string? providers = null;
        if (localEndpoint is not null)
        {
            providers = Path.Combine(home, "providers.json");
            await File.WriteAllTextAsync(providers, JsonSerializer.Serialize(new
            {
                providers = new[] { new { name = "changeproof-local", type = "openai", baseUrl = localEndpoint.AbsoluteUri.TrimEnd('/') } },
                models = new[] { new { id = "probe", provider = "changeproof-local", wireModel = localModel, maxPromptTokens = 32768, maxOutputTokens = 128 } }
            }));
        }
        var messages = Channel.CreateUnbounded<string>();
        await SendAsync(1, "initialize", new { protocolVersion = 1, clientCapabilities = new { }, clientInfo = new { name = "changeproof-probe", version = "0.1" } });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(localEndpoint is null ? 30 : 120));
        var initialized = false;
        var session = false;
        var turn = false;
        var denialCount = 0;
        var responseText = new System.Text.StringBuilder();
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
            if (useAdapter)
            {
                if (evidence.Kind == "stdout") responseText.Append(evidence.Message);
                if (evidence.Kind is "agent.status" or "agent.error")
                {
                    Console.WriteLine(evidence.Kind + ": " + evidence.Message);
                    if (evidence.Message.StartsWith("Copilot ACP session ready")) initialized = session = true;
                    if (evidence.Message.StartsWith("ACP turn ended")) turn = true;
                }
                return;
            }
            if (evidence.Kind != "stdout") return;
            using var document = JsonDocument.Parse(evidence.Message);
            var message = document.RootElement;
            if (message.TryGetProperty("method", out var method))
            {
                if (method.GetString() == "session/request_permission")
                {
                    await messages.Writer.WriteAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0", id = message.GetProperty("id").Clone(),
                        result = new { outcome = new { outcome = "cancelled" } }
                    }) + "\n");
                    return;
                }
                if (method.GetString() == "session/update")
                {
                    var update = message.GetProperty("params").GetProperty("update");
                    if (update.GetProperty("sessionUpdate").GetString() == "agent_message_chunk" &&
                        update.TryGetProperty("content", out var content) && content.GetProperty("type").GetString() == "text")
                        responseText.Append(content.GetProperty("text").GetString());
                }
            }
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

        var arguments = new List<string> { "--acp", "--stdio", "--disable-builtin-mcps", "--disable-client-telemetry", "--no-auto-update", "--no-custom-instructions", "--no-eager-powershell-resolution", "--available-tools", "view", "--deny-tool", "view", "--deny-tool", "read" };
        if (localEndpoint is not null) arguments.AddRange(["--model", "changeproof-local/probe"]);
        var environment = new Dictionary<string, string>
        {
            ["COPILOT_HOME"] = Path.Combine(home, ".copilot"),
            ["USERPROFILE"] = home, ["HOME"] = home,
            ["LOCALAPPDATA"] = Path.Combine(home, "Local"),
            ["APPDATA"] = Path.Combine(home, "Roaming"),
            ["TEMP"] = home, ["TMP"] = home,
            ["SYSTEMROOT"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            ["COPILOT_OFFLINE"] = "true"
        };
        if (providers is not null) environment["COPILOT_PROVIDERS_CONFIG"] = providers;
        var request = new LaunchRequest
        {
            Executable = executable,
            Arguments = arguments,
            WorkingDirectory = workspace,
            Environment = environment,
            Policy = new ExecutionPolicy
            {
                Mode = localEndpoint is null || enforceLocal ? ExecutionMode.Enforced : ExecutionMode.ObservationOnly,
                RequireDenialCapture = localEndpoint is null || enforceLocal, AllowIsolatedGui = isolatedGui,
                ReadOnlyPaths = [Path.GetDirectoryName(executable)!]
            }
        };
        Console.WriteLine(localEndpoint is null || enforceLocal
            ? "Attempting real Copilot ACP in MXC, network denied, disposable empty workspace/profile, no credentials inherited."
            : "EXPLICIT OBSERVATION-ONLY local-model smoke: no containment or network enforcement. Disposable synthetic workspace/profile; no inherited credentials; all tools denied; offline Copilot uses the selected loopback provider.");
        Console.WriteLine("Explicit isolated-GUI compatibility: " + isolatedGui);
        IExecutionBackend backend = localEndpoint is null || enforceLocal ? new MxcExecutionBackend(reports) : new ObservationOnlyBackend();
        if (useAdapter)
        {
            backend = new CopilotAcpBackend(backend);
            request = request with { Task = "Reply only CHANGEPROOF_PROBE. Do not read files, call tools, or access network." };
        }
        var execution = await backend.ExecuteAsync(request, OnEvent,
            useAdapter ? null : new ChannelReader(messages.Reader), stop.Token);
        var modelReplyVerified = turn && responseText.ToString().Contains("CHANGEPROOF_PROBE", StringComparison.Ordinal);
        Console.WriteLine($"Contained={execution.Contained}; exit={execution.ExitCode}; cancelled={execution.Cancelled}; initialize={initialized}; session={session}; turnResponseReceived={turn}; modelReplyVerified={modelReplyVerified}; nativeDenials={denialCount}");
        if (responseText.Length > 0) Console.WriteLine("Actual local model response: " + responseText);
        Console.WriteLine(modelReplyVerified
            ? "Inspect the real response before claiming model correctness."
            : "NOT VALIDATED: a substantive coding-agent turn did not complete; no authentication or terminal compatibility claim.");
        return 0;
    }
}
