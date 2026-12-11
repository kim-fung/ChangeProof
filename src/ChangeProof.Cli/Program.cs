using System.Text.Json;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;

return await Cli.RunAsync(args);

internal static class Cli
{
    public static async Task<int> RunAsync(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
            {
                Console.WriteLine("""
                    ChangeProof — evidence-backed execution receipts

                    run [--workspace PATH] [--agent NAME] [--observation-only] [--task TEXT] -- EXECUTABLE [ARGS...]
                    sessions list [--search TEXT]
                    sessions delete ID
                    sessions prune --days DAYS
                    inspect ID
                    export ID --format json|markdown [--output FILE] --confirm-sensitive-export
                    doctor

                    Global: --storage PATH (before --). Default: local application data\ChangeProof.
                    Run policy: --read-only PATH, --writable PATH, --deny PATH (repeatable),
                    --env NAME (explicitly forward a host environment variable), --allow-network,
                    --require-denial-capture. Unsupported policy requirements refuse execution.
                    Enforced containment is the default. No silent fallback is performed.
                    Observation-only runs are NOT sandboxed. Agent network behavior is independent.
                    Exports may contain sensitive evidence despite best-effort redaction; explicit confirmation is required.
                    Agent names: claude, codex, copilot, opencode; custom mappings: agents.json in storage root.
                    """);
                return 0;
            }
            var separator = Array.IndexOf(args, "--");
            var options = separator < 0 ? args : args[..separator];
            var commandArgs = separator < 0 ? [] : args[(separator + 1)..];
            string? Option(string name)
            {
                var indices = options.Select((v, i) => (v, i)).Where(p => p.v == name).ToArray();
                if (indices.Length > 1) throw new ArgumentException($"Duplicate option: {name}");
                if (indices.Length == 0) return null;
                var index = indices[0].i;
                if (index + 1 >= options.Length || options[index + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing value for {name}");
                return options[index + 1];
            }
            string[] Values(string name) => options.Select((v, i) => (v, i)).Where(p => p.v == name)
                .Select(p => p.i + 1 < options.Length && !options[p.i + 1].StartsWith("--", StringComparison.Ordinal)
                    ? options[p.i + 1] : throw new ArgumentException($"Missing value for {name}")).ToArray();
            var root = Option("--storage") ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChangeProof");
            var store = new SessionStore(root);
            var ct = cancellation.Token;
            switch (args[0])
            {
                case "doctor":
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        observation = new ObservationOnlyBackend().GetCapability(),
                        mxc = new MxcExecutionBackend().GetCapability(),
                        localAnalysis = "Optional loopback Foundry-compatible endpoint; no model required",
                        storage = "Local SQLite; observation-only agents are not prevented from accessing host data"
                    }, ReceiptJson.Options));
                    return 0;
                case "sessions" when args.Length > 1 && args[1] == "list":
                    Console.WriteLine(JsonSerializer.Serialize(await store.ListAsync(Option("--search"), ct), ReceiptJson.Options));
                    return 0;
                case "sessions" when args.Length > 2 && args[1] == "delete":
                    await store.DeleteAsync(args[2], ct);
                    return 0;
                case "sessions" when args.Length > 1 && args[1] == "prune":
                    if (!int.TryParse(Option("--days"), out var days) || days < 1)
                        throw new ArgumentException("--days must be a positive integer.");
                    Console.WriteLine(await store.ApplyRetentionAsync(days, ct));
                    return 0;
                case "inspect" when args.Length > 1:
                    Console.WriteLine(ReceiptExporter.ToJson(await RequiredReceipt(store, args[1], ct)));
                    return 0;
                case "export" when args.Length > 1:
                    if (!options.Contains("--confirm-sensitive-export"))
                        throw new ArgumentException("Review with inspect first, then supply --confirm-sensitive-export.");
                    var receipt = await RequiredReceipt(store, args[1], ct);
                    var content = (Option("--format") ?? "json") switch
                    {
                        "json" => ReceiptExporter.ToJson(receipt),
                        "markdown" => ReceiptExporter.ToMarkdown(receipt),
                        _ => throw new ArgumentException("Format must be json or markdown.")
                    };
                    if (Option("--output") is { } output)
                    {
                        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
                        await using var writer = new StreamWriter(file);
                        await writer.WriteAsync(content.AsMemory(), ct);
                    }
                    else Console.WriteLine(content);
                    return 0;
                case "run":
                    var observationOnly = options.Contains("--observation-only");
                    IExecutionBackend backend = observationOnly ? new ObservationOnlyBackend() : new MxcExecutionBackend();
                    var agent = Option("--agent");
                    var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        { ["claude"] = "claude", ["codex"] = "codex", ["copilot"] = "copilot", ["opencode"] = "opencode" };
                    var config = Path.Combine(root, "agents.json");
                    if (agent is not null && File.Exists(config))
                    {
                        var custom = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(config, ct))
                            ?? throw new InvalidDataException("agents.json must contain a name-to-executable JSON object.");
                        foreach (var pair in custom) mappings[pair.Key] = pair.Value;
                    }
                    if (agent is not null && commandArgs.Length > 0) throw new ArgumentException("Use --agent or a custom command, not both.");
                    var executable = agent is not null
                        ? mappings.GetValueOrDefault(agent) ?? throw new ArgumentException("Unknown agent integration.")
                        : commandArgs.FirstOrDefault() ?? throw new ArgumentException("Supply --agent NAME or -- EXECUTABLE [ARGS].");
                    var launch = new LaunchRequest
                    {
                        Executable = executable, Arguments = agent is null ? commandArgs.Skip(1).ToArray() : [],
                        WorkingDirectory = Option("--workspace") ?? Directory.GetCurrentDirectory(), Task = Option("--task"),
                        Environment = Values("--env").Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(
                            name => name, name => Environment.GetEnvironmentVariable(name)
                                ?? throw new ArgumentException($"Environment variable is not set: {name}")),
                        Policy = new() { Mode = observationOnly ? ExecutionMode.ObservationOnly : ExecutionMode.Enforced,
                            AllowNetwork = options.Contains("--allow-network"), RequireDenialCapture = options.Contains("--require-denial-capture"),
                            ReadOnlyPaths = Values("--read-only"), WritablePaths = Values("--writable"), DeniedPaths = Values("--deny") }
                    };
                    ILocalAnalyzer? analyzer = null;
                    if (Option("--model-endpoint") is { } endpoint)
                        analyzer = new FoundryLocalAnalyzer(new Uri(endpoint), Option("--model") ?? throw new ArgumentException("--model is required."));
                    var result = await new SessionService(store, backend, analyzer).RunAsync(launch, e =>
                    {
                        Console.Error.WriteLine($"[{e.Kind}] {e.Message}");
                        return Task.CompletedTask;
                    }, Console.In, ct);
                    Console.WriteLine(ReceiptExporter.ToJson(result));
                    return result.Status == SessionStatus.Completed ? 0 : result.Status == SessionStatus.Refused ? 3 : 1;
                default: throw new ArgumentException("Unknown or incomplete command. Use --help.");
            }
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 130; }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        { Console.Error.WriteLine(Redactor.Redact(ex.Message)); return 2; }
    }

    private static async Task<SessionReceipt> RequiredReceipt(SessionStore store, string id, CancellationToken ct) =>
        await store.GetAsync(id, ct) ?? throw new ArgumentException("Session not found.");
}
