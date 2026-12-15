using System.Collections.Concurrent;
using System.Threading.Channels;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;

if (args.FirstOrDefault() == "--model-bridge-http-controls")
    return await LocalModelBridgeFixtures.RunHttpControlsAsync();

if (args.FirstOrDefault() == "--fixture")
{
    Console.Write("prompt>");
    var line = Console.ReadLine();
    Console.WriteLine("reply:" + line);
    Console.Error.WriteLine("fixture stderr");
    File.WriteAllText("allowed.txt", "fixture");
    return 0;
}
if (args.FirstOrDefault() == "--fixture-secrets")
{
    Console.Write("token=synthetic-");
    await Task.Delay(100);
    Console.WriteLine("secret");
    Console.WriteLine(Environment.GetEnvironmentVariable("CHANGEPROOF_TEST_SECRET") is null ? "ENV_CLEARED" : "ENV_LEAK");
    Console.WriteLine("""{"params":{"content":{"text":"token=synthetic-secret"}},"apiKey":"synthetic-key"}""");
    return 0;
}

if (!OperatingSystem.IsWindows())
{
    Console.WriteLine("SKIP Windows execution tests: Windows is required.");
    return 0;
}

var root = Path.Combine(Path.GetTempPath(), "ChangeProof.Execution.Tests-" + Guid.NewGuid().ToString("N"));
var workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
var reports = Directory.CreateDirectory(Path.Combine(root, "reports")).FullName;
var blocked = Directory.CreateDirectory(Path.Combine(root, "blocked")).FullName;
var checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL " + name);
    checks++;
    Console.WriteLine("PASS " + name);
}

try
{
    if (args.FirstOrDefault() == "--copilot-edit-scope-controls")
    {
        if (args.Length != 2) throw new ArgumentException("Supply the exact pinned Copilot executable.");
        CopilotEditScopeFixtures.RunPathControls(Check);
        await CopilotEditScopeFixtures.RunPinnedControlsAsync(args[1], workspace, Check);
        Console.WriteLine($"{checks} scoped launch controls passed; no model or agent process was executed.");
        return 0;
    }
    if (args.FirstOrDefault() == "--execution-host-controls")
    {
        if (args.Length != 2) throw new ArgumentException("Specify --execution-host-controls <installed-package-family>.");
        return await ExecutionHostFixtures.RunAsync(workspace, reports, args[1]);
    }
    if (args.FirstOrDefault() == "--agent-probe")
        return await CopilotProbe.RunAsync(workspace, reports, args.Skip(1).FirstOrDefault(a => !a.StartsWith("--")), args.Contains("--isolated-gui"));
    if (args.FirstOrDefault() == "--codex-probe")
        return await CodexProbe.RunAsync(workspace, reports, args.Skip(1).FirstOrDefault(a => !a.StartsWith("--")), args.Contains("--isolated-gui"));
    if (args.FirstOrDefault() is "--local-model-probe" or "--local-model-adapter-probe")
    {
        if (args.Length != 4) throw new ArgumentException("Specify --local-model-probe <copilot.exe> <http://127.0.0.1:port/v1> <model>.");
        return await CopilotProbe.RunAsync(workspace, reports, args[1], localEndpoint: new Uri(args[2]), localModel: args[3],
            useAdapter: args[0] == "--local-model-adapter-probe");
    }
    if (args.FirstOrDefault() == "--enforced-local-model-probe")
    {
        if (args.Length != 4) throw new ArgumentException("Specify --enforced-local-model-probe <copilot.exe> <http://127.0.0.1:port/v1> <model>.");
        return await CopilotProbe.RunAsync(workspace, reports, args[1], isolatedGui: true,
            localEndpoint: new Uri(args[2]), localModel: args[3], enforceLocal: true);
    }
    var observation = new ObservationOnlyBackend();
    await AcpFixtures.RunAsync(Check);
    CopilotEditScopeFixtures.RunPathControls(Check);
    await LocalModelBridgeFixtures.RunAsync(Check);
    await CopilotEditDataFixtures.RunAsync(Check);
    if (args is ["--copilot-component-controls"])
    {
        Console.WriteLine($"{checks} synthetic component checks passed; no native workload or model was run.");
        return 0;
    }
    checks += ProtectedInstallationTests.Run();
    using (var pins = new CliCompanion.Pins())
    {
        var programFiles = pins.PinDirectoryTree(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        pins.ValidateProtectedAncestors(programFiles);
        ProtectedInstallation.Verify(programFiles);
        Check(true, "native Program Files descriptor and ancestors verify under retained read-only pins");
        pins.PinDirectoryTree(workspace);
        try
        {
            ProtectedInstallation.Verify(workspace);
            throw new Exception("Same-user-writable workspace accepted as protected installation.");
        }
        catch (ExecutionRefusedException)
        {
            Check(true, "native same-user-writable directory refused as protected installation without changing ACLs");
        }
    }
    if (!CliCompanion.ReadIdentity().IsElevated)
    {
        try
        {
            CliCompanion.InstallMachineFromDistribution(Path.Combine(workspace, "not-a-distribution"));
            throw new Exception("Machine provisioning accepted an unelevated caller.");
        }
        catch (ExecutionRefusedException error)
        {
            Check(error.Message.Contains("explicitly elevated", StringComparison.Ordinal),
                "machine companion provisioning refuses unelevated caller before reading or writing payload");
        }
    }
    foreach (var configuration in new[]
             {
                 """{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}""",
                 """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App"}],"additionalProbingPaths":["C:\\untrusted"]}}""",
                 """{"runtimeOptions":{}}""",
                 """{"runtimeOptions":{"includedFrameworks":[{}]}}""",
                 """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App"}],"includedFrameworks":[]}}"""
             })
    {
        try
        {
            using var config = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(configuration));
            CliCompanion.ValidateRuntimeConfiguration(config);
            throw new Exception("Unsafe or incomplete runtime configuration accepted.");
        }
        catch (ExecutionRefusedException)
        {
            Check(true, "machine companion rejects external or malformed runtime configuration");
        }
    }
    using (var config = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
               """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.16"}]}}""")))
        CliCompanion.ValidateRuntimeConfiguration(config);
    Check(true, "machine companion accepts pinned self-contained runtime configuration");
    var command = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
    var native = new MxcExecutionBackend(reports);
    var capability = native.GetCapability();
    Console.WriteLine("MXC available: " + capability.Available);
    foreach (var limitation in capability.Limitations) Console.WriteLine("  " + limitation);

    Check(ExecutableDiscovery.Discover().Any(a => a.Definition.Id == "copilot"), "agent discovery includes Copilot");
    Check(ExecutableDiscovery.Resolve(command) == command, "absolute executable discovery");
    try
    {
        await observation.ExecuteAsync(new LaunchRequest { Executable = command, WorkingDirectory = workspace },
            _ => Task.CompletedTask);
        throw new Exception("Enforced policy was silently downgraded.");
    }
    catch (ExecutionRefusedException) { Check(true, "observation backend explicitly refuses enforced policy before admission"); }
    try
    {
        await observation.ExecuteAsync(new LaunchRequest
        {
            Executable = command, WorkingDirectory = workspace,
            Policy = new() { Mode = ExecutionMode.ObservationOnly, AllowLocalModel = true }
        }, _ => throw new Exception("Model-only observation policy reached evidence collection."));
        throw new Exception("Model-only policy was accepted without containment.");
    }
    catch (ExecutionRefusedException) { Check(true, "observation backend refuses model-only policy before workload admission"); }
    try
    {
        await native.ExecuteAsync(new LaunchRequest
        {
            Executable = command, WorkingDirectory = workspace,
            Policy = new ExecutionPolicy { Mode = ExecutionMode.ObservationOnly }
        }, _ => throw new Exception("Incompatible native mode reached evidence collection."));
        throw new Exception("Native backend silently accepted observation policy.");
    }
    catch (ExecutionRefusedException) { Check(true, "native backend explicitly refuses observation policy before admission"); }
    try
    {
        await native.ExecuteAsync(new LaunchRequest
        {
            Executable = command, WorkingDirectory = workspace,
            Policy = new ExecutionPolicy { AllowLocalModel = true }
        }, _ => throw new Exception("Unbound model-only policy reached evidence collection."));
        throw new Exception("Missing model-only bridge was accepted.");
    }
    catch (ExecutionRefusedException) { Check(true, "model-only policy refuses missing bridge before workload admission"); }
    try
    {
        await TrustedExecutionHost.ExecuteAsync(new LaunchRequest
        {
            Executable = command, WorkingDirectory = workspace,
            Arguments = ["/q", "/d", "/c", "echo unexpected>companion-marker.txt"],
            Policy = new() { AllowLocalModel = true, AllowIsolatedGui = true }
        }, new TrustedModelPeer
        {
            Endpoint = new Uri("http://127.0.0.1:49191/v1"), Model = "synthetic-no-inference",
            PackageFamilyName = "synthetic-unadmitted-peer", Capability = new string('A', 64)
        }, reports, _ => throw new Exception("Unavailable companion reached helper/workload admission."),
            null, CancellationToken.None);
        throw new Exception("Companion without enforceable installation pin was admitted.");
    }
    catch (ExecutionRefusedException)
    {
        Check(!File.Exists(Path.Combine(workspace, "companion-marker.txt")),
            "missing or unenforceable companion pin refuses before helper/root admission and marker creation");
    }

    var events = new ConcurrentQueue<EvidenceEvent>();
    var input = Channel.CreateUnbounded<string>();
    await input.Writer.WriteAsync("hello\n");
    var self = Environment.ProcessPath!;
    var interactive = new LaunchRequest
    {
        Executable = self,
        Arguments = ["--fixture"],
        WorkingDirectory = workspace,
        Policy = new ExecutionPolicy { Mode = ExecutionMode.ObservationOnly }
    };
    var result = await observation.ExecuteAsync(interactive, e =>
    {
        events.Enqueue(e);
        return Task.CompletedTask;
    }, new ChannelReader(input.Reader));
    Check(result is { ExitCode: 0, Contained: false, Cancelled: false }, "explicit observation-only completion");
    Check(events.Where(e => e.Kind == "stdout").Select(e => e.Message).Aggregate("", (a, b) => a + b).Contains("reply:hello"), "bidirectional pipe input and output");
    Check(events.Any(e => e.Kind == "stderr" && e.Message.Contains("fixture stderr")), "stderr retained through process exit");
    Check(events.Any(e => e.Kind == "process.started" && e.ProcessId > 0) &&
          events.Any(e => e.Kind == "process.exited" && e.ExitCode == 0), "root lifecycle recorded");
    Check(File.Exists(Path.Combine(workspace, "allowed.txt")), "fixture writes workspace");
    events.Clear();
    var eofResult = await observation.ExecuteAsync(interactive,
        e => { events.Enqueue(e); return Task.CompletedTask; }, new StringReader("input ending with EOF\n"));
    Check(eofResult.ExitCode == 0 &&
        string.Concat(events.Where(e => e.Kind == "stdout").Select(e => e.Message)).Contains("reply:input ending with EOF"),
        "stdin EOF flushes and disposes writer before closing pipe");
    using (var unicode = new MemoryStream())
    {
        var text = new string('x', 1023) + "\U0001F680\n";
        await ExecutionSupport.PumpInputAsync(new StringReader(text), unicode, CancellationToken.None);
        Check(System.Text.Encoding.UTF8.GetString(unicode.ToArray()) == text,
            "UTF-8 input preserves surrogate pairs split across flushed read chunks");
    }

    events.Clear();
    using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(600)))
    {
        var stopped = await observation.ExecuteAsync(interactive, e =>
        {
            events.Enqueue(e);
            return Task.CompletedTask;
        }, new ChannelReader(Channel.CreateUnbounded<string>().Reader), cancellation.Token);
        Check(stopped.Cancelled, "cancellation terminates workload awaiting stdin");
    }
    Check(events.Any(e => e.Kind == "process.exited"), "cancelled root exit recorded");
    events.Clear();
    Environment.SetEnvironmentVariable("CHANGEPROOF_TEST_SECRET", "synthetic-parent-value");
    try
    {
        await observation.ExecuteAsync(interactive with { Arguments = ["--fixture-secrets"] },
            e => { events.Enqueue(e); return Task.CompletedTask; });
        var redacted = string.Concat(events.Select(e => e.Message));
        Check(!redacted.Contains("synthetic-secret") && redacted.Contains("[REDACTED]"),
            "secret split across native reads redacted as one line");
        Check(redacted.Contains("ENV_CLEARED") && !redacted.Contains("ENV_LEAK"),
            "unpermitted parent environment is not inherited");
        using var jsonOutput = System.Text.Json.JsonDocument.Parse(events.Single(e => e.Kind == "stdout" && e.Message.StartsWith('{')).Message);
        Check(jsonOutput.RootElement.GetProperty("apiKey").GetString() == "[REDACTED]" &&
            jsonOutput.RootElement.GetProperty("params").GetProperty("content").GetProperty("text").GetString() == "token=[REDACTED]",
            "structured stream redaction preserves valid protocol JSON");
    }
    finally { Environment.SetEnvironmentVariable("CHANGEPROOF_TEST_SECRET", null); }

    var fixtureReport = Path.Combine(reports, "synthetic.denials.json");
    await File.WriteAllTextAsync(fixtureReport, """
        {"denials":[{"resource":"synthetic-private.txt","resourceType":"file","accessType":"read","pid":1234,"filetime":"133000000000000000"}],"summary":{"exitCode":0,"totalDenials":1,"deniedResourcesTruncated":true}}
        """);
    events.Clear();
    await DenialReportReader.ReadAsync(fixtureReport, e => { events.Enqueue(e); return Task.CompletedTask; }, "synthetic fixture (not native evidence)");
    Check(events.Any(e => e.Kind == "policy.denied" && e.Source.Contains("synthetic")), "synthetic denial parsing preserves provenance");
    Check(events.Any(e => e.Kind == "collector.failure"), "truncated denial capture disclosed");
    await File.WriteAllTextAsync(fixtureReport, "{malformed");
    events.Clear();
    await DenialReportReader.ReadAsync(fixtureReport, e => { events.Enqueue(e); return Task.CompletedTask; });
    Check(events.Single().Kind == "collector.failure", "malformed denial report disclosed");
    await using (var oversized = File.OpenWrite(fixtureReport)) oversized.SetLength(16 * 1024 * 1024 + 1);
    events.Clear();
    await DenialReportReader.ReadAsync(fixtureReport, e => { events.Enqueue(e); return Task.CompletedTask; });
    Check(events.Single().Kind == "collector.failure", "oversized denial report disclosed without parsing");

    var enforced = new LaunchRequest
    {
        Executable = command,
        Arguments = ["/d", "/c", "echo allowed>native-allowed.txt & type ..\\blocked\\denied.txt >nul 2>nul & if errorlevel 1 (echo BLOCKED) else (echo LEAK)"],
        WorkingDirectory = workspace,
        Policy = new ExecutionPolicy { Mode = ExecutionMode.Enforced }
    };
    await File.WriteAllTextAsync(Path.Combine(blocked, "denied.txt"), "harmless denied fixture");
    events.Clear();
    if (capability.Available)
    {
        var forbiddenCaptures = Path.Combine(workspace, "forbidden-captures");
        try
        {
            await new MxcExecutionBackend(forbiddenCaptures).ExecuteAsync(enforced,
                _ => throw new Exception("Unsafe capture boundary reached execution."));
            throw new Exception("Capture directory inside workload grant was accepted.");
        }
        catch (ExecutionRefusedException)
        {
            Check(!Directory.Exists(forbiddenCaptures), "capture-boundary refusal creates no raw directory");
        }

        var contained = await native.ExecuteAsync(enforced, e => { events.Enqueue(e); return Task.CompletedTask; });
        var output = string.Concat(events.Where(e => e.Kind == "stdout").Select(e => e.Message));
        Console.WriteLine("MXC fixture exit: " + contained.ExitCode);
        foreach (var e in events.Where(e => e.Kind is "stdout" or "stderr" or "collector.failure"))
            Console.WriteLine("  " + e.Kind + ": " + e.Message);
        Check(contained.Contained, "real MXC enforcement launched");
        Check(File.Exists(Path.Combine(workspace, "native-allowed.txt")), "real MXC allowed workspace write");
        Check(output.Contains("BLOCKED") && !output.Contains("LEAK"), "real MXC denied ungranted file read");
        Console.WriteLine("Native policy denial records: " + events.Count(e => e.Kind == "policy.denied"));
        if (capability.Limitations.Contains("Host advertises native deny-and-record capture."))
            Check(events.Any(e => e.Kind == "policy.denied"), "real MXC denial report collected");
        foreach (var e in events.Where(e => e.Kind == "collector.failure")) Console.WriteLine("  " + e.Message);
        var privateDirectory = Directory.CreateDirectory(Path.Combine(workspace, "private")).FullName;
        await File.WriteAllTextAsync(Path.Combine(privateDirectory, "denied.txt"), "harmless nested private fixture");
        events.Clear();
        await native.ExecuteAsync(enforced with
        {
            Arguments = ["/d", "/c", "type private\\denied.txt >nul 2>nul & if errorlevel 1 (echo BLOCKED) else (echo LEAK)"],
            Policy = enforced.Policy with { DeniedPaths = [privateDirectory], RequireDenialCapture = true }
        }, e => { events.Enqueue(e); return Task.CompletedTask; });
        output = string.Concat(events.Where(e => e.Kind == "stdout").Select(e => e.Message));
        Check(output.Contains("BLOCKED") && !output.Contains("LEAK"), "explicit denied subtree overrides writable workspace");
        Check(events.Any(e => e.Kind == "policy.denied"), "explicit denied subtree produces native denial evidence");
        var selectedFile = Path.Combine(workspace, "selected-edit.txt");
        var preservedFile = Path.Combine(workspace, "earlier-user-edit.txt");
        await File.WriteAllTextAsync(selectedFile, "before selected edit");
        await File.WriteAllTextAsync(preservedFile, "earlier user edit must survive");
        events.Clear();
        await native.ExecuteAsync(enforced with
        {
            Arguments = ["/q", "/d", "/c",
                "echo selected native edit>selected-edit.txt & echo forbidden>earlier-user-edit.txt & echo forbidden>ungranted-new.txt"],
            Policy = enforced.Policy with
            {
                DeniedPaths = [workspace], WritablePaths = [selectedFile], RequireDenialCapture = true
            }
        }, e => { events.Enqueue(e); return Task.CompletedTask; });
        foreach (var evidence in events.Where(e => e.Kind is "stderr" or "collector.failure"))
            Console.WriteLine("single-file control " + evidence.Kind + ": " + evidence.Message);
        Check((await File.ReadAllTextAsync(selectedFile)).Trim() == "selected native edit",
            "real MXC permits an explicit existing-file write grant below denied workspace");
        Check(await File.ReadAllTextAsync(preservedFile) == "earlier user edit must survive" &&
            !File.Exists(Path.Combine(workspace, "ungranted-new.txt")),
            "real MXC single-file policy preserves dirty sibling and refuses ungranted file creation");
        Check(events.Any(e => e.Kind == "policy.denied"),
            "real MXC single-file policy retains native denial evidence");
        using var nativeCancellation = new CancellationTokenSource();
        events.Clear();
        var terminated = await native.ExecuteAsync(enforced with { Arguments = ["/d", "/c", "set /p answer=Enter:"] },
            e =>
            {
                events.Enqueue(e);
                if (e.Kind == "process.started") nativeCancellation.CancelAfter(TimeSpan.FromMilliseconds(400));
                return Task.CompletedTask;
            },
            new ChannelReader(Channel.CreateUnbounded<string>().Reader), nativeCancellation.Token);
        Check(terminated is { Contained: true, Cancelled: true }, "native workload awaiting stdin is terminated by cancellation");
        Check(events.Any(e => e.Kind == "process.exited"), "native cancellation retains process exit evidence");
        if (capability.Limitations.Contains("Explicit isolated-GUI compatibility is available; disabled by default."))
        {
            events.Clear();
            await native.ExecuteAsync(enforced with { Policy = enforced.Policy with { AllowIsolatedGui = true } },
                e => { events.Enqueue(e); return Task.CompletedTask; });
            output = string.Concat(events.Where(e => e.Kind == "stdout").Select(e => e.Message));
            Check(output.Contains("BLOCKED") && !output.Contains("LEAK"), "isolated-GUI opt-in preserves original blocked-read boundary");
            try
            {
                await native.ExecuteAsync(enforced with { Policy = enforced.Policy with { AllowIsolatedGui = true, AllowNetwork = true } },
                    _ => throw new Exception("Incompatible GUI/network policy reached execution."));
                throw new Exception("Incompatible GUI/network policy was accepted.");
            }
            catch (ExecutionRefusedException) { Check(true, "isolated-GUI compatibility explicitly refuses network-allow policy"); }
        }
        var vanishingExecutable = Path.Combine(workspace, "vanishing.exe");
        File.Copy(command, vanishingExecutable);
        events.Clear();
        try
        {
            await native.ExecuteAsync(enforced with { Executable = vanishingExecutable }, e =>
            {
                events.Enqueue(e);
                if (e.Kind == "coverage") File.Delete(vanishingExecutable);
                return Task.CompletedTask;
            });
            throw new Exception("A vanished executable unexpectedly started.");
        }
        catch (Exception error) when (error is Microsoft.Mxc.Sdk.V1.MxcException or
            System.ComponentModel.Win32Exception or IOException)
        {
            Check(!events.Any(e => e.Kind == "process.started"),
                "ordinary spawn failure is not reclassified as deliberate policy refusal");
            Check(!Directory.EnumerateDirectories(reports).Any(),
                "raw native capture directory removed when spawn fails");
        }
        Check(!Directory.EnumerateFileSystemEntries(reports).Any(p => Directory.Exists(p)),
            "per-run raw native reports removed after normalization");
    }
    else
    {
        try
        {
            await native.ExecuteAsync(enforced, _ => Task.CompletedTask);
            throw new Exception("Unavailable backend unexpectedly launched.");
        }
        catch (ExecutionRefusedException) { Check(!File.Exists(Path.Combine(workspace, "native-allowed.txt")), "unavailable containment explicitly refuses launch"); }
        Console.WriteLine("SKIP native allowed/denied fixture: host containment unavailable.");
    }
    Console.WriteLine($"{checks} checks passed.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

sealed class ChannelReader(ChannelReader<string> reader) : TextReader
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
