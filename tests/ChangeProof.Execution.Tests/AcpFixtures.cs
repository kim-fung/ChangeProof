using System.Text;
using System.Text.Json;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;

internal static class AcpFixtures
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var fake = new SyntheticAcpProcess();
        var events = new List<EvidenceEvent>();
        var result = await new CopilotAcpBackend(fake).ExecuteAsync(new LaunchRequest
        {
            Executable = "synthetic-only",
            WorkingDirectory = Environment.CurrentDirectory,
            Task = "initial prompt",
            Policy = new ExecutionPolicy { Mode = ExecutionMode.ObservationOnly }
        }, e => { events.Add(e); return Task.CompletedTask; }, new StringReader("follow-up\n"));
        check(result.ExitCode == 0 && !result.Contained, "synthetic ACP initial and subsequent plain prompts complete");
        check(fake.Prompts.SequenceEqual(["initial prompt", "follow-up"]), "synthetic ACP preserves prompt text and turn ordering");
        check(fake.PermissionCancelled, "synthetic ACP client declines tool permission requests");
        check(events.Count(e => e.Kind == "agent.protocol") > 0 &&
            string.Concat(events.Where(e => e.Kind == "stdout").Select(e => e.Message)) == "replyreply",
            "synthetic ACP exposes readable output and separate untrusted protocol evidence");
        check(events.Any(e => e.Kind == "agent.version" && e.Message == "Protocol-reported Copilot version: synthetic-1"),
            "synthetic ACP version explicitly labels protocol provenance");
        events.Clear();
        await new CopilotAcpBackend(new SyntheticAcpProcess { RejectSession = true }).ExecuteAsync(new LaunchRequest
        {
            Executable = "synthetic-only", WorkingDirectory = Environment.CurrentDirectory, Task = "must not run",
            Policy = new ExecutionPolicy { Mode = ExecutionMode.ObservationOnly }
        }, e => { events.Add(e); return Task.CompletedTask; });
        check(events.Any(e => e.Kind == "agent.error"), "synthetic ACP session rejection surfaces agent failure");
    }

    private sealed class SyntheticAcpProcess : IExecutionBackend
    {
        public List<string> Prompts { get; } = [];
        public bool PermissionCancelled { get; private set; }
        public bool RejectSession { get; init; }
        public BackendCapability GetCapability() => new("synthetic ACP test fixture", true, false, false, []);

        public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            if (!request.Arguments.Contains("--acp") || !request.Arguments.Contains("--stdio"))
                throw new Exception("Missing ACP stdio launch flags.");
            async Task EmitAsync(object value) => await onEvent(new EvidenceEvent
            {
                Kind = "stdout", Source = "synthetic ACP fixture (not native evidence)",
                Message = JsonSerializer.Serialize(value) + "\n"
            });
            using (var initialize = await ReadAsync(input!))
                if (initialize.RootElement.GetProperty("method").GetString() != "initialize") throw new Exception("Missing initialize.");
            await EmitAsync(new { id = 1, result = new { protocolVersion = 1, agentInfo = new { version = "synthetic-1" } } });
            using (var session = await ReadAsync(input!))
                if (session.RootElement.GetProperty("method").GetString() != "session/new") throw new Exception("Missing session/new.");
            if (RejectSession)
            {
                await EmitAsync(new { id = 2, error = new { code = -32000, message = "Synthetic authentication required" } });
                return new(0, false, false, []);
            }
            await EmitAsync(new { id = 2, result = new { sessionId = "synthetic-session" } });
            for (var turn = 0; turn < 2; turn++)
            {
                using var prompt = await ReadAsync(input!);
                var root = prompt.RootElement;
                Prompts.Add(root.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()!);
                if (turn == 0)
                {
                    await EmitAsync(new { id = "permission", method = "session/request_permission", @params = new { } });
                    using var permission = await ReadAsync(input!);
                    PermissionCancelled = permission.RootElement.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString() == "cancelled";
                }
                await EmitAsync(new { method = "session/update", @params = new
                {
                    update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "reply" } }
                } });
                await EmitAsync(new { id = root.GetProperty("id").GetInt32(), result = new { stopReason = "end_turn" } });
            }
            return new(0, false, false, []);
        }

        private static async Task<JsonDocument> ReadAsync(TextReader input)
        {
            var line = new StringBuilder();
            var character = new char[1];
            while (await input.ReadAsync(character.AsMemory()) > 0)
            {
                if (character[0] == '\n') break;
                line.Append(character[0]);
            }
            return JsonDocument.Parse(line.ToString());
        }
    }
}
