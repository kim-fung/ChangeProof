using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Security.Principal;
using System.Threading.Channels;
using ChangeProof.Core;

namespace ChangeProof.Execution.Windows;

internal sealed class HostFrame
{
    public required string Kind { get; init; }
    public LaunchRequest? Request { get; init; }
    public TrustedModelPeer? Peer { get; init; }
    public string? CaptureRoot { get; init; }
    public string? Text { get; init; }
    public EvidenceEvent? Evidence { get; init; }
    public ExecutionResult? Result { get; init; }
    public int? ProcessId { get; init; }
}

internal static class TrustedExecutionHost
{
    private const int MaximumFrameCharacters = 1_048_576;
    private static readonly JsonSerializerOptions Json = new(ReceiptJson.Options) { WriteIndented = false };

    internal static async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, TrustedModelPeer peer,
        string captureRoot, Func<EvidenceEvent, Task> onEvent, TextReader? input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        peer.Validate();
        var hostRoot = Path.Combine(AppContext.BaseDirectory, "ExecutionHost");
        var executable = Path.Combine(hostRoot, "ChangeProof.Execution.Host.exe");
        if (!File.Exists(executable) || !File.Exists(Path.Combine(hostRoot, "ChangeProof.Execution.Host.dll")))
            throw new ExecutionRefusedException("The installation-pinned execution host is missing; no workload was launched.");
        ValidateInstallationGrants(request, AppContext.BaseDirectory);
        var workload = ExecutableDiscovery.Resolve(request.Executable)
            ?? throw new FileNotFoundException("The selected workload executable was not found.");
        var privateCaptures = Path.Combine(captureRoot, "host-" + Guid.NewGuid().ToString("N"));
        RejectReparseAncestors(privateCaptures);
        foreach (var grant in request.Policy.ReadOnlyPaths.Concat(request.Policy.WritablePaths).Append(request.WorkingDirectory))
        {
            if (!Path.IsPathFullyQualified(grant))
                throw new ExecutionRefusedException("Capture-boundary policy paths must be absolute.");
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(grant)) + Path.DirectorySeparatorChar;
            if ((privateCaptures + Path.DirectorySeparatorChar).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new ExecutionRefusedException("Private capture storage must be outside every workload grant.");
        }
        using var captures = new OwnedCaptureDirectory(privateCaptures);
        using var imagePin = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = hostRoot, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        start.Environment["SYSTEMROOT"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        start.Environment["TEMP"] = privateCaptures;
        start.Environment["TMP"] = privateCaptures;
        using var host = Process.Start(start) ?? throw new IOException("The execution host could not be started.");
        using var io = new CancellationTokenSource();
        using var writes = new SemaphoreSlim(1, 1);
        Process? rootProcess = null;
        var stderr = DrainDiagnosticsAsync();
        var finished = false;
        try
        {
            await onEvent(ExecutionSupport.Event("backend.helper", "ChangeProof.Execution.Host",
                "Installation-pinned execution-creator transport started; identity and elevation validation precede workload admission. This is not an agent process.", host.Id));
            await WriteAsync(host.StandardInput, writes, new HostFrame
            { Kind = "start", Request = request with { Executable = workload }, Peer = peer, CaptureRoot = privateCaptures }, io.Token);
            var reading = ReadResultAsync();
            var pumping = input is null
                ? WriteAsync(host.StandardInput, writes, new HostFrame { Kind = "closeInput" }, io.Token)
                : Task.Run(() => PumpInputAsync(input, host.StandardInput, writes, io.Token));
            var supervised = ExecutionSupport.SuperviseAsync(reading, pumping, stderr);
            var cancelled = Task.Delay(Timeout.Infinite, cancellationToken);
            if (await Task.WhenAny(supervised, cancelled) == cancelled)
            {
                await WriteAsync(host.StandardInput, writes, new HostFrame { Kind = "cancel" }, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(2));
                await supervised.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else await supervised;
            var result = await reading;
            finished = true;
            return result with
            {
                Limitations = [.. result.Limitations,
                    "MXC creation uses a trusted installation-pinned unpackaged runtime host to avoid the packaged-creator/own-peer native limitation. The agent still starts only inside native containment; private helper control is distinct from workload output."]
            };
        }
        finally
        {
            io.Cancel();
            try
            {
                if (!host.HasExited)
                {
                    if (!finished)
                    {
                        try
                        {
                            await WriteAsync(host.StandardInput, writes, new HostFrame { Kind = "cancel" }, CancellationToken.None)
                                .WaitAsync(TimeSpan.FromSeconds(1));
                        }
                        catch (Exception error) when (error is IOException or TimeoutException or ObjectDisposedException)
                        {
                            await onEvent(ExecutionSupport.Event("collector.failure", "ChangeProof.Execution.Host",
                                "The private execution-host control channel closed; emergency workload termination is required."));
                        }
                    }
                    try { await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                    catch (TimeoutException) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
                }
            }
            finally
            {
                try
                {
                    if (rootProcess is not null && !rootProcess.HasExited)
                    {
                        rootProcess.Kill(entireProcessTree: true);
                        await rootProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        await onEvent(ExecutionSupport.Event("collector.failure", "ChangeProof.Execution.Host",
                            "A surviving native root required emergency termination; normal exit evidence is incomplete.", rootProcess.Id));
                    }
                    await stderr.WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    rootProcess?.Dispose();
                }
            }
        }

        async Task<ExecutionResult> ReadResultAsync()
        {
            while (true)
            {
                var frame = await ReadAsync(host.StandardOutput, io.Token)
                    ?? throw new IOException("The execution host ended without a completion frame.");
                switch (frame.Kind)
                {
                    case "rootAdmission" when frame.ProcessId is int pid:
                        var alreadyExited = false;
                        try
                        {
                            rootProcess = Process.GetProcessById(pid);
                            _ = rootProcess.SafeHandle;
                        }
                        catch (ArgumentException) { alreadyExited = true; }
                        await WriteAsync(host.StandardInput, writes, new HostFrame
                        { Kind = "rootReady", Text = alreadyExited ? "terminated" : null }, io.Token);
                        break;
                    case "evidence" when frame.Evidence is not null:
                        await onEvent(peer.Redact(frame.Evidence));
                        break;
                    case "result" when frame.Result is not null:
                        return frame.Result;
                    case "refused":
                        throw new ExecutionRefusedException(peer.Redact(frame.Text ?? "Execution host refused the policy."));
                    case "cancelled" when cancellationToken.IsCancellationRequested:
                        throw new OperationCanceledException(cancellationToken);
                    case "error":
                        throw new IOException(peer.Redact(frame.Text ?? "The execution host failed."));
                    default:
                        throw new IOException("Invalid private execution-host control frame.");
                }
            }
        }

        async Task DrainDiagnosticsAsync()
        {
            while (await ReadLineAsync(host.StandardError, 4096, CancellationToken.None) is { } line)
            {
                await onEvent(ExecutionSupport.Event("backend.warning", "ChangeProof.Execution.Host/stderr",
                    line.Length > 4096 ? "Execution-host diagnostic exceeded its bound and was omitted." : peer.Redact(Redactor.Redact(line))));
            }
        }
    }

    internal static async Task<int> RunServerAsync()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var writes = new SemaphoreSlim(1, 1);
        using var cancelled = new CancellationTokenSource();
        var input = Channel.CreateBounded<string>(16);
        TrustedModelPeer? peer = null;
        try
        {
            if (!OperatingSystem.IsWindows() || !LocalModelBridge.IsUnpackagedProcess())
                throw new ExecutionRefusedException("The execution creator must have normal unpackaged identity; no workload was launched.");
            using (var identity = WindowsIdentity.GetCurrent())
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new ExecutionRefusedException("The execution creator must not run elevated; no workload was launched.");
            var start = await ReadAsync(reader, cancelled.Token);
            if (start is not { Kind: "start", Request: not null, Peer: not null, CaptureRoot: not null } ||
                start.Request.Policy.Mode != ExecutionMode.Enforced || !start.Request.Policy.AllowLocalModel ||
                start.Request.Policy.AllowNetwork)
                throw new ExecutionRefusedException("The execution host accepts only explicit native model-only sessions.");
            peer = start.Peer;
            peer.Validate();
            ValidateInstallationGrants(start.Request, Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.FullName);
            var admitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new MxcExecutionBackend(peer, start.CaptureRoot)
            {
                BeforeRootEvidence = async (pid, hasExited) =>
                {
                    await WriteAsync(writer, writes, new HostFrame { Kind = "rootAdmission", ProcessId = pid }, cancelled.Token);
                    var terminated = await admitted.Task.WaitAsync(TimeSpan.FromSeconds(8), cancelled.Token);
                    if (terminated && !hasExited())
                        throw new IOException("The parent could not retain the running native root; workload is being stopped.");
                }
            };
            await WriteAsync(writer, writes, new HostFrame { Kind = "evidence", Evidence = ExecutionSupport.Event(
                "backend.helper.identity", "ChangeProof.Execution.Host", "Verified unpackaged execution creator; agent launch remains native-contained.") }, CancellationToken.None);
            var execution = backend.ExecuteAsync(start.Request, evidence => WriteAsync(writer, writes,
                new HostFrame { Kind = "evidence", Evidence = peer.Redact(evidence) }, CancellationToken.None),
                new ChannelInput(input.Reader), cancelled.Token);
            var controls = Task.Run(async () =>
            {
                while (await ReadAsync(reader, cancelled.Token) is { } frame)
                {
                    switch (frame.Kind)
                    {
                        case "input" when frame.Text is { Length: <= 2048 }:
                            if (!input.Writer.TryWrite(frame.Text))
                                throw new IOException("Private input queue exceeded its bound; workload execution is being stopped.");
                            break;
                        case "closeInput":
                            input.Writer.TryComplete();
                            break;
                        case "cancel":
                            cancelled.Cancel();
                            return;
                        case "rootReady":
                            if (!admitted.TrySetResult(frame.Text == "terminated"))
                                throw new IOException("Duplicate native-root admission acknowledgement.");
                            break;
                        default:
                            throw new IOException("Invalid private input control frame.");
                    }
                }
                cancelled.Cancel();
                throw new IOException("The private parent control channel ended unexpectedly; workload execution is being stopped.");
            });
            if (await Task.WhenAny(execution, controls) == controls)
            {
                cancelled.Cancel();
                try { await execution; }
                finally { await controls; }
            }
            var result = await execution;
            await WriteAsync(writer, writes, new HostFrame { Kind = "result", Result = result }, CancellationToken.None);
            return 0;
        }
        catch (ExecutionRefusedException error)
        {
            await WriteAsync(writer, writes, new HostFrame { Kind = "refused", Text = error.Message }, CancellationToken.None);
            return 3;
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
        {
            await WriteAsync(writer, writes, new HostFrame { Kind = "cancelled" }, CancellationToken.None);
            return 2;
        }
        catch (Exception error)
        {
            await WriteAsync(writer, writes, new HostFrame
            { Kind = "error", Text = peer?.Redact(Redactor.Redact(error.Message)) ?? Redactor.Redact(error.Message) }, CancellationToken.None);
            return 1;
        }
        finally { cancelled.Cancel(); input.Writer.TryComplete(); }
    }

    private static async Task PumpInputAsync(TextReader input, TextWriter writer, SemaphoreSlim writes,
        CancellationToken cancellationToken)
    {
        await ExecutionSupport.PumpTextAsync(input, text => WriteAsync(writer, writes,
            new HostFrame { Kind = "input", Text = text }, cancellationToken), cancellationToken);
        await WriteAsync(writer, writes, new HostFrame { Kind = "closeInput" }, cancellationToken);
    }

    private static async Task<HostFrame?> ReadAsync(TextReader reader, CancellationToken cancellationToken)
    {
        var line = await ReadLineAsync(reader, MaximumFrameCharacters, cancellationToken);
        if (line is null) return null;
        return JsonSerializer.Deserialize<HostFrame>(line, Json) ?? throw new IOException("Empty private execution frame.");
    }

    private static async Task<string?> ReadLineAsync(TextReader reader, int limit, CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var character = new char[1];
        while (await reader.ReadAsync(character, cancellationToken) != 0)
        {
            if (character[0] == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length == limit) throw new IOException("Private execution frame exceeded its bound.");
            line.Append(character[0]);
        }
        return line.Length == 0 ? null : line.ToString();
    }

    internal static void ValidateInstallationGrants(LaunchRequest request, string installation)
    {
        var installed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installation)) + Path.DirectorySeparatorChar;
        RejectReparseAncestors(installed);
        foreach (var grant in request.Policy.WritablePaths.Append(request.WorkingDirectory))
        {
            if (!Path.IsPathFullyQualified(grant))
                throw new ExecutionRefusedException("Writable policy paths must be absolute.");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(grant)) + Path.DirectorySeparatorChar;
            RejectReparseAncestors(root);
            if (installed.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith(installed, StringComparison.OrdinalIgnoreCase))
                throw new ExecutionRefusedException("Writable workload grants must not overlap the trusted application installation.");
        }
    }

    private static void RejectReparseAncestors(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new ExecutionRefusedException("Execution-host installation and writable grants must not traverse reparse-point directories.");
    }

    private sealed class OwnedCaptureDirectory : IDisposable
    {
        private readonly string path;
        public OwnedCaptureDirectory(string path)
        {
            this.path = path;
            Directory.CreateDirectory(path);
        }
        public void Dispose()
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    private static async Task WriteAsync(TextWriter writer, SemaphoreSlim writes, HostFrame frame, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(frame, Json);
        if (json.Length > MaximumFrameCharacters) throw new IOException("Private execution frame exceeded its bound.");
        await writes.WaitAsync(cancellationToken);
        try
        {
            await writer.WriteLineAsync(json.AsMemory(), cancellationToken);
            await writer.FlushAsync(cancellationToken);
        }
        finally { writes.Release(); }
    }

    private sealed class ChannelInput(ChannelReader<string> reader) : TextReader
    {
        private string current = "";
        private int offset;
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return 0;
            while (offset == current.Length)
            {
                if (!await reader.WaitToReadAsync(cancellationToken)) return 0;
                if (!reader.TryRead(out var next)) continue;
                current = next;
                offset = 0;
            }
            var count = Math.Min(buffer.Length, current.Length - offset);
            current.AsMemory(offset, count).CopyTo(buffer);
            offset += count;
            return count;
        }
    }
}
