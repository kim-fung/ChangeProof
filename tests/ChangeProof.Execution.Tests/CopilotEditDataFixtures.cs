using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChangeProof.Execution.Windows;
using Microsoft.AspNetCore.Http;

/// <summary>
/// Harmless synthetic JSON DATA fixtures, not a model task, native edit execution, or containment proof.
/// Definition observed from pinned native 1.0.121; tool-call/result envelopes are synthetic protocol cases.
/// No file access, model endpoint, RPC, or host callbacks are performed by the validator.
/// </summary>
internal static class CopilotEditDataFixtures
{
    private const string Selected = @"C:\synthetic-workspace\selected-edit.txt";
    private const string Capability = "SYNTHETIC-CAPABILITY-NOT-A-CREDENTIAL";
    private const string Model = "selected-local";

    public static async Task RunAsync(Action<bool, string> check)
    {
        JsonObject Request() => new()
        {
            ["model"] = Model, ["messages"] = new JsonArray(new JsonObject
            { ["role"] = "user", ["content"] = "Synthetic JSON only; replace harmless text." }),
            ["tools"] = new JsonArray(JsonNode.Parse(CopilotEditDataBoundary.ObservedToolDefinition)),
            ["max_tokens"] = 99999, ["stream"] = true
        };
        JsonObject Response(bool edit = false, string path = Selected, string id = "call_synthetic_1") =>
            new()
            {
                ["id"] = "synthetic-only", ["object"] = "chat.completion", ["model"] = Model,
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0, ["finish_reason"] = edit ? "tool_calls" : "stop",
                    ["message"] = edit
                        ? new JsonObject
                        {
                            ["role"] = "assistant", ["content"] = null,
                            ["tool_calls"] = new JsonArray(new JsonObject
                            {
                                ["id"] = id, ["type"] = "function",
                                ["function"] = new JsonObject
                                {
                                    ["name"] = "edit", ["arguments"] = JsonSerializer.Serialize(new
                                    { path, old_str = "harmless original", new_str = "harmless replacement" })
                                }
                            })
                        }
                        : new JsonObject { ["role"] = "assistant", ["content"] = "SYNTHETIC_ONLY" }
                })
            };
        JsonElement Element(JsonNode node) => JsonSerializer.SerializeToElement(node);
        JsonObject FoundryResponse(bool edit = true, string id = "call_synthetic_1")
        {
            var response = Response(edit, id: id);
            response["usage"] = new JsonObject
            {
                ["completion_tokens"] = 69, ["prompt_tokens"] = 603, ["total_tokens"] = 672,
                ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 1 },
                ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = 0 }
            };
            response["choices"]![0]!["logprobs"] = null;
            var message = response["choices"]![0]!["message"]!;
            message["reasoning_content"] = "\n";
            message["refusal"] = null;
            message["content"] = edit ? "\n" : "SYNTHETIC_ONLY";
            return response;
        }
        CopilotEditDataBoundary Boundary() => new(Selected, Capability);
        void Reject(Action operation, string description)
        {
            try { operation(); }
            catch (InvalidDataException) { check(true, description); return; }
            throw new Exception("Invalid DATA accepted: " + description);
        }
        JsonElement Admit(CopilotEditDataBoundary boundary, JsonObject request) =>
            boundary.NormalizeRequest(Element(request), Model, Capability);

        var textBoundary = Boundary();
        var request = Request();
        var normalized = Admit(textBoundary, request);
        check(normalized.GetProperty("model").GetString() == Model &&
            normalized.GetProperty("max_tokens").GetInt32() == 1024 &&
            normalized.GetProperty("temperature").GetInt32() == 0 &&
            !normalized.GetProperty("stream").GetBoolean() &&
            !normalized.GetProperty("parallel_tool_calls").GetBoolean() &&
            normalized.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString() == "edit" &&
            !normalized.GetRawText().Contains(Capability),
            "synthetic DATA reconstructs fixed model, buffered bounded output and one observed native edit definition");
        var text = textBoundary.NormalizeResponse(Element(Response()));
        check(textBoundary.ProtocolEvidence == (false, false), "text-only response is not a proposal or result");
        check(text.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() == "SYNTHETIC_ONLY",
            "synthetic DATA accepts bounded text response without invoking a tool");
        var textEvents = LocalModelBridge.EncodeEditorEvents(text).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        using (var first = JsonDocument.Parse(textEvents[0]["data: ".Length..]))
            check(textEvents.Length == 3 && textEvents[2] == "data: [DONE]" &&
                first.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("content").GetString() == "SYNTHETIC_ONLY",
                "validated synthetic text is encoded as bounded standard SSE data, not a raw upstream stream");
        Reject(() => textBoundary.NormalizeResponse(Element(Response())), "unsolicited or replayed response rejected");

        foreach (var mutate in new Action<JsonObject>[]
        {
            r => r["model"] = "unselected",
            r => r["base_url"] = "http://127.0.0.1:9/v1",
            r => r["metadata"] = new JsonObject(),
            r => r["max_tokens"] = "unbounded",
            r => r["messages"]![0]!["content"] = Capability.ToLowerInvariant(),
            r => r["messages"]![0]!["content"] = new string('x', 65537),
            r => r["messages"]![0]!["content"] = new JsonArray(new JsonObject { ["type"] = "image_url" }),
            r => r["messages"]![0]!["role"] = "tool",
            r => r["tools"]![0]!["function"]!["name"] = "shell",
            r => r["tools"]![0]!["function"]!["parameters"]!["additionalProperties"] = false,
            r => ((JsonArray)r["tools"]!).Add(r["tools"]![0]!.DeepClone())
        })
        {
            var invalid = Request();
            mutate(invalid);
            Reject(() => Admit(Boundary(), invalid), "unselected/malformed/extra request DATA rejected");
        }
        using (var duplicate = JsonDocument.Parse(
            """{"model":"selected-local","model":"selected-local","messages":[],"tools":[]}"""))
            Reject(() => Boundary().NormalizeRequest(duplicate.RootElement, Model, Capability),
                "duplicate JSON properties rejected");
        Reject(() => Boundary().NormalizeRequest(Element(Request()), Model, "wrong-session"),
            "mismatched session capability rejected");
        foreach (var path in new[]
        {
            "selected-edit.txt", @"C:\synthetic-workspace\other.txt",
            @"C:\synthetic-workspace\..\selected-edit.txt", @"C:\synthetic-workspace\selected-edit.txt:stream",
            @"\\server\share\selected-edit.txt", @"C:\synthetic-workspace\*.txt",
            @"C:\synthetic-workspace\selected-edit.txt.", @"C:\SYNTHETIC-WORKSPACE\selected-edit.txt"
        })
        {
            var boundary = Boundary();
            Admit(boundary, Request());
            Reject(() => boundary.NormalizeResponse(Element(Response(true, path))),
                "non-exact/unselected/ambiguous edit destination rejected");
        }
        foreach (var mutate in new Action<JsonObject>[]
        {
            r => r["model"] = "other",
            r => r["destination"] = "elsewhere",
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["name"] = "shell",
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"] = "{}",
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"] =
                JsonSerializer.Serialize(new { path = Selected, old_str = new string('x', 32769), new_str = "x" }),
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"] =
                """{"path":"C:\\synthetic-workspace\\selected-edit.txt","old_str":"x","old_str":"x","new_str":"y"}""",
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"] =
                JsonSerializer.Serialize(new { path = Selected, old_str = "", new_str = "x" }),
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"] =
                JsonSerializer.Serialize(new { path = Selected, old_str = "x", new_str = Capability }),
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"] =
                JsonSerializer.Serialize(new { path = Selected, old_str = "x", new_str = "y", command = "no" }),
            r => ((JsonArray)r["choices"]![0]!["message"]!["tool_calls"]!).Add(
                r["choices"]![0]!["message"]!["tool_calls"]![0]!.DeepClone()),
            r => r["choices"]![0]!["finish_reason"] = "stop",
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["id"] = "../invalid"
        })
        {
            var boundary = Boundary();
            Admit(boundary, Request());
            var invalid = Response(true);
            mutate(invalid);
            Reject(() => boundary.NormalizeResponse(Element(invalid)), "malformed/extra response DATA rejected");
        }

        var session = Boundary();
        var initial = Request();
        Admit(session, initial);
        Reject(() => Admit(session, initial), "concurrent request before response rejected");
        var call = session.NormalizeResponse(Element(FoundryResponse()));
        var editEvents = LocalModelBridge.EncodeEditorEvents(call).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        using (var first = JsonDocument.Parse(editEvents[0]["data: ".Length..]))
        using (var last = JsonDocument.Parse(editEvents[1]["data: ".Length..]))
        {
            var delta = first.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls");
            check(delta.GetArrayLength() == 1 && delta[0].GetProperty("index").GetInt32() == 0 &&
                delta[0].GetProperty("function").GetProperty("name").GetString() == "edit" &&
                last.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString() == "tool_calls" &&
                editEvents[2] == "data: [DONE]",
                "validated synthetic edit DATA alone is encoded into one indexed SSE call and terminal frame");
        }
        var continuation = Request();
        ((JsonArray)continuation["messages"]!).Add(JsonNode.Parse(
            call.GetProperty("choices")[0].GetProperty("message").GetRawText()));
        ((JsonArray)continuation["messages"]!).Add(new JsonObject
        {
            ["role"] = "tool", ["tool_call_id"] = "call_synthetic_1",
            ["content"] = "Synthetic result DATA; no file or native editor was invoked."
        });
        var wrongId = (JsonObject)continuation.DeepClone();
        wrongId["messages"]![2]!["tool_call_id"] = "other";
        Reject(() => Admit(session, wrongId), "tool result must match returned call ID");
        check(session.ProtocolEvidence == (true, false), "a validated proposal and wrong result do not count as a matching result");
        var tampered = (JsonObject)continuation.DeepClone();
        tampered["messages"]![0]!["content"] = "Changed prefix";
        Reject(() => Admit(session, tampered), "history prefix mutation rejected");
        Admit(session, continuation);
        check(session.ProtocolEvidence == (true, true), "matching history is recorded separately from proposal validation");
        Reject(() => session.NormalizeResponse(Element(FoundryResponse(id: "call_synthetic_2"))),
            "second edit call in session rejected even with a fresh ID");
        var final = session.NormalizeResponse(Element(FoundryResponse(false)));
        var replay = (JsonObject)continuation.DeepClone();
        ((JsonArray)replay["messages"]!).Add(JsonNode.Parse(
            final.GetProperty("choices")[0].GetProperty("message").GetRawText()));
        ((JsonArray)replay["messages"]!).Add(continuation["messages"]![1]!.DeepClone());
        ((JsonArray)replay["messages"]!).Add(continuation["messages"]![2]!.DeepClone());
        Reject(() => Admit(session, replay), "returned edit and result history cannot be replayed");
        check(true, "synthetic one-edit session admits exact issued history/result; no filesystem or host action occurred");
        foreach (var path in new[] { @"C:\synthetic-workspace\CON.txt",
                     @"C:\synthetic-workspace\a;b.txt", @"C:\synthetic-workspace\..\selected-edit.txt" })
            Reject(() => new CopilotEditDataBoundary(path, Capability),
                "constructor rejects reserved, metacharacter and noncanonical selected paths");

        var boundedSession = Boundary();
        var boundedRequest = Request();
        for (var turn = 0; turn < 8; turn++)
        {
            Admit(boundedSession, boundedRequest);
            var reply = boundedSession.NormalizeResponse(Element(Response()));
            ((JsonArray)boundedRequest["messages"]!).Add(JsonNode.Parse(
                reply.GetProperty("choices")[0].GetProperty("message").GetRawText()));
        }
        Reject(() => Admit(boundedSession, boundedRequest), "session completion budget is bounded");

        foreach (var whitespace in new[] { "", "\n", " \t\r\n", new string(' ', 1024) })
        {
            var boundary = Boundary();
            Admit(boundary, Request());
            var observedShape = FoundryResponse();
            observedShape["choices"]![0]!["message"]!["reasoning_content"] = whitespace;
            observedShape["choices"]![0]!["message"]!["content"] = whitespace;
            var accepted = boundary.NormalizeResponse(Element(observedShape));
            var message = accepted.GetProperty("choices")[0].GetProperty("message");
            check(!accepted.TryGetProperty("usage", out _) &&
                !accepted.GetProperty("choices")[0].TryGetProperty("logprobs", out _) &&
                !message.TryGetProperty("reasoning_content", out _) && !message.TryGetProperty("refusal", out _) &&
                message.GetProperty("content").ValueKind == JsonValueKind.Null &&
                message.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString() == "edit",
                "observed Foundry envelope with synthetic edit text discards only validated inert metadata and whitespace");
        }
        var maximumMetadata = FoundryResponse();
        maximumMetadata["usage"]!["prompt_tokens"] = 1_000_000;
        maximumMetadata["usage"]!["completion_tokens"] = 0;
        maximumMetadata["usage"]!["total_tokens"] = 1_000_000;
        maximumMetadata["usage"]!["prompt_tokens_details"]!["cached_tokens"] = 1_000_000;
        maximumMetadata["usage"]!["completion_tokens_details"]!["reasoning_tokens"] = 0;
        var maximumBoundary = Boundary();
        Admit(maximumBoundary, Request());
        check(!maximumBoundary.NormalizeResponse(Element(maximumMetadata)).TryGetProperty("usage", out _),
            "inert integer token metadata accepts its exact inclusive bound and is discarded");
        foreach (var streaming in new[] { false, true })
        {
            var boundary = Boundary();
            Admit(boundary, Request());
            using var upstream = new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(FoundryResponse().ToJsonString(), Encoding.UTF8, "application/json") };
            using var output = new MemoryStream();
            var context = new DefaultHttpContext();
            context.Response.Body = output;
            await LocalModelBridge.WriteEditorResponseAsync(context.Response, upstream, boundary, streaming, CancellationToken.None);
            var emitted = Encoding.UTF8.GetString(output.ToArray());
            check(!emitted.Contains("reasoning_content", StringComparison.Ordinal) &&
                !emitted.Contains("refusal", StringComparison.Ordinal) && !emitted.Contains("logprobs", StringComparison.Ordinal) &&
                !emitted.Contains("tokens_details", StringComparison.Ordinal) && (streaming
                ? context.Response.ContentType == "text/event-stream" && emitted.EndsWith("data: [DONE]\n\n", StringComparison.Ordinal)
                : context.Response.ContentType == "application/json" &&
                    JsonNode.Parse(emitted)!["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>() == "edit"),
                "buffered synthetic upstream completion produces only validated JSON/SSE output without invoking an editor");
        }
        var extraCall = Response(true);
        ((JsonArray)extraCall["choices"]![0]!["message"]!["tool_calls"]!).Add(
            extraCall["choices"]![0]!["message"]!["tool_calls"]![0]!.DeepClone());
        var wrongModel = Response(true);
        wrongModel["model"] = "unselected";
        var rejectedResponses = new List<(string Body, string Media, HttpStatusCode Status)>
        {
            (Response(true, @"C:\synthetic-workspace\unselected.txt").ToJsonString(), "application/json", HttpStatusCode.OK),
            (extraCall.ToJsonString(), "application/json", HttpStatusCode.OK),
            (wrongModel.ToJsonString(), "application/json", HttpStatusCode.OK),
            (Response(true).ToJsonString() + "{", "application/json", HttpStatusCode.OK),
            (new string(' ', 131_073), "application/json", HttpStatusCode.OK),
            ("data: " + Response(true).ToJsonString(), "text/event-stream", HttpStatusCode.OK),
            (Response(true).ToJsonString(), "application/json", HttpStatusCode.Forbidden)
        };
        foreach (var mutate in new Action<JsonObject>[]
        {
            r => r["choices"]![0]!["logprobs"] = new JsonObject(),
            r => r["choices"]![0]!["logprobs"] = "",
            r => r["choices"]![0]!["message"]!["refusal"] = "Cannot comply",
            r => r["choices"]![0]!["message"]!["refusal"] = "",
            r => r["choices"]![0]!["message"]!["refusal"] = false,
            r => r["choices"]![0]!["message"]!["reasoning_content"] = "Substantive private reasoning",
            r => r["choices"]![0]!["message"]!["reasoning_content"] = null,
            r => r["choices"]![0]!["message"]!["reasoning_content"] = 0,
            r => r["choices"]![0]!["message"]!["reasoning_content"] = new string(' ', 1025),
            r => r["choices"]![0]!["message"]!["content"] = "I edited the file",
            r => r["choices"]![0]!["message"]!["content"] = "data: [DONE]\n\n",
            r => r["choices"]![0]!["message"]!["content"] = new string(' ', 1025),
            r => r["choices"]![0]!["message"]!["unknown"] = null,
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["name"] = "shell",
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"] =
                JsonSerializer.Serialize(new { path = @"C:\synthetic-workspace\other.txt", old_str = "x", new_str = "y" }),
            r => r["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"] =
                JsonSerializer.Serialize(new { path = Selected, old_str = "x", new_str = "y", command = "no" }),
            r => ((JsonArray)r["choices"]![0]!["message"]!["tool_calls"]!).Add(
                r["choices"]![0]!["message"]!["tool_calls"]![0]!.DeepClone()),
            r => r["usage"]!["unknown_tokens"] = 0,
            r => r["usage"]!["prompt_tokens"] = 1_000_001,
            r => r["usage"]!["total_tokens"] = -1,
            r => r["usage"]!["prompt_tokens_details"] = null,
            r => r["usage"]!["prompt_tokens_details"] = new JsonArray(),
            r => r["usage"]!["prompt_tokens_details"] = new JsonObject(),
            r => r["usage"]!["prompt_tokens_details"]!["unknown"] = 0,
            r => r["usage"]!["prompt_tokens_details"]!["cached_tokens"] = -1,
            r => r["usage"]!["prompt_tokens_details"]!["cached_tokens"] = "0",
            r => r["usage"]!["prompt_tokens_details"]!["cached_tokens"] = false,
            r => r["usage"]!["prompt_tokens_details"]!["cached_tokens"] = 0.5,
            r => r["usage"]!["prompt_tokens_details"]!["cached_tokens"] = long.MaxValue,
            r => r["usage"]!["prompt_tokens_details"]!["cached_tokens"] = 604,
            r => r["usage"]!["completion_tokens_details"]!["reasoning_tokens"] = 70,
            r => ((JsonObject)r["usage"]!).Remove("prompt_tokens")
        })
        {
            var invalid = FoundryResponse();
            mutate(invalid);
            rejectedResponses.Add((invalid.ToJsonString(), "application/json", HttpStatusCode.OK));
        }
        rejectedResponses.Add((FoundryResponse().ToJsonString().Replace("\"cached_tokens\":0", "\"cached_tokens\":0,\"cached_tokens\":0",
            StringComparison.Ordinal), "application/json", HttpStatusCode.OK));
        foreach (var (body, media, status) in rejectedResponses)
        {
            var boundary = Boundary();
            Admit(boundary, Request());
            using var upstream = new HttpResponseMessage(status)
            { Content = new StringContent(body, Encoding.UTF8, media) };
            using var output = new MemoryStream();
            var context = new DefaultHttpContext();
            context.Response.Body = output;
            try
            {
                await LocalModelBridge.WriteEditorResponseAsync(context.Response, upstream, boundary, true, CancellationToken.None);
                throw new Exception("Disallowed synthetic model response was forwarded.");
            }
            catch (HttpRequestException)
            {
                check(output.Length == 0,
                    "invalid/unselected/extra/oversized/non-JSON/unsuccessful synthetic upstream response releases zero bytes");
            }
        }
    }
}
