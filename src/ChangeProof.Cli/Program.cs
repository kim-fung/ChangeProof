using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Cryptography;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;
using ChangeProof.Review;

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
                    sessions list [--search TEXT] [--summary [--limit N] [--cursor VALUE]]
                        Default: full receipt array. Summary: items and nextCursor (1-100 rows, default 50).
                    sessions delete ID
                    sessions prune --days DAYS
                    inspect ID
                    export ID --format json|markdown [--output FILE] --confirm-sensitive-export
                    review ID [--claim FileChanged|FileUnchanged|RootCommandSucceeded|PackageInstalled|Other --subject PATH]
                    integrity seal ID --output FILE [--signing-key PEM_FILE]
                    integrity verify ID --seal FILE [--trusted-key PEM_FILE]
                    integrity verify-file RECEIPT_JSON --seal FILE [--trusted-key PEM_FILE]
                    workspace preview ID --isolated-root PATH --target-root PATH --path RELATIVE_PATH
                    workspace apply ID --isolated-root PATH --target-root PATH --path RELATIVE_PATH --confirm-workspace-write
                    doctor

                    Global: --storage PATH (before --). Default: local application data\ChangeProof.
                    Run policy: --read-only PATH, --writable PATH, --deny PATH (repeatable),
                    --env NAME (explicitly forward a host environment variable), --allow-network,
                    --require-denial-capture. Unsupported policy requirements refuse execution.
                    --allow-isolated-gui explicitly permits isolated Win32 GUI initialization
                    only when the backend can keep host GUI resources isolated. Default: denied.
                    --timeout-seconds N bounds the session wall-clock time using cancellation.
                    --copilot-acp wraps the selected executable in the named Copilot ACP
                    integration: --task becomes an initial prompt; later input is line-oriented.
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
                    var (mxc, mxcProbe) = MxcExecutionBackend.ProbeHost();
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        observation = new ObservationOnlyBackend().GetCapability(),
                        mxc,
                        host = new
                        {
                            isWindows = OperatingSystem.IsWindows(),
                            osVersion = Environment.OSVersion.Version.ToString(),
                            osBuild = OperatingSystem.IsWindows() ? Environment.OSVersion.Version.Build : (int?)null,
                            windowsProduct = WindowsProduct(),
                            osArchitecture = RuntimeInformation.OSArchitecture,
                            processArchitecture = RuntimeInformation.ProcessArchitecture
                        },
                        mxcProbe,
                        probeScope = "Host prerequisites only; not approval, exact request validation or evidence of enforcement.",
                        localAnalysis = "Optional loopback Foundry-compatible endpoint; no model required",
                        storage = "Local SQLite; observation-only agents are not prevented from accessing host data"
                    }, ReceiptJson.Options));
                    return 0;
                case "sessions" when args.Length > 1 && args[1] == "list":
                    var summary = false;
                    for (var i = 2; i < args.Length; i++)
                    {
                        switch (args[i])
                        {
                            case "--summary":
                                if (summary) throw new ArgumentException("Duplicate option: --summary");
                                summary = true;
                                break;
                            case "--search" or "--storage" or "--limit" or "--cursor":
                                i++;
                                break;
                            default: throw new ArgumentException("Unexpected sessions list argument. Use --help.");
                        }
                    }
                    var search = Option("--search");
                    var limitText = Option("--limit");
                    var cursor = Option("--cursor");
                    if (!summary)
                    {
                        if (limitText is not null || cursor is not null)
                            throw new ArgumentException("--limit and --cursor require sessions list --summary.");
                        Console.WriteLine(JsonSerializer.Serialize(await store.ListAsync(search, ct), ReceiptJson.Options));
                        return 0;
                    }
                    var limit = SessionStore.DefaultPageSize;
                    if (limitText is not null && !int.TryParse(limitText, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out limit))
                        throw new ArgumentException($"--limit must be an integer from 1 to {SessionStore.MaximumPageSize}.");
                    var page = await store.ListSummariesAsync(search, limit, cursor, ct);
                    Console.WriteLine(JsonSerializer.Serialize(page, ReceiptJson.Options));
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
                case "review" when args.Length > 1:
                    var reviewReceipt = await RequiredReceipt(store, args[1], ct);
                    ClaimResult? claim = null;
                    if (Option("--claim") is { } claimName)
                    {
                        if (!Enum.TryParse<ClaimKind>(claimName, true, out var kind) || !Enum.IsDefined(kind))
                            throw new ArgumentException("Unknown claim kind.");
                        claim = ReceiptReview.VerifyClaim(reviewReceipt, new ReviewClaim(kind, Option("--subject")));
                    }
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        findings = ReceiptReview.Analyze(reviewReceipt),
                        alignment = ReceiptReview.Suggest(reviewReceipt, Values("--expected-path")),
                        claim
                    }, ReceiptJson.Options));
                    return 0;
                case "integrity" when args.Length > 2:
                    SessionReceipt integrityReceipt;
                    if (args[1] == "verify-file")
                    {
                        await using var receiptFile = File.OpenRead(args[2]);
                        integrityReceipt = ReceiptIntegrity.ReadReceipt(receiptFile);
                    }
                    else integrityReceipt = await RequiredReceipt(store, args[2], ct);
                    using (var key = ECDsa.Create())
                    {
                        var keyPath = Option(args[1] == "seal" ? "--signing-key" : "--trusted-key");
                        if (keyPath is not null) key.ImportFromPem(await File.ReadAllTextAsync(keyPath, ct));
                        if (args[1] == "seal")
                        {
                            var seal = ReceiptIntegrity.Seal(integrityReceipt, keyPath is null ? null : key);
                            var sealJson = JsonSerializer.Serialize(seal, ReceiptJson.Options);
                            var sealOutput = Option("--output") ?? throw new ArgumentException("--output is required.");
                            await WriteNewFile(sealOutput, sealJson, ct);
                        }
                        else if (args[1] is "verify" or "verify-file")
                        {
                            var sealPath = Option("--seal") ?? throw new ArgumentException("--seal is required.");
                            await using var sealFile = File.OpenRead(sealPath);
                            var seal = ReceiptIntegrity.ReadSeal(sealFile);
                            var verification = ReceiptIntegrity.Verify(integrityReceipt, seal, keyPath is null ? null : key);
                            Console.WriteLine(JsonSerializer.Serialize(verification, ReceiptJson.Options));
                            return verification.Valid ? 0 : 1;
                        }
                        else throw new ArgumentException("Use integrity seal or integrity verify.");
                    }
                    return 0;
                case "workspace" when args.Length > 2:
                    if (args[1] is not ("preview" or "apply"))
                        throw new ArgumentException("Use workspace preview or workspace apply.");
                    var workspaceReceipt = await RequiredReceipt(store, args[2], ct);
                    var selectedPaths = Values("--path");
                    if (selectedPaths.Length == 0) throw new ArgumentException("Select at least one --path.");
                    var preview = WorkspaceAcceptance.Preview(workspaceReceipt,
                        Option("--isolated-root") ?? throw new ArgumentException("--isolated-root is required."),
                        Option("--target-root") ?? throw new ArgumentException("--target-root is required."), selectedPaths);
                    if (args[1] == "preview")
                        Console.WriteLine(JsonSerializer.Serialize(preview, ReceiptJson.Options));
                    else
                    {
                        if (!options.Contains("--confirm-workspace-write"))
                            throw new ArgumentException("Review workspace preview first, then supply --confirm-workspace-write.");
                        var applied = WorkspaceAcceptance.Apply(preview, selectedPaths);
                        Console.WriteLine(JsonSerializer.Serialize(applied, ReceiptJson.Options));
                        return applied.Succeeded ? 0 : 1;
                    }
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
                        await WriteNewFile(output, content, ct);
                    }
                    else Console.WriteLine(content);
                    return 0;
                case "run":
                    if (Option("--timeout-seconds") is { } timeoutText)
                    {
                        if (!int.TryParse(timeoutText, out var seconds) || seconds < 1 || seconds > 86_400)
                            throw new ArgumentException("--timeout-seconds must be between 1 and 86400.");
                        cancellation.CancelAfter(TimeSpan.FromSeconds(seconds));
                    }
                    var observationOnly = options.Contains("--observation-only");
                    var copilotAcp = options.Contains("--copilot-acp");
                    IExecutionBackend backend = observationOnly ? new ObservationOnlyBackend() : new MxcExecutionBackend();
                    if (copilotAcp) backend = new CopilotAcpBackend(backend);
                    Console.Error.WriteLine(observationOnly
                        ? "WARNING: Observation-only is not isolation. The workload has your host permissions."
                        : "Requested MXC enforcement. No unrestricted fallback is permitted.");
                    foreach (var limitation in backend.GetCapability().Limitations)
                        Console.Error.WriteLine($"[coverage] {Redactor.Redact(limitation)}");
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
                    var launchArguments = (agent is null ? commandArgs.Skip(1).ToArray() : []).ToList();
                    if (copilotAcp)
                        foreach (var flag in new[] { "--acp", "--stdio" })
                            if (!launchArguments.Contains(flag)) launchArguments.Add(flag);
                    var launch = new LaunchRequest
                    {
                        Executable = executable, Arguments = launchArguments.ToArray(),
                        WorkingDirectory = Option("--workspace") ?? Directory.GetCurrentDirectory(), Task = Option("--task"),
                        Environment = Values("--env").Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(
                            name => name, name => Environment.GetEnvironmentVariable(name)
                                ?? throw new ArgumentException($"Environment variable is not set: {name}")),
                        Policy = new() { Mode = observationOnly ? ExecutionMode.ObservationOnly : ExecutionMode.Enforced,
                            AllowNetwork = options.Contains("--allow-network"), RequireDenialCapture = options.Contains("--require-denial-capture"),
                            AllowIsolatedGui = options.Contains("--allow-isolated-gui"),
                            ReadOnlyPaths = Values("--read-only"), WritablePaths = Values("--writable"), DeniedPaths = Values("--deny") }
                    };
                    ILocalAnalyzer? analyzer = null;
                    if (Option("--model-endpoint") is { } endpoint)
                        analyzer = new FoundryLocalAnalyzer(new Uri(endpoint), Option("--model") ?? throw new ArgumentException("--model is required."));
                    var result = await new SessionService(store, backend, analyzer, ReceiptReview.Analyze).RunAsync(launch, e =>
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
        catch (SessionSaveException ex) { Console.Error.WriteLine(ex.Message); return 1; }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or JsonException
            or UnauthorizedAccessException or CryptographicException or FormatException or Microsoft.Data.Sqlite.SqliteException)
        { Console.Error.WriteLine(Redactor.Redact(ex.Message)); return 2; }
    }

    private static string WindowsProduct()
    {
        if (!OperatingSystem.IsWindows()) return "notWindows";
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ProductOptions");
            return key?.GetValue("ProductType", null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) switch
            {
                "WinNT" => "client",
                "ServerNT" or "LanmanNT" => "server",
                _ => "unknown"
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "unknown";
        }
    }

    private static async Task<SessionReceipt> RequiredReceipt(SessionStore store, string id, CancellationToken ct) =>
        await store.GetAsync(id, ct) ?? throw new ArgumentException("Session not found.");

    private static async Task WriteNewFile(string path, string content, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        await using var writer = new StreamWriter(file);
        await writer.WriteAsync(content.AsMemory(), ct);
    }
}
