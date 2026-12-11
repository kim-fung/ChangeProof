using ChangeProof.Core;
using Microsoft.Mxc.Sdk.V1;
using static ChangeProof.Execution.Windows.ExecutionSupport;
using CoreResult = ChangeProof.Core.ExecutionResult;
using BackendCapability = ChangeProof.Core.BackendCapability;
using NativeCapability = Microsoft.Mxc.Sdk.V1.BackendCapability;

namespace ChangeProof.Execution.Windows;

public sealed class MxcExecutionBackend : IExecutionBackend
{
    private const string Source = "Microsoft.Mxc.Sdk/1.2.0/ProcessContainer";
    private readonly string denialOutputDirectory;
    private readonly bool defaultDenialDirectory;
    private readonly LocalModelBridge? localModelBridge;
    private readonly TrustedModelPeer? trustedPeer;
    internal Func<int, Func<bool>, Task>? BeforeRootEvidence { get; init; }
    private static readonly string[] Limitations =
    [
        "Only root process lifecycle and redirected streams are observed; no independent child-process or shell-command tracing.",
        "Redirected streams are not ConPTY terminal emulation; full-screen agents and authentication are not validated.",
        "Denial capture depends on host capability and is not complete system-wide monitoring.",
        "MXC Windows release binaries send Required diagnostic telemetry to Microsoft; ChangeProof does not control that SDK behavior.",
        "ProcessContainer shares the host filesystem: only the explicitly granted paths are permitted, not a disposable workspace clone."
    ];

    public MxcExecutionBackend(string? denialOutputDirectory = null, LocalModelBridge? localModelBridge = null)
    {
        this.localModelBridge = localModelBridge;
        defaultDenialDirectory = denialOutputDirectory is null;
        this.denialOutputDirectory = Path.GetFullPath(denialOutputDirectory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChangeProof", "captures"));
    }

    internal MxcExecutionBackend(TrustedModelPeer peer, string? denialOutputDirectory)
        : this(denialOutputDirectory) => trustedPeer = peer;

    public BackendCapability GetCapability()
    {
        if (!OperatingSystem.IsWindows())
            return new("MXC ProcessContainer", false, false, false, ["Windows is required.", .. Limitations]);
        try
        {
            var backend = GetNativeBackend();
            var probe = MxcContainer.Probe();
            var available = backend is not null && probe.Error is null &&
                probe.Tier == IsolationTier.BaseContainer && probe.NeedsDaclAugmentation != true;
            var details = new List<string>(Limitations);
            if (!available)
                details.Add("A native BaseContainer without host DACL augmentation is required; this host did not pass the runtime probe.");
            details.Add(backend?.Capabilities.Contains(NativeCapability.CaptureDenials) == true
                ? "Host advertises native deny-and-record capture."
                : "Native denial capture is unavailable on this host.");
            details.Add(HasIsolatedGuiSupport(probe)
                ? "Explicit isolated-GUI compatibility is available; disabled by default."
                : "Isolated-GUI compatibility is unavailable: required UI restriction capabilities were not all advertised.");
            return new("MXC ProcessContainer", available, available, false, details);
        }
        catch (Exception error) when (IsRuntimeUnavailable(error))
        {
            return new("MXC ProcessContainer", false, false, false,
                ["MXC runtime probing failed (" + error.GetType().Name + "); no workload was launched.", .. Limitations]);
        }
    }

    public async Task<CoreResult> ExecuteAsync(LaunchRequest request,
        Func<EvidenceEvent, Task> onEvent, TextReader? input = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onEvent);
        if (request.Policy.Mode != ExecutionMode.Enforced)
            throw new ExecutionRefusedException("Use ObservationOnlyBackend for explicitly uncontained execution.");
        if (request.Policy.AllowIsolatedGui && request.Policy.AllowNetwork)
            throw new ExecutionRefusedException("Isolated-GUI compatibility requires network-deny policy; no workload was launched.");
        if (request.Policy.AllowLocalModel &&
            (request.Policy.AllowNetwork || (trustedPeer is null && (localModelBridge is null || !localModelBridge.IsActive))))
            throw new ExecutionRefusedException("Local-model-only policy requires a live in-process packaged bridge and excludes broad networking.");
        if (!request.Policy.AllowLocalModel && localModelBridge is not null)
            throw new ExecutionRefusedException("A local-model bridge requires explicit AllowLocalModel policy.");
        var workspace = Validate(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Policy.AllowLocalModel && localModelBridge is not null)
        {
            var peer = localModelBridge.ClaimExecution();
            try
            {
                var captures = defaultDenialDirectory
                    ? Path.Combine(Path.GetDirectoryName(localModelBridge.ProfileRoot)!, "ChangeProof-captures")
                    : denialOutputDirectory;
                return await TrustedExecutionHost.ExecuteAsync(request, peer, captures,
                    evidence => onEvent(peer.Redact(evidence)), input, cancellationToken);
            }
            finally
            {
                await localModelBridge.StopAsync();
                await onEvent(Event("localmodel.usage", "ChangeProof.LocalModelBridge",
                    $"Selected local text completion requests completed: {localModelBridge.CompletedCompletions}; rejected: {localModelBridge.RejectedRequests}; failed: {localModelBridge.FailedRequests}. Session listener stopped; request content and session capability were not logged."));
                if (localModelBridge.FailedRequests > 0)
                    await onEvent(Event("agent.error", "ChangeProof.LocalModelBridge",
                        "Selected local inference transport failed; root exit and end_turn do not establish model/task success."));
            }
        }
        if (!GetCapability().Available)
            throw new ExecutionRefusedException("MXC native containment is unavailable; execution refused. Observation-only mode must be selected explicitly.");
        var executable = ExecutableDiscovery.Resolve(request.Executable)
            ?? throw new FileNotFoundException("The selected executable was not found.");
        var backend = GetNativeBackend()!;
        var capture = backend.Capabilities.Contains(NativeCapability.CaptureDenials);
        if (request.Policy.RequireDenialCapture && !capture)
            throw new ExecutionRefusedException("The selected policy requires denial capture, which is unavailable; no workload was launched.");
        if (request.Policy.DeniedPaths.Count > 0 && !backend.Capabilities.Contains(NativeCapability.FilesystemDeniedPaths))
            throw new ExecutionRefusedException("The host cannot enforce explicit denied paths; no workload was launched.");
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SYSTEMROOT"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            ["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        foreach (var pair in request.Environment) environment[pair.Key] = pair.Value;
        if (request.Policy.AllowLocalModel)
        {
            trustedPeer!.ConfigureNativeEnvironment(environment);
            var destination = onEvent;
            onEvent = evidence => destination(trustedPeer.Redact(evidence));
        }
        var nativeRequest = new ContainerRequest(string.Join(" ",
            new[] { Quote(executable) }.Concat(request.Arguments.Select(Quote))))
        {
            Containment = new Containment.ProcessContainer
            {
                Ui = new ProcessContainerUiPolicy
                {
                    Isolation = ProcessContainerUiIsolation.Container,
                    DesktopSystemControl = false,
                    SystemSettings = ProcessContainerSystemSettings.None,
                    Ime = false
                }
            },
            Ui = new UiPolicy
            {
                Disable = !request.Policy.AllowIsolatedGui,
                Clipboard = ClipboardPolicy.None,
                AllowInputInjection = false
            },
            WorkingDirectory = workspace,
            InheritDefaultEnvironment = false,
            Environment = environment,
            Filesystem = new FilesystemPolicy
            {
                ReadonlyPaths = request.Policy.ReadOnlyPaths.Select(ValidatePolicyPath).ToList(),
                ReadwritePaths = request.Policy.WritablePaths.Select(ValidatePolicyPath).Append(workspace).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                DeniedPaths = request.Policy.DeniedPaths.Select(ValidatePolicyPath).ToList()
            },
            Network = new NetworkPolicy
            {
                Egress = new NetworkEgressPolicy { Default = request.Policy.AllowNetwork ? NetworkAction.Allow : NetworkAction.Deny },
                Ingress = new NetworkIngressPolicy
                {
                    Default = request.Policy.AllowLocalModel ? NetworkAction.Allow : NetworkAction.Deny,
                    HostLoopback = NetworkAction.Deny
                }
            }
        };
        if (request.Policy.AllowLocalModel)
        {
            ((Containment.ProcessContainer)nativeRequest.Containment).Network =
                new ProcessContainerNetworkPolicy { AllowedProxyPeer = trustedPeer!.PackageFamilyName };
            nativeRequest.Network.RuntimeConfig = new NetworkRuntimeConfig
            { NetworkProxy = trustedPeer.Endpoint.GetLeftPart(UriPartial.Authority) };
        }
        string? denialPath = null;
        if (capture)
        {
            EnsureOutsideGrants(denialOutputDirectory, nativeRequest.Filesystem);
            denialPath = Path.Combine(denialOutputDirectory, Guid.NewGuid().ToString("N"));
            ((Containment.ProcessContainer)nativeRequest.Containment).CaptureDenials =
                new CaptureDenialsPolicy { Mode = CaptureDenialsMode.Block, RetainEtl = false };
        }
        var probe = ProbeRequiredPolicy(nativeRequest, request.Policy.AllowIsolatedGui);
        var limitations = new List<string>(Limitations);
        if (!capture) limitations.Add("Denial collector unavailable: blocked actions cannot be enumerated on this host.");
        limitations.Add(request.Policy.AllowIsolatedGui
            ? "Explicit isolated-GUI compatibility: own GUI initialization permitted; host-window handles/atoms, clipboard, input injection, desktop control, system settings and IME changes remain restricted. General network access remains denied."
            : "Strict policy: GUI subsystem initialization is disabled.");
        if (request.Policy.AllowLocalModel)
            limitations.Add($"Explicit selected-local-model scope: {trustedPeer!.Model}; endpoint {trustedPeer.Endpoint}; packaged peer {trustedPeer.PackageFamilyName}. Native proxy mode requires bidirectional privateNetworkClientServer capability; verified effective egress is only that peer's exact loopback endpoint. General host loopback and direct public/private egress remain denied. Bridge accepts bounded text chat only; no tool execution, remote media, redirects, management routes or general proxying.");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (denialPath is not null)
            {
                Directory.CreateDirectory(denialPath);
                ((Containment.ProcessContainer)nativeRequest.Containment).CaptureDenials =
                    new CaptureDenialsPolicy { Mode = CaptureDenialsMode.Block,
                        OutputPath = Path.Combine(denialPath, "denials.json"), RetainEtl = false };
                // The SDK requires an existing parent directory for the final exact-path probe.
                probe = ProbeRequiredPolicy(nativeRequest, request.Policy.AllowIsolatedGui);
            }
            await onEvent(Event("coverage", Source, string.Join(" ", limitations)));
            foreach (var _ in probe.Warnings)
                await onEvent(Event("backend.warning", Source, "MXC reported a request validation warning; capability coverage may be limited."));
            // Spawn synchronously on a worker so cancellation cannot discard an admitted native process handle.
            using var process = await Task.Run(() => MxcContainer.Spawn(nativeRequest), CancellationToken.None);
            using var ioCancellation = new CancellationTokenSource();
            var pid = checked((int)process.Id);
            var cancelled = false;
            try
            {
                if (BeforeRootEvidence is not null)
                    await BeforeRootEvidence(pid, () => process.TryGetExitCode(out _));
                await onEvent(Event("process.started", Source,
                    $"{Path.GetFileName(executable)} started in MXC; arguments omitted to avoid recording credentials.", pid));
                if (process.StandardOutput is null || process.StandardError is null || process.StandardInput is null)
                    throw new IOException("MXC did not supply the requested standard streams.");
                var stdout = PumpOutputAsync(process.StandardOutput, "stdout", Source, pid, onEvent, ioCancellation.Token);
                var stderr = PumpOutputAsync(process.StandardError, "stderr", Source, pid, onEvent, ioCancellation.Token);
                Task? inputTask = null;
                if (input is null) process.StandardInput.Close();
                else inputTask = PumpInputAsync(input, process.StandardInput, ioCancellation.Token);
                WaitResult result;
                try
                {
                    var exit = process.WaitAsync(cancellationToken);
                    await SuperviseAsync(exit, stdout, stderr, inputTask);
                    result = await exit;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    process.Kill();
                    result = await process.WaitAsync();
                }
                await FinishStreamsAsync(stdout, stderr, inputTask, ioCancellation, onEvent);
                await onEvent(Event("process.exited", Source, result.TimedOut ? "MXC workload timed out." : cancelled ? "MXC workload terminated after cancellation." : "MXC workload exited.", pid, result.ExitCode));
                foreach (var _ in process.Warnings)
                    await onEvent(Event("backend.warning", Source, "MXC reported an execution warning; monitoring coverage may be limited."));
                if (capture)
                {
                    if (process.OutputMetadata?.CaptureDenialsError is not null ||
                        process.OutputMetadata?.CaptureDenials is null || denialPath is null)
                        await onEvent(Event("collector.failure", Source, "MXC denial capture did not finalize successfully; policy evidence is incomplete."));
                    else
                    {
                        var actualReport = Path.GetFullPath(process.OutputMetadata.CaptureDenials.OutputPath);
                        if (!actualReport.StartsWith(denialPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            await onEvent(Event("collector.failure", Source, "MXC returned a denial report outside the private capture directory; report was not read."));
                        else
                            await DenialReportReader.ReadAsync(actualReport, onEvent, cancellationToken: CancellationToken.None);
                    }
                }
                return new(result.ExitCode, true, cancelled, limitations);
            }
            finally
            {
                ioCancellation.Cancel();
                if (!process.TryGetExitCode(out _)) process.Kill();
            }
        }
        finally
        {
            if (denialPath is not null && Directory.Exists(denialPath))
                Directory.Delete(denialPath, recursive: true);
        }
    }

    private static AvailableBackend? GetNativeBackend() =>
        MxcPlatform.GetAvailableBackends().FirstOrDefault(b => b.Backend == ContainmentBackend.ProcessContainer);

    private static ProbeOutput ProbeRequiredPolicy(ContainerRequest request, bool requireIsolatedGui)
    {
        ProbeOutput probe;
        try { probe = MxcContainer.Probe(request); }
        catch (MxcException error)
        {
            throw new ExecutionRefusedException("MXC rejected the exact request (" + error.Code + "); no workload was launched.", error);
        }
        if (probe.Error is not null || probe.Tier != IsolationTier.BaseContainer || probe.NeedsDaclAugmentation == true)
            throw new ExecutionRefusedException("MXC could not enforce the exact request without host DACL changes; no workload was launched.");
        if (requireIsolatedGui && !HasIsolatedGuiSupport(probe))
            throw new ExecutionRefusedException("Required clipboard, input, host-window/atom and system-control restrictions are unavailable; isolated-GUI compatibility refused.");
        return probe;
    }

    private static bool HasIsolatedGuiSupport(ProbeOutput probe)
    {
        var ui = probe.Probes?.UiCapabilities;
        return ui is not null && ui.CanBlockClipboardRead && ui.CanBlockClipboardWrite &&
            ui.CanBlockInputInjection && ui.CanBlockInputMethodChanges &&
            ui.CanBlockExternalUiObjects && ui.CanBlockGlobalUiNamespace &&
            ui.CanBlockDesktopSwitching && ui.CanBlockLogoffOrShutdown &&
            ui.CanBlockSystemParameterChanges && ui.CanBlockDisplaySettingsChanges;
    }

    private static bool IsRuntimeUnavailable(Exception error) => error is
        MxcException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or PlatformNotSupportedException;

    private static string ValidatePolicyPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ExecutionRefusedException("Policy paths must be absolute.");
        return Path.GetFullPath(path);
    }

    private static void EnsureOutsideGrants(string directory, FilesystemPolicy policy)
    {
        var protectedPath = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
        foreach (var grant in policy.ReadwritePaths.Concat(policy.ReadonlyPaths))
        {
            var prefix = Path.TrimEndingDirectorySeparator(grant) + Path.DirectorySeparatorChar;
            if (protectedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new ExecutionRefusedException("Denial reports must be stored outside all workload filesystem grants.");
        }
    }

    internal static async Task FinishStreamsAsync(Task stdout, Task stderr, Task? input,
        CancellationTokenSource ioCancellation, Func<EvidenceEvent, Task> onEvent)
    {
        try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException)
        {
            await onEvent(Event("collector.failure", "stdio", "Output did not close after root exit; detached descendants may retain pipes. Remaining output was not collected."));
        }
        finally { ioCancellation.Cancel(); }
        await ObservationOnlyBackend.DrainAsync(stdout, stderr, input, ioCancellation.Token, onEvent);
    }
}
