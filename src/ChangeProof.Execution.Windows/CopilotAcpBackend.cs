using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ChangeProof.Core;

namespace ChangeProof.Execution.Windows;

public sealed class CopilotAcpBackend(IExecutionBackend inner) : IExecutionBackend
{
    private const string Source = "Copilot ACP (agent-reported, not independent OS evidence)";
    private const string Limitation = "ACP is a line-oriented client, not terminal emulation. Permission requests are denied. Agent messages and end_turn are not proof that a task or model request succeeded.";

    public BackendCapability GetCapability()
    {
        var capability = inner.GetCapability();
        return capability with { Name = capability.Name + " + Copilot ACP", Limitations = [.. capability.Limitations, Limitation] };
    }

    public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
        TextReader? input = null, CancellationToken cancellationToken = default)
    {
        if (request.Arguments.Contains("--port"))
            throw new ArgumentException("The Copilot ACP adapter supports stdio only, not a TCP listener.");
        var arguments = request.Arguments.ToList();
        if (!arguments.Contains("--acp")) arguments.Add("--acp");
        if (!arguments.Contains("--stdio")) arguments.Add("--stdio");
        var messages = Channel.CreateBounded<string>(new BoundedChannelOptions(16)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        using var inputStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sessionReady = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var turns = new ConcurrentDictionary<int, TaskCompletionSource>();
        var nextId = 2;
        var failed = false;
        var completedTurns = 0;

        Task SendAsync(object message) => messages.Writer.WriteAsync(
            JsonSerializer.Serialize(message) + "\n", inputStop.Token).AsTask();

        async Task FailAsync(string message)
        {
            if (!failed)
            {
                failed = true;
                await onEvent(ExecutionSupport.Event("agent.error", Source, Redactor.Redact(message)));
            }
            inputStop.Cancel();
            messages.Writer.TryComplete();
        }

        async Task OnProcessEvent(EvidenceEvent evidence)
        {
            if (evidence.Kind != "stdout")
            {
                await onEvent(evidence);
                return;
            }
            await onEvent(evidence with { Kind = "agent.protocol", Source = Source });
            JsonDocument document;
            try { document = JsonDocument.Parse(evidence.Message); }
            catch (JsonException)
            {
                await FailAsync("Copilot emitted invalid or unsafely redacted ACP JSON; protocol stopped.");
                return;
            }
            using (document)
            {
                var message = document.RootElement;
                if (message.TryGetProperty("method", out var method))
                {
                    if (method.GetString() == "session/request_permission")
                    {
                        await SendAsync(new
                        {
                            jsonrpc = "2.0", id = message.GetProperty("id").Clone(),
                            result = new { outcome = new { outcome = "cancelled" } }
                        });
                        await onEvent(ExecutionSupport.Event("agent.permissionDenied", Source,
                            "An ACP tool permission request was declined by the client. This is not an OS denial record."));
                    }
                    else if (method.GetString() == "session/update")
                    {
                        var update = message.GetProperty("params").GetProperty("update");
                        if (update.GetProperty("sessionUpdate").GetString() == "agent_message_chunk" &&
                            update.TryGetProperty("content", out var content) &&
                            content.GetProperty("type").GetString() == "text")
                        {
                            var text = content.GetProperty("text").GetString() ?? "";
                            await onEvent(ExecutionSupport.Event("stdout", Source, text, evidence.ProcessId));
                            if (text.StartsWith("Error:", StringComparison.Ordinal))
                                await onEvent(ExecutionSupport.Event("agent.error", Source,
                                    "Agent reported an error (unverified agent output): " + text));
                        }
                    }
                    else if (message.TryGetProperty("id", out var unsupportedId))
                    {
                        await SendAsync(new
                        {
                            jsonrpc = "2.0", id = unsupportedId.Clone(),
                            error = new { code = -32601, message = "Client method not supported. No host operation was performed." }
                        });
                        await onEvent(ExecutionSupport.Event("agent.requestRejected", Source,
                            "An unsupported ACP client request was rejected. Host filesystem and terminal operations are not provided."));
                    }
                    // Peer requests may reuse an outstanding prompt's numeric ID.
                    return;
                }
                if (!message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number) return;
                var requestId = id.GetInt32();
                if (message.TryGetProperty("error", out var error))
                {
                    await FailAsync("Copilot ACP request failed: " + error.GetRawText());
                    return;
                }
                if (!message.TryGetProperty("result", out var result)) return;
                if (requestId == 1)
                {
                    if (result.GetProperty("protocolVersion").GetInt32() != 1)
                    {
                        await FailAsync("Copilot negotiated an unsupported ACP protocol version.");
                        return;
                    }
                    if (result.TryGetProperty("agentInfo", out var agentInfo) &&
                        agentInfo.TryGetProperty("version", out var version) &&
                        version.ValueKind == JsonValueKind.String)
                        await onEvent(ExecutionSupport.Event("agent.version", Source,
                            "Protocol-reported Copilot version: " + Redactor.Redact(version.GetString()!)));
                    await SendAsync(new { jsonrpc = "2.0", id = 2, method = "session/new",
                        @params = new { cwd = Path.GetFullPath(request.WorkingDirectory), mcpServers = Array.Empty<object>() } });
                }
                else if (requestId == 2)
                {
                    sessionReady.TrySetResult(result.GetProperty("sessionId").GetString()
                        ?? throw new InvalidDataException("ACP session identifier is missing."));
                    await onEvent(ExecutionSupport.Event("agent.status", Source, "Copilot ACP session ready for a plain-language prompt."));
                }
                else if (turns.TryRemove(requestId, out var turn))
                {
                    Interlocked.Increment(ref completedTurns);
                    await onEvent(ExecutionSupport.Event("agent.status", Source,
                        "ACP turn ended: " + result.GetProperty("stopReason").GetString() + ". Review the actual reply; this is not independent task verification."));
                    turn.TrySetResult();
                }
            }
        }

        async Task SubmitAsync(string sessionId, string prompt)
        {
            if (string.IsNullOrWhiteSpace(prompt)) return;
            var id = Interlocked.Increment(ref nextId);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            turns[id] = completion;
            await SendAsync(new
            {
                jsonrpc = "2.0", id, method = "session/prompt",
                @params = new { sessionId, prompt = new[] { new { type = "text", text = prompt } } }
            });
            await completion.Task.WaitAsync(inputStop.Token);
        }

        async Task ForwardPromptsAsync()
        {
            try
            {
                var sessionId = await sessionReady.Task.WaitAsync(TimeSpan.FromSeconds(30), inputStop.Token);
                if (!string.IsNullOrWhiteSpace(request.Task)) await SubmitAsync(sessionId, request.Task);
                if (input is null) return;
                var prompt = new StringBuilder();
                var buffer = new char[1024];
                int count;
                while ((count = await input.ReadAsync(buffer.AsMemory(), inputStop.Token).AsTask().WaitAsync(inputStop.Token)) > 0)
                {
                    for (var index = 0; index < count; index++)
                    {
                        if (buffer[index] == '\n')
                        {
                            await SubmitAsync(sessionId, prompt.ToString().TrimEnd('\r'));
                            prompt.Clear();
                        }
                        else prompt.Append(buffer[index]);
                        if (prompt.Length > 65_536) throw new InvalidDataException("An ACP prompt exceeded 64 KiB.");
                    }
                }
                if (prompt.Length > 0) await SubmitAsync(sessionId, prompt.ToString());
            }
            catch (OperationCanceledException) when (inputStop.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or TimeoutException)
            {
                await FailAsync("Copilot prompt input failed: " + error.GetType().Name);
            }
            finally { messages.Writer.TryComplete(); }
        }

        await SendAsync(new { jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { protocolVersion = 1, clientCapabilities = new { }, clientInfo = new { name = "changeproof", version = "0.1" } } });
        var prompts = ForwardPromptsAsync();
        ExecutionResult execution;
        try
        {
            execution = await inner.ExecuteAsync(request with { Arguments = arguments }, OnProcessEvent,
                new ProtocolInputReader(messages.Reader), cancellationToken);
            if (!cancellationToken.IsCancellationRequested && (!sessionReady.Task.IsCompletedSuccessfully || turns.Count > 0))
                await FailAsync("The root process exited before the ACP session or outstanding turn completed.");
        }
        finally
        {
            inputStop.Cancel();
            messages.Writer.TryComplete();
            await prompts;
        }
        return execution with { Limitations = [.. execution.Limitations, Limitation,
            $"ACP turns completed: {completedTurns}; these are agent-reported, not independently verified."] };
    }

    private sealed class ProtocolInputReader(ChannelReader<string> reader) : TextReader
    {
        private string pending = "";
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            while (pending.Length == 0)
            {
                if (!await reader.WaitToReadAsync(cancellationToken)) return 0;
                if (reader.TryRead(out var value)) pending = value;
            }
            var count = Math.Min(pending.Length, buffer.Length);
            pending.AsMemory(0, count).CopyTo(buffer);
            pending = pending[count..];
            return count;
        }
    }
}
