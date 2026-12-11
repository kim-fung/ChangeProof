using System.Diagnostics;
using ChangeProof.Core;
using static ChangeProof.Execution.Windows.ExecutionSupport;

namespace ChangeProof.Execution.Windows;

public sealed class ObservationOnlyBackend : IExecutionBackend
{
    private const string Source = "System.Diagnostics.Process";
    private static readonly string[] Limitations =
    [
        "OBSERVATION ONLY: no filesystem, network, registry or credential isolation is enforced.",
        "Only the launched root process lifecycle and redirected stdout/stderr are observed; child processes and shell built-ins are not independently traced.",
        "Redirected UTF-8 streams are not a terminal emulator; fullscreen UI and interactive authentication are not validated.",
        "Output is untrusted and may contain secrets; redaction is required before storage or export.",
        "Termination is best-effort process-tree termination; detached descendants may escape observation."
    ];

    public BackendCapability GetCapability() => new("Observation only", true, false, false, Limitations);

    public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request,
        Func<EvidenceEvent, Task> onEvent, TextReader? input = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onEvent);
        if (request.Policy.Mode != ExecutionMode.ObservationOnly)
            throw new ExecutionRefusedException("Observation-only execution requires explicit ObservationOnly policy; enforced requests are never downgraded.");
        if (request.Policy.AllowLocalModel)
            throw new ExecutionRefusedException("The selected model-only bridge policy requires enforced execution.");
        var workspace = Validate(request);
        var executable = ExecutableDiscovery.Resolve(request.Executable)
            ?? throw new FileNotFoundException("The selected executable was not found on the configured PATH or absolute path.");
        cancellationToken.ThrowIfCancellationRequested();
        await onEvent(Event("coverage", Source, string.Join(" ", Limitations)));
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        startInfo.Environment.Clear();
        foreach (var pair in request.Environment) startInfo.Environment[pair.Key] = pair.Value;
        foreach (var argument in request.Arguments) startInfo.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new IOException("The workload process could not be started.");
        var pid = process.Id;
        using var ioCancellation = new CancellationTokenSource();
        Task? inputTask = null;
        Task? stdout = null;
        Task? stderr = null;
        var cancelled = false;
        try
        {
            await onEvent(Event("process.started", Source,
                $"{Path.GetFileName(executable)} started; arguments omitted to avoid recording credentials.", pid));
            stdout = PumpOutputAsync(process.StandardOutput.BaseStream, "stdout", Source, pid, onEvent, ioCancellation.Token);
            stderr = PumpOutputAsync(process.StandardError.BaseStream, "stderr", Source, pid, onEvent, ioCancellation.Token);
            if (input is null) process.StandardInput.Close();
            else inputTask = PumpInputAsync(input, process.StandardInput.BaseStream, ioCancellation.Token);
            try { await SuperviseAsync(process.WaitForExitAsync(cancellationToken), stdout, stderr, inputTask); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                Kill(process);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            await MxcExecutionBackend.FinishStreamsAsync(stdout, stderr, inputTask, ioCancellation, onEvent);
            await onEvent(Event("process.exited", Source, cancelled ? "Root workload terminated after cancellation." : "Root workload exited.", pid, process.ExitCode));
            return new(process.ExitCode, false, cancelled, Limitations);
        }
        finally
        {
            ioCancellation.Cancel();
            Kill(process);
        }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
    }

    internal static async Task DrainAsync(Task stdout, Task stderr, Task? input,
        CancellationToken stopped, Func<EvidenceEvent, Task> onEvent)
    {
        foreach (var task in new[] { stdout, stderr, input }.OfType<Task>())
        {
            try { await task; }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
            catch (IOException)
            {
                await onEvent(Event("collector.failure", "stdio", "A redirected stream closed before collection completed; output may be incomplete."));
            }
        }
    }
}
