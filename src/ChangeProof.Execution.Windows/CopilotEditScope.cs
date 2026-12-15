using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Collections.ObjectModel;
using ChangeProof.Core;

namespace ChangeProof.Execution.Windows;

/// <summary>Staging-only, explicit session-scoped consent for a pinned native editor.</summary>
public sealed class CopilotEditScope : IDisposable
{
    public const string ExecutableSha256 = "30FADCC84D79B058729CE10F6FAD55216F35189FC0CFBF946E6B2001A3EA9D19";
    private readonly CliCompanion.Pins pins;
    private readonly string executable;
    private readonly string workspace;
    private LaunchRequest? prepared;

    private CopilotEditScope(CliCompanion.Pins pins, string executable, string workspace, string relative)
    {
        this.pins = pins;
        this.executable = executable;
        this.workspace = workspace;
        RelativeFile = relative;
        AbsoluteFile = Path.Combine(workspace, relative);
    }

    public string RelativeFile { get; }
    public string AbsoluteFile { get; }

    public static CopilotEditScope Create(LaunchRequest request, string selectedRelativeFile,
        bool confirmSessionScopedWrite = false)
    {
        if (!confirmSessionScopedWrite)
            throw Refused("Explicit consent to session-scoped native write permission is required; this is not a one-call approval.");
        if (!OperatingSystem.IsWindows() || request.Policy.Mode != ExecutionMode.Enforced ||
            !request.Policy.AllowLocalModel || !request.Policy.AllowIsolatedGui || request.Policy.AllowNetwork)
            throw Refused("The native edit profile requires Windows enforced model-only policy with explicit isolated-GUI compatibility.");
        if (request.Arguments.Count != 0 || request.Environment.Count != 0 ||
            request.Policy.ReadOnlyPaths.Count != 0 || request.Policy.WritablePaths.Count != 0 ||
            request.Policy.DeniedPaths.Count != 0)
            throw Refused("The native edit profile cannot be combined with custom arguments, environment or additional path grants.");
        if (string.IsNullOrWhiteSpace(request.Task) || request.Task.Length > 8192)
            throw Refused("Provide a bounded human-readable task before selecting the native edit profile.");
        ValidateRelativeFile(selectedRelativeFile);
        if (!Path.IsPathFullyQualified(request.WorkingDirectory) || !Path.IsPathFullyQualified(request.Executable))
            throw Refused("The workspace and pinned Copilot executable must be explicit absolute paths.");
        var pins = new CliCompanion.Pins();
        try
        {
            var workspace = pins.PinDirectoryTree(request.WorkingDirectory);
            var selected = pins.PinFile(Path.Combine(workspace, selectedRelativeFile), allowWrites: true);
            CliCompanion.Pins.RequireSingleLink(selected);
            var executable = Path.GetFullPath(request.Executable);
            if (executable.StartsWith(Path.TrimEndingDirectorySeparator(workspace) + '\\', StringComparison.OrdinalIgnoreCase))
                throw Refused("The pinned agent executable must be outside the editable workspace.");
            var binary = pins.PinFile(executable);
            CliCompanion.Pins.RequireSingleLink(binary);
            if (Convert.ToHexString(SHA256.HashData(binary)) != ExecutableSha256)
                throw Refused("The native edit profile requires the exact qualified Copilot 1.0.121 Windows x64 executable.");
            return new(pins, executable, workspace, selectedRelativeFile);
        }
        catch
        {
            pins.Dispose();
            throw;
        }
    }

    /// <summary>Validates literal permission-path syntax only; does not inspect files, grant access or prepare execution.</summary>
    public static void ValidateRelativeFile(string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Length > 240 || relative.Contains('/'))
            throw Refused("Select an existing ordinary Windows relative file, not a pattern or absolute path.");
        var segments = relative.Split('\\');
        if (segments.Length > 8)
            throw Refused("The selected relative path exceeds the supported depth.");
        for (var index = 0; index < segments.Length; index++)
        {
            var pattern = index == segments.Length - 1
                ? @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\.[A-Za-z0-9]{1,10}\z"
                : @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z";
            if (!Regex.IsMatch(segments[index], pattern, RegexOptions.CultureInvariant))
                throw Refused("The selected path must use plain ASCII components without permission-pattern syntax.");
            var stem = segments[index].Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                    stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9'))
                throw Refused("Reserved Windows device names cannot be selected.");
        }
    }

    internal LaunchRequest Apply(LaunchRequest profile, SessionStore? receiptStore = null)
    {
        if (prepared is not null) throw Refused("A scoped edit profile can be prepared only once.");
        var arguments = profile.Arguments.ToList();
        var available = arguments.IndexOf("--available-tools");
        if (available < 0 || available + 1 >= arguments.Count)
            throw Refused("The base Copilot profile did not provide its fixed tool filter.");
        arguments[available + 1] = "edit";
        arguments.AddRange(["--allow-tool", "write(" + RelativeFile.Replace('\\', '/') + ")", "--deny-tool", "shell"]);
        // SessionService appends this exact denial. Bind it before freezing the launch,
        // rather than accepting arbitrary policy changes at execution time.
        string[] denied = receiptStore is null ? [workspace] : [workspace, receiptStore.Root];
        prepared = profile with
        {
            Executable = executable, WorkingDirectory = workspace,
            Arguments = Array.AsReadOnly(arguments.ToArray()),
            Environment = new ReadOnlyDictionary<string, string>(profile.Environment.ToDictionary()),
            Policy = profile.Policy with
            {
                ReadOnlyPaths = Array.AsReadOnly(new[] { executable }),
                WritablePaths = Array.AsReadOnly(profile.Policy.WritablePaths.Append(AbsoluteFile).ToArray()),
                DeniedPaths = Array.AsReadOnly(denied), RequireDenialCapture = true
            }
        };
        return prepared;
    }

    internal void ValidateExecution(LaunchRequest request)
    {
        if (prepared is null || request.Executable != prepared.Executable ||
            request.WorkingDirectory != prepared.WorkingDirectory || request.Task != prepared.Task ||
            request.Policy.Mode != prepared.Policy.Mode || request.Policy.AllowNetwork ||
            !request.Policy.AllowLocalModel || !request.Policy.AllowIsolatedGui || !request.Policy.RequireDenialCapture ||
            !request.Arguments.SequenceEqual(prepared.Arguments) ||
            !request.Policy.ReadOnlyPaths.SequenceEqual(prepared.Policy.ReadOnlyPaths) ||
            !request.Policy.WritablePaths.SequenceEqual(prepared.Policy.WritablePaths) ||
            !request.Policy.DeniedPaths.SequenceEqual(prepared.Policy.DeniedPaths) ||
            request.Environment.Count != prepared.Environment.Count ||
            request.Environment.Any(pair => !prepared.Environment.TryGetValue(pair.Key, out var value) || pair.Value != value))
            throw Refused("The approved native edit launch boundary was modified after preparation.");
    }

    public void Dispose() => pins.Dispose();
    private static ExecutionRefusedException Refused(string reason) => new("Scoped Copilot edit refused: " + reason);
}
