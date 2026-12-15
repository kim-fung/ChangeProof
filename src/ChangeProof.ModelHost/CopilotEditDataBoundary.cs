using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace ChangeProof.Execution.Windows;

/// <summary>
/// Session-scoped, inert JSON validation, not filesystem authorization or execution containment.
/// The edit definition was observed from @github/copilot-win32-x64 1.0.121.
/// Tool-call/result history envelopes remain synthetic protocol fixtures, not observed native edits.
/// </summary>
internal sealed class CopilotEditDataBoundary
{
    internal const string ObservedToolDefinition = """
        {"type":"function","function":{"name":"edit","description":"Tool for making string replacements in files.\n* Replaces exactly one occurrence of `old_str` with `new_str` in the specified file\n* When called multiple times in a single response, edits are independently made in the order calls are specified\n* The `old_str` parameter must match EXACTLY one or more consecutive lines from the original file\n* If `old_str` is not unique in the file, replacement will not be performed\n* Make sure to include enough context in `old_str` to make it unique\n* Path *MUST* be absolute","parameters":{"type":"object","properties":{"path":{"type":"string","description":"Full absolute path to file to edit. File MUST exist to edit."},"old_str":{"type":"string","description":"The string in the file to replace. Leading and ending whitespaces from file content should be preserved!"},"new_str":{"type":"string","description":"The new string to replace old_str with."}},"required":["path"]}}}
        """;
    private readonly string selectedFile;
    private readonly string capability;
    private readonly object gate = new();
    private readonly JsonElement definition = JsonSerializer.Deserialize<JsonElement>(ObservedToolDefinition);
    private JsonElement[] previousMessages = [];
    private JsonElement? previousAssistant;
    private string? issuedCallId;
    private bool resultSeen;
    private bool awaitingResponse;
    private string? selectedModel;
    private int requests;

    internal (bool ProposalValidated, bool ResultReported) ProtocolEvidence
    {
        get { lock (gate) return (issuedCallId is not null, resultSeen); }
    }

    internal CopilotEditDataBoundary(string selectedAbsoluteFile, string capability)
    {
        // Native edit explicitly requires an absolute path. Relative aliases are never admitted.
        if (string.IsNullOrEmpty(selectedAbsoluteFile) || selectedAbsoluteFile.Length > 240 ||
            !Regex.IsMatch(selectedAbsoluteFile, @"^[A-Za-z]:\\(?:[A-Za-z0-9 _.-]+\\)*[A-Za-z0-9 _.-]+$") ||
            selectedAbsoluteFile.Any(c => char.IsControl(c) || "<>\"|?*".Contains(c)) ||
            selectedAbsoluteFile[2..].Contains(':') ||
            selectedAbsoluteFile.Split('\\').Skip(1).Any(p =>
                p is "." or ".." || p.EndsWith(' ') || p.EndsWith('.') ||
                Regex.IsMatch(p, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase)) ||
            !string.Equals(Path.GetFullPath(selectedAbsoluteFile), selectedAbsoluteFile, StringComparison.Ordinal))
            throw Refused();
        if (string.IsNullOrWhiteSpace(capability) || capability.Length > 256)
            throw Refused();
        selectedFile = selectedAbsoluteFile;
        this.capability = capability;
    }

    internal JsonElement NormalizeRequest(JsonElement root, string model, string capability)
    {
        lock (gate)
        {
            if (awaitingResponse || requests >= 8 || capability != this.capability ||
                string.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(char.IsControl) ||
                (selectedModel is not null && selectedModel != model))
                throw Refused();
            ValidateTree(root, 262_144);
            Fields(root, ["model", "messages", "tools", "temperature", "top_p", "frequency_penalty",
                "presence_penalty", "max_tokens", "stream", "parallel_tool_calls"]);
            if (Text(Required(root, "model"), 256) != model) throw Refused();
            var tools = Required(root, "tools");
            if (tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() != 1 ||
                !Equal(tools[0], definition)) throw Refused();
            foreach (var name in new[] { "temperature", "top_p", "frequency_penalty", "presence_penalty" })
                if (root.TryGetProperty(name, out var number) &&
                    (number.ValueKind != JsonValueKind.Number || !number.TryGetDouble(out var value) ||
                     !double.IsFinite(value))) throw Refused();
            foreach (var name in new[] { "stream", "parallel_tool_calls" })
                if (root.TryGetProperty(name, out var boolean) &&
                    boolean.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Refused();
            var maximum = 1024;
            if (root.TryGetProperty("max_tokens", out var tokens))
            {
                if (tokens.ValueKind != JsonValueKind.Number || !tokens.TryGetInt32(out var count) || count < 1)
                    throw Refused();
                maximum = Math.Min(count, maximum);
            }
            var messages = Required(root, "messages");
            if (messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() is < 1 or > 64)
                throw Refused();
            var normalized = new List<JsonElement>();
            foreach (var message in messages.EnumerateArray())
                normalized.Add(NormalizeMessage(message));
            var consumeResult = ValidateHistory(normalized);
            var output = JsonSerializer.SerializeToElement(new
            {
                model, messages = normalized, tools = new[] { definition }, max_tokens = maximum,
                temperature = 0, stream = false, parallel_tool_calls = false
            });
            previousMessages = normalized.ToArray();
            selectedModel = model;
            requests++;
            awaitingResponse = true;
            if (consumeResult) resultSeen = true;
            return output;
        }
    }

    internal JsonElement NormalizeResponse(JsonElement root)
    {
        lock (gate)
        {
            if (!awaitingResponse) throw Refused();
            ValidateTree(root, 131_072);
            Fields(root, ["id", "object", "created", "model", "choices", "usage", "system_fingerprint"]);
            if (Text(Required(root, "model"), 256) != selectedModel ||
                Text(Required(root, "object"), 32) != "chat.completion") throw Refused();
            if (root.TryGetProperty("id", out var responseId)) Text(responseId, 128);
            if (root.TryGetProperty("created", out var created) &&
                (created.ValueKind != JsonValueKind.Number || !created.TryGetInt64(out _))) throw Refused();
            if (root.TryGetProperty("system_fingerprint", out var fingerprint) && fingerprint.ValueKind != JsonValueKind.Null)
                Text(fingerprint, 128);
            if (root.TryGetProperty("usage", out var usage))
            {
                Fields(usage, ["prompt_tokens", "completion_tokens", "total_tokens",
                    "prompt_tokens_details", "completion_tokens_details"]);
                foreach (var name in new[] { "prompt_tokens", "completion_tokens", "total_tokens" })
                    if (usage.TryGetProperty(name, out var count)) TokenCount(count);
                ValidateTokenDetails(usage, "prompt_tokens_details", "cached_tokens", "prompt_tokens");
                ValidateTokenDetails(usage, "completion_tokens_details", "reasoning_tokens", "completion_tokens");
            }
            var choices = Required(root, "choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() != 1) throw Refused();
            var choice = choices[0];
            Fields(choice, ["index", "message", "finish_reason", "logprobs"]);
            if (choice.TryGetProperty("logprobs", out var logprobs) && logprobs.ValueKind != JsonValueKind.Null)
                throw Refused();
            var choiceIndex = Required(choice, "index");
            if (choiceIndex.ValueKind != JsonValueKind.Number ||
                !choiceIndex.TryGetInt32(out var index) || index != 0) throw Refused();
            var message = NormalizeResponseMessage(Required(choice, "message"));
            if (Text(Required(message, "role"), 16) != "assistant") throw Refused();
            var hasCall = message.TryGetProperty("tool_calls", out var calls);
            var finish = Text(Required(choice, "finish_reason"), 32);
            if (hasCall ? finish != "tool_calls" || issuedCallId is not null : finish != "stop")
                throw Refused();
            var output = JsonSerializer.SerializeToElement(new
            {
                id = "validated-edit-data-" + requests, @object = "chat.completion", created = 0,
                model = selectedModel,
                choices = new[] { new { index = 0, message, finish_reason = finish } }
            });
            previousAssistant = message;
            if (hasCall) issuedCallId = calls[0].GetProperty("id").GetString();
            awaitingResponse = false;
            return output;
        }
    }

    private JsonElement NormalizeResponseMessage(JsonElement message)
    {
        Fields(message, ["role", "content", "tool_calls", "reasoning_content", "refusal"]);
        if (message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind != JsonValueKind.Null)
            throw Refused();
        if (message.TryGetProperty("reasoning_content", out var reasoning) &&
            !string.IsNullOrWhiteSpace(Text(reasoning, 1024)))
            throw Refused();
        var core = new Dictionary<string, JsonElement>();
        foreach (var name in new[] { "role", "content", "tool_calls" })
            if (message.TryGetProperty(name, out var value)) core.Add(name, value);
        return NormalizeMessage(JsonSerializer.SerializeToElement(core));
    }

    private static int TokenCount(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count is >= 0 and <= 1_000_000
            ? count : throw Refused();

    private static void ValidateTokenDetails(JsonElement usage, string detailsName, string countName, string parentName)
    {
        if (!usage.TryGetProperty(detailsName, out var details)) return;
        Fields(details, [countName]);
        if (TokenCount(Required(details, countName)) > TokenCount(Required(usage, parentName)))
            throw Refused();
    }

    private JsonElement NormalizeMessage(JsonElement message)
    {
        var role = Text(Required(message, "role"), 16);
        if (role == "assistant")
        {
            Fields(message, ["role", "content", "tool_calls"]);
            var content = message.TryGetProperty("content", out var value) && value.ValueKind != JsonValueKind.Null
                ? Text(value, 65_536) : null;
            if (!message.TryGetProperty("tool_calls", out var calls))
            {
                if (content is null) throw Refused();
                return JsonSerializer.SerializeToElement(new { role, content });
            }
            if (content is not null && (content.Length > 1024 || !string.IsNullOrWhiteSpace(content)))
                throw Refused();
            if (calls.ValueKind != JsonValueKind.Array || calls.GetArrayLength() != 1) throw Refused();
            var call = calls[0];
            Fields(call, ["id", "type", "function"]);
            var id = Text(Required(call, "id"), 128);
            if (!Regex.IsMatch(id, @"^[A-Za-z0-9_-]{1,128}$") ||
                Text(Required(call, "type"), 16) != "function") throw Refused();
            var function = Required(call, "function");
            Fields(function, ["name", "arguments"]);
            if (Text(Required(function, "name"), 16) != "edit") throw Refused();
            var arguments = Text(Required(function, "arguments"), 100_000);
            JsonElement args;
            try { args = JsonSerializer.Deserialize<JsonElement>(arguments); }
            catch (JsonException) { throw Refused(); }
            ValidateTree(args, 100_000);
            Fields(args, ["path", "old_str", "new_str"]);
            if (Text(Required(args, "path"), 240) != selectedFile) throw Refused();
            var oldText = Text(Required(args, "old_str"), 32_768);
            var newText = Text(Required(args, "new_str"), 32_768);
            if (oldText.Length == 0) throw Refused();
            return JsonSerializer.SerializeToElement(new
            {
                role, content = (string?)null, tool_calls = new[] { new
                {
                    id, type = "function", function = new
                    {
                        name = "edit", arguments = JsonSerializer.Serialize(new
                        { path = selectedFile, old_str = oldText, new_str = newText })
                    }
                } }
            });
        }
        if (role == "tool")
        {
            Fields(message, ["role", "content", "tool_call_id"]);
            return JsonSerializer.SerializeToElement(new
            {
                role, content = Text(Required(message, "content"), 32_768),
                tool_call_id = Text(Required(message, "tool_call_id"), 128)
            });
        }
        if (role is not ("user" or "system")) throw Refused();
        Fields(message, ["role", "content"]);
        return JsonSerializer.SerializeToElement(new { role, content = Text(Required(message, "content"), 65_536) });
    }

    private bool ValidateHistory(List<JsonElement> messages)
    {
        var position = 0;
        foreach (var previous in previousMessages)
            if (position >= messages.Count || !Equal(previous, messages[position++])) throw Refused();
        var consumeResult = false;
        if (previousAssistant is { } assistant)
        {
            if (position >= messages.Count || !Equal(assistant, messages[position++])) throw Refused();
            if (assistant.TryGetProperty("tool_calls", out _))
            {
                if (resultSeen || position >= messages.Count) throw Refused();
                var result = messages[position++];
                if (result.GetProperty("role").GetString() != "tool" ||
                    !result.TryGetProperty("tool_call_id", out var id) || id.GetString() != issuedCallId)
                    throw Refused();
                consumeResult = true;
            }
        }
        for (; position < messages.Count; position++)
            if (messages[position].GetProperty("role").GetString() is not ("user" or "system")) throw Refused();
        return consumeResult;
    }

    private void ValidateTree(JsonElement root, int maximum)
    {
        if (Encoding.UTF8.GetByteCount(root.GetRawText()) > maximum) throw Refused();
        Visit(root, 0);
    }

    private void Visit(JsonElement value, int depth)
    {
        if (depth > 20) throw Refused();
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name) || ContainsCapability(property.Name)) throw Refused();
                Visit(property.Value, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() > 128) throw Refused();
            foreach (var item in value.EnumerateArray()) Visit(item, depth + 1);
        }
        else if (value.ValueKind == JsonValueKind.String && ContainsCapability(value.GetString()!))
            throw Refused();
    }

    private bool ContainsCapability(string text) => text.Contains(capability, StringComparison.OrdinalIgnoreCase);
    private static string Text(JsonElement value, int maximum)
    {
        if (value.ValueKind != JsonValueKind.String) throw Refused();
        var text = value.GetString()!;
        if (text.Length > maximum || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw Refused();
        return text;
    }

    private static JsonElement Required(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? value : throw Refused();

    private static void Fields(JsonElement root, string[] allowed)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal))) throw Refused();
    }

    private static bool Equal(JsonElement left, JsonElement right) => JsonElement.DeepEquals(left, right);
    private static InvalidDataException Refused() => new("Copilot edit DATA contract refused.");
}
