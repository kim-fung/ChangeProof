#if CONTAINED_COPILOT_QUALIFICATION
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;
using ChangeProof.Review;

namespace ChangeProof_Desktop;

internal static class QualificationSession
{
    internal const string Model = "qwen3-1.7b-generic-cpu:2";
    private const string ManifestHash = "256D834FE1C72D0A126C4E386084BDD31E721332C532AF7ECA5578F32F619D18";

    internal static Uri Endpoint(string port)
    {
        if (!ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == 0)
            throw new ExecutionRefusedException("Enter the numeric port of the approved local model service (1-65535).");
        return new Uri($"http://127.0.0.1:{number}/v1");
    }

    internal static void VerifyManifest(Stream manifest)
    {
        if (manifest.Length != 178348 || Convert.ToHexString(SHA256.HashData(manifest)) != ManifestHash)
            throw new ExecutionRefusedException("The packaged companion manifest does not match the qualification pin.");
    }

    private static void RequirePackagedParent()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new ExecutionRefusedException("Qualification requires native Windows 11 x64.");
        var identity = CliCompanion.ReadIdentity();
        if (identity.IsUnpackaged || identity.IsElevated)
            throw new ExecutionRefusedException("Use the installed qualification package without elevation.");
    }

    internal static LaunchRequest MarkerRequest(string temporaryFolder) => new()
    {
        Executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
        WorkingDirectory = Path.Combine(temporaryFolder, "ChangeProof-control-" + Guid.NewGuid().ToString("N")),
        Arguments = new[] { "/d", "/q", "/c", "echo CONTROL>marker.txt" },
        Task = "Companion refusal control only: a workload start would create marker.txt.",
        Policy = new() { Mode = ExecutionMode.Enforced, AllowLocalModel = true, AllowIsolatedGui = true, RequireDenialCapture = true }
    };

    internal static async Task<SessionReceipt> RunAsync(SessionStore store, string temporaryFolder, Uri endpoint,
        Func<EvidenceEvent, Task> onEvent, CancellationToken token, (LaunchRequest Draft, string File)? edit)
    {
        RequirePackagedParent();
        using var manifest = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "ChangeProof.Companion.json"));
        VerifyManifest(manifest);
        await using var bridge = await LocalModelBridge.StartAsync(endpoint, Model, token, temporaryFolder);
        IExecutionBackend backend = new MxcExecutionBackend(localModelBridge: bridge);
        LaunchRequest request;
        if (edit is { } selected)
        {
            request = bridge.PrepareCopilotEditRequest(selected.Draft, selected.File,
                confirmSessionScopedWrite: true, receiptStore: store);
            backend = new CopilotAcpBackend(backend);
        }
        else
        {
            // Never use the chosen repository, executable or arguments for the negative control.
            request = MarkerRequest(temporaryFolder);
            Directory.CreateDirectory(request.WorkingDirectory);
            if (Directory.EnumerateFileSystemEntries(request.WorkingDirectory).Any())
                throw new ExecutionRefusedException("Refusal control requires an empty marker directory.");
        }
        var service = new SessionService(store, backend, reviewer: ReceiptReview.Analyze);
        return await service.RunAsync(request, onEvent, input: null, cancellationToken: token);
    }
}
#endif
