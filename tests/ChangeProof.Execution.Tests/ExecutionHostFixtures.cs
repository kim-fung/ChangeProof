using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;

internal static class ExecutionHostFixtures
{
    internal static async Task<int> RunAsync(string workspace, string reports, string packageFamily)
    {
        var peer = new TrustedModelPeer
        {
            Endpoint = new Uri("http://127.0.0.1:49191/v1"), Model = "synthetic-transport-only",
            PackageFamilyName = packageFamily, Capability = new string('A', 64)
        };
        var command = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        File.WriteAllText(Path.Combine(workspace, "host-fixture.cmd"),
            "@echo off\r\nset /p value=\r\necho framed-reply:%value%\r\necho %CHANGEPROOF_LOCAL_MODEL_TOKEN%\r\necho {\"kind\":\"result\"}\r\n");
        var request = new LaunchRequest
        {
            Executable = command, WorkingDirectory = workspace,
            Arguments = ["/q", "/d", "/c", "host-fixture.cmd"],
            Policy = new() { AllowLocalModel = true, AllowIsolatedGui = true, RequireDenialCapture = true }
        };
        var events = new ConcurrentQueue<EvidenceEvent>();
        Task Record(EvidenceEvent evidence) { events.Enqueue(evidence); return Task.CompletedTask; }
        var result = await TrustedExecutionHost.ExecuteAsync(request, peer, reports, Record,
            new StringReader("input line\n"), CancellationToken.None);
        Require(result is { ExitCode: 0, Contained: true, Cancelled: false }, "real native root exits through private runtime transport");
        Require(events.Any(e => e.Kind == "backend.helper.identity") &&
            events.Count(e => e.Kind == "process.started") == 1, "unpackaged runtime identity is distinct from contained root lifecycle");
        Require(events.Any(e => e.Kind == "stdout" && e.Message.Contains("framed-reply:input line")) &&
            events.Any(e => e.Kind == "stdout" && e.Message.Contains("\"kind\":\"result\"")),
            "stdin/EOF works and workload JSON remains untrusted output, not host control");
        Require(!events.Any(e => e.Message.Contains(peer.Capability, StringComparison.OrdinalIgnoreCase)) &&
            events.Any(e => e.Message.Contains("[REDACTED local-model capability]")), "native-only capability echo is redacted before persistence");
        Require(!Directory.EnumerateDirectories(reports).Any(), "split-host capture files are normalized then removed");

        using (var cancellation = new CancellationTokenSource())
        {
            events.Clear();
            result = await TrustedExecutionHost.ExecuteAsync(request with { Arguments = ["/q", "/d", "/c", "set /p waiting="] },
                peer, reports, evidence =>
                {
                    events.Enqueue(evidence);
                    if (evidence.Kind == "process.started") cancellation.Cancel();
                    return Task.CompletedTask;
                }, new WaitingInput(), cancellation.Token);
            Require(result.Cancelled && events.Any(e => e.Kind == "process.exited"),
                "private cancel terminates the native root and retains native exit evidence");
        }

        int? helperPid = null;
        Process? root = null;
        try
        {
            await TrustedExecutionHost.ExecuteAsync(request with { Arguments = ["/q", "/d", "/c", "set /p waiting="] },
                peer, reports, evidence =>
                {
                    if (evidence.Kind == "backend.helper") helperPid = evidence.ProcessId;
                    if (evidence.Kind == "process.started")
                    {
                        root = Process.GetProcessById(evidence.ProcessId!.Value);
                        _ = root.SafeHandle;
                        using var helper = Process.GetProcessById(helperPid!.Value);
                        helper.Kill();
                    }
                    return Task.CompletedTask;
                }, new WaitingInput(), CancellationToken.None);
            throw new Exception("A killed runtime host produced success.");
        }
        catch (IOException)
        {
            Require(root is not null && root.HasExited && !Directory.EnumerateDirectories(reports).Any(),
                "forced helper death fails explicitly, kills native root and removes owned raw captures");
        }
        finally { root?.Dispose(); }
        await CheckParentEofAsync(request, peer, reports);
        return 0;
    }

    private static async Task CheckParentEofAsync(LaunchRequest request, TrustedModelPeer peer, string reports)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "ExecutionHost", "ChangeProof.Execution.Host.exe");
        var options = new JsonSerializerOptions(ReceiptJson.Options) { WriteIndented = false };
        var capture = Path.Combine(reports, "parent-eof-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["SYSTEMROOT"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        start.Environment["TEMP"] = Path.GetTempPath();
        start.Environment["TMP"] = Path.GetTempPath();
        using var helper = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Process? root = null;
        var failed = false;
        var frames = new List<string>();
        try
        {
            await helper.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new HostFrame
            {
                Kind = "start", Peer = peer, CaptureRoot = capture,
                Request = request with { Arguments = ["/q", "/d", "/c", "set /p waiting="] }
            }, options));
            while (await helper.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
            {
                var frame = JsonSerializer.Deserialize<HostFrame>(line, options)!;
                frames.Add(frame.Kind + ":" + frame.Evidence?.Kind + ":" + peer.Redact(frame.Text ?? ""));
                if (frame.Kind == "rootAdmission")
                {
                    root = Process.GetProcessById(frame.ProcessId!.Value);
                    _ = root.SafeHandle;
                    await helper.StandardInput.WriteLineAsync("""{"kind":"rootReady"}""");
                }
                if (frame.Evidence?.Kind == "process.started") helper.StandardInput.Close();
                if (frame.Kind == "error") failed = true;
                if (frame.Kind == "result") throw new Exception("Unexpected parent EOF produced normal completion.");
            }
            await helper.WaitForExitAsync(deadline.Token);
            if (!failed || helper.ExitCode == 0 || root is null || !root.HasExited)
                Console.WriteLine("EOF_CONTROL_DIAGNOSTIC " + string.Join("; ", frames));
            Require(failed && helper.ExitCode != 0 && root is not null && root.HasExited &&
                (!Directory.Exists(capture) || !Directory.EnumerateDirectories(capture).Any()),
                "parent-control EOF stops native execution, cleans captures and reports transport failure");
        }
        finally
        {
            if (!helper.HasExited) { helper.Kill(entireProcessTree: true); await helper.WaitForExitAsync(); }
            if (root is not null && !root.HasExited) { root.Kill(entireProcessTree: true); await root.WaitForExitAsync(); }
            root?.Dispose();
            if (Directory.Exists(capture)) Directory.Delete(capture, recursive: true);
        }
    }

    private static void Require(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL " + name);
        Console.WriteLine("HOST_CONTROL_OK " + name);
    }

    private sealed class WaitingInput : TextReader
    {
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
