using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text;
using System.Threading.Channels;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChangeProof_Desktop.ViewModels;

public partial class MainPageViewModel : ObservableObject
{
    private string workspace = "";
    private string executable = "copilot";
    private string arguments = "[]";
    private string taskDescription = "";
    private string readOnlyPaths = "[]";
    private string deniedPaths = "[]";
    private string environmentVariables = "{}";
    private string status = "Ready. Choose a workspace to begin.";
    private string boundary = "Checking execution capabilities...";
    private string capabilityDetails = "";
    private string output = "";
    private string input = "";
    private string agentStatus = "";
    private bool isRunning;
    private bool inputEnabled;
    private bool observationOnly;
    private bool allowNetwork;
    private bool allowIsolatedGui;
    private bool useCopilotAcp;
    private bool useSelectedCopilotEdit;
    private string selectedEditFile = "";
    private string selectedEditWorkspace = "";
    private string search = "";
    private string summary = "Select a session from history or complete a new session.";
    private string receiptHeading = "No session selected";
    private string coverage = "";
    private string snapshotCoverage = "";
    private string findings = "";
    private string processEvidence = "";
    private string policyEvidence = "";
    private string dependencyEvidence = "";
    private string diff = "Select a changed file.";
    public string Workspace
    {
        get => workspace;
        set { if (SetProperty(ref workspace, value)) ClearSelectedEditFile(); }
    }
    public string Executable { get => executable; set => SetProperty(ref executable, value); }
    public string Arguments { get => arguments; set => SetProperty(ref arguments, value); }
    public string TaskDescription { get => taskDescription; set => SetProperty(ref taskDescription, value); }
    public string ReadOnlyPaths { get => readOnlyPaths; set => SetProperty(ref readOnlyPaths, value); }
    public string DeniedPaths { get => deniedPaths; set => SetProperty(ref deniedPaths, value); }
    public string EnvironmentVariables { get => environmentVariables; set => SetProperty(ref environmentVariables, value); }
    public string Status { get => status; set => SetProperty(ref status, value); }
    public string Boundary { get => boundary; set => SetProperty(ref boundary, value); }
    public string CapabilityDetails { get => capabilityDetails; set => SetProperty(ref capabilityDetails, value); }
    public string Output { get => output; set => SetProperty(ref output, value); }
    public string Input { get => input; set => SetProperty(ref input, value); }
    public string AgentStatus { get => agentStatus; set => SetProperty(ref agentStatus, value); }
    public bool ObservationOnly { get => observationOnly; set => SetProperty(ref observationOnly, value); }
    public bool AllowNetwork { get => allowNetwork; set => SetProperty(ref allowNetwork, value); }
    public bool AllowIsolatedGui { get => allowIsolatedGui; set => SetProperty(ref allowIsolatedGui, value); }
    public bool UseCopilotAcp { get => useCopilotAcp; set => SetProperty(ref useCopilotAcp, value); }
    public bool UseSelectedCopilotEdit { get => useSelectedCopilotEdit; set => SetProperty(ref useSelectedCopilotEdit, value); }
#if CONTAINED_COPILOT_QUALIFICATION
    public bool SelectedEditAvailable => true;
#else
    public bool SelectedEditAvailable => false;
#endif
    public bool InputEnabled { get => inputEnabled; set => SetProperty(ref inputEnabled, value); }
    public string SelectedEditFile => selectedEditFile;
    public string SelectedEditNotice => SelectedEditAvailable
        ? "QUALIFICATION ONLY. Use an approved disposable Windows 11 x64 guest. Select enforced Copilot ACP, isolated GUI, a pinned executable and an existing file. No extra grants or custom configuration."
        : "UNAVAILABLE: protected companion installation and actual packaged Copilot/model compatibility are not qualified. No selected-file access is active.";
    public string SelectedEditPolicy =>
        $"INACTIVE policy preview. Existing relative file: {(selectedEditFile.Length == 0 ? "(none selected)" : selectedEditFile)}\n" +
        $"Denied workspace root: {(selectedEditWorkspace.Length == 0 ? "(none selected)" : selectedEditWorkspace)}\n" +
        "The native builder requests write access only to that existing file and a fresh disposable agent profile; the pinned Copilot executable is read-only. " +
        "General network access and host loopback remain denied; only the capability-authenticated selected local-model peer is requested. " +
        "Native denial capture and isolated-GUI compatibility are required; host desktop/clipboard/input remain restricted.\n" +
        "Consent authorizes native write(file) for the ENTIRE SESSION, including repeated edits, not one call. " +
        "ACP permissions and host filesystem/terminal callbacks stay denied. A preview or selection is not evidence that these protections were applied.";
    public string Search { get => search; set => SetProperty(ref search, value); }
    public string Summary { get => summary; set => SetProperty(ref summary, value); }
    public string ReceiptHeading { get => receiptHeading; set => SetProperty(ref receiptHeading, value); }
    public string Coverage { get => coverage; set => SetProperty(ref coverage, value); }
    public string SnapshotCoverage { get => snapshotCoverage; set => SetProperty(ref snapshotCoverage, value); }
    public string Findings { get => findings; set => SetProperty(ref findings, value); }
    public string ProcessEvidence { get => processEvidence; set => SetProperty(ref processEvidence, value); }
    public string PolicyEvidence { get => policyEvidence; set => SetProperty(ref policyEvidence, value); }
    public string DependencyEvidence { get => dependencyEvidence; set => SetProperty(ref dependencyEvidence, value); }
    public string Diff { get => diff; set => SetProperty(ref diff, value); }
    public bool IsRunning
    {
        get => isRunning;
        set
        {
            if (SetProperty(ref isRunning, value)) OnPropertyChanged(nameof(CanConfigure));
        }
    }
    public ObservableCollection<string> Timeline { get; } = [];
    public ObservableCollection<SessionRow> Sessions { get; } = [];
    public ObservableCollection<ChangeRow> Changes { get; } = [];
    public SessionReceipt? SelectedReceipt { get; private set; }
    public bool CanConfigure => !IsRunning;
    public bool HasReceipt => SelectedReceipt is not null;

    public void SelectEditFile(string absoluteFile)
    {
        ClearSelectedEditFile();
        if (!Directory.Exists(Workspace) || !Path.IsPathFullyQualified(absoluteFile) || !File.Exists(absoluteFile))
            throw new InvalidOperationException("Choose an existing ordinary file inside the selected workspace.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Workspace));
        var relative = Path.GetRelativePath(root, Path.GetFullPath(absoluteFile));
        CopilotEditScope.ValidateRelativeFile(relative);
        var current = Path.GetFullPath(absoluteFile);
        while (true)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Selected edit files and their workspace ancestors cannot be reparse points.");
            var parent = Path.GetDirectoryName(current);
            if (parent is null) break;
            current = parent;
        }
        selectedEditFile = relative;
        selectedEditWorkspace = root;
        OnPropertyChanged(nameof(SelectedEditFile));
        OnPropertyChanged(nameof(SelectedEditPolicy));
    }

    public void ClearSelectedEditFile()
    {
        if (selectedEditFile.Length == 0) return;
        selectedEditFile = "";
        selectedEditWorkspace = "";
        OnPropertyChanged(nameof(SelectedEditFile));
        OnPropertyChanged(nameof(SelectedEditPolicy));
    }

    public LaunchRequest CreateSelectedEditDraft(bool confirmSessionScopedWrite = false)
    {
        if (!confirmSessionScopedWrite)
            throw new ExecutionRefusedException("Session-scoped write consent is required; selecting a file does not grant permission.");
        if (selectedEditFile.Length == 0 ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Workspace)), selectedEditWorkspace, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(selectedEditWorkspace, selectedEditFile)))
            throw new ExecutionRefusedException("Select the existing file again; the workspace or file changed.");
        if (ObservationOnly || AllowNetwork || !AllowIsolatedGui || !UseCopilotAcp || !Path.IsPathFullyQualified(Executable) ||
            string.IsNullOrWhiteSpace(TaskDescription) || TaskDescription.Length > 8192)
            throw new ExecutionRefusedException("The selected-file draft requires an absolute pinned Copilot path, a bounded task and explicitly enforced ACP/local-model/isolated-GUI policy without broad networking.");
        var args = JsonSerializer.Deserialize<string[]>(Arguments);
        var environment = JsonSerializer.Deserialize<Dictionary<string, string>>(EnvironmentVariables);
        if (args is null || args.Length != 0 || environment is null || environment.Count != 0 ||
            ParsePaths(ReadOnlyPaths).Length != 0 || ParsePaths(DeniedPaths).Length != 0)
            throw new ExecutionRefusedException("Selected-file drafts cannot contain custom arguments, environment or extra path grants.");
        return new LaunchRequest
        {
            Executable = Path.GetFullPath(Executable), WorkingDirectory = selectedEditWorkspace, Task = TaskDescription,
            Policy = new ExecutionPolicy
            {
                Mode = ExecutionMode.Enforced, AllowLocalModel = true,
                AllowIsolatedGui = true, RequireDenialCapture = true
            }
        };
    }

    public void RequireSelectedEditAvailable()
    {
        if (!SelectedEditAvailable) throw new ExecutionRefusedException(SelectedEditNotice);
    }

    public LaunchRequest CreateRequest()
    {
        if (UseSelectedCopilotEdit || SelectedEditFile.Length != 0)
        {
            RequireSelectedEditAvailable();
            throw new ExecutionRefusedException("Selected-file sessions must use the dedicated native edit builder, never the ordinary workspace-write launch.");
        }
        if (!Directory.Exists(Workspace))
            throw new InvalidOperationException("Choose an existing workspace folder.");
        if (string.IsNullOrWhiteSpace(Executable))
            throw new InvalidOperationException("An executable name or absolute path is required.");
        var args = JsonSerializer.Deserialize<string[]>(Arguments)
            ?? throw new InvalidOperationException("Arguments must be a JSON string array.");
        if (args.Any(a => a is null))
            throw new InvalidOperationException("Arguments cannot contain null values.");
        if (UseCopilotAcp)
        {
            if (!args.Contains("--acp", StringComparer.Ordinal)) args = [.. args, "--acp"];
            if (!args.Contains("--stdio", StringComparer.Ordinal)) args = [.. args, "--stdio"];
        }
        var readOnly = ParsePaths(ReadOnlyPaths);
        var denied = ParsePaths(DeniedPaths);
        var environment = JsonSerializer.Deserialize<Dictionary<string, string>>(EnvironmentVariables)
            ?? throw new InvalidOperationException("Environment must be a JSON string-to-string object.");
        if (environment.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null))
            throw new InvalidOperationException("Environment names and values cannot be null or empty names.");
        return new LaunchRequest
        {
            Executable = Executable.Trim(), Arguments = args,
            WorkingDirectory = Path.GetFullPath(Workspace), Task = TaskDescription,
            Environment = environment,
            Policy = new ExecutionPolicy
            {
                Mode = ObservationOnly ? ExecutionMode.ObservationOnly : ExecutionMode.Enforced,
                AllowNetwork = AllowNetwork,
                AllowIsolatedGui = !ObservationOnly && AllowIsolatedGui,
                WritablePaths = new[] { Path.GetFullPath(Workspace) },
                ReadOnlyPaths = readOnly, DeniedPaths = denied,
                RequireDenialCapture = !ObservationOnly
            }
        };
    }

    private static string[] ParsePaths(string json)
    {
        var paths = JsonSerializer.Deserialize<string[]>(json)
            ?? throw new InvalidOperationException("Permission paths must be JSON string arrays.");
        if (paths.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("Permission paths cannot contain empty or null values.");
        if (paths.Any(path => !Path.IsPathFullyQualified(path)))
            throw new InvalidOperationException("Permission paths must be absolute.");
        return paths.Select(Path.GetFullPath).ToArray();
    }

    public void AddEvent(EvidenceEvent item)
    {
        if (Timeline.Count >= 1000) Timeline.RemoveAt(0);
        Timeline.Add(EscapeForDisplay($"{item.Timestamp:HH:mm:ss}  [{item.Source} / {item.Kind}]  {item.Message}  (evidence {item.Id})"));
        if (item.Kind is "agent.status" or "agent.error")
            AgentStatus = EscapeForDisplay(item.Message);
        if (item.Kind.Contains("stdout", StringComparison.OrdinalIgnoreCase) ||
            item.Kind.Contains("stderr", StringComparison.OrdinalIgnoreCase))
        {
            Output += EscapeForDisplay(item.Message) +
                (item.Kind == "stdout" && item.Source.StartsWith("Copilot ACP", StringComparison.Ordinal) ? "" : Environment.NewLine);
            if (Output.Length > 100_000) Output = "[Earlier output omitted from this view]\n" + Output[^80_000..];
        }
    }

    public void SelectReceipt(SessionReceipt receipt)
    {
        SelectedReceipt = receipt;
        OnPropertyChanged(nameof(HasReceipt));
        ReceiptHeading = $"{receipt.StartedAt.ToLocalTime():g}  |  {receipt.Status}  |  {receipt.Id}";
        Summary = EscapeForDisplay(receipt.Summary);
        var incompletePaths = receipt.Baseline.IncompletePaths
            .Concat(receipt.Final?.IncompletePaths ?? Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        SnapshotCoverage = incompletePaths.Length > 0 || receipt.Baseline.Errors.Count > 0 || receipt.Final?.Errors.Count > 0
            ? "INCOMPLETE snapshot coverage: unreadable or unenumerated resources were omitted. Missing observations are not proof of deletion."
            : receipt.Final is null ? "Final snapshot unavailable; no complete-comparison claim."
            : "No snapshot read failures recorded within the configured scope. Exclusions and collector limitations still apply.";
        Coverage = $"Containment: {(receipt.Contained ? "enforced by backend" : "NOT contained")}\n" +
            $"Requested policy: {receipt.Launch.Policy.Mode}\nWorkspace: {receipt.Launch.WorkingDirectory}\n" +
            $"Isolated GUI compatibility requested: {receipt.Launch.Policy.AllowIsolatedGui} (not host desktop access)\n" +
            $"Executable: {receipt.Launch.Executable}\nAgent version: {receipt.AgentVersion ?? "not captured"}\n" +
            $"Exit code: {receipt.ExitCode?.ToString() ?? "not available"}\n" +
            $"Baseline record timestamp: {receipt.Baseline.CapturedAt:O} (not proof of complete capture; see limitations)\nFinal snapshot captured: {receipt.Final is not null}\n\n" +
            "Pre-existing Git state at baseline:\n" + (receipt.Baseline.GitStatus ?? "Git status unavailable; no clean-state claim.") +
            "\n\nRequested network access: " + (receipt.Launch.Policy.AllowNetwork ? "allow" : "deny") +
            " (not enforcement in observation-only mode).\n\n" +
            string.Join("\n", receipt.Limitations.Select(x => "- " + x)) +
            "\n\nNo network packet collector or independent shell-command interception is provided by this desktop. " +
            "File differences establish state changes, not exclusive agent attribution. " +
            "Local AI is optional; the deterministic receipt remains usable without a model.";
        if (receipt.Launch.Policy.AllowLocalModel)
            Coverage += "\nPackaged local model peer requested. Review localmodel.usage, process and denial evidence separately.\n" +
                $"Requested writable paths: {string.Join("; ", receipt.Launch.Policy.WritablePaths)}\n" +
                $"Denied paths: {string.Join("; ", receipt.Launch.Policy.DeniedPaths)}";
        if (incompletePaths.Length > 0)
            Coverage += "\n\nUnreadable or unenumerated snapshot paths:\n" +
                string.Join("\n", incompletePaths.Select(path => path.Length == 0 ? "(workspace enumeration)" : path));
        Findings = receipt.Findings.Count == 0 ? "No review findings recorded. This does not imply the session was safe." :
            string.Join("\n\n", receipt.Findings.Select(f => EscapeForDisplay(
                $"{f.Title} [{(f.Verified ? "evidence-linked" : "unverified")}]\n{f.Detail}\nEvidence: {string.Join(", ", f.EvidenceIds)}")));
        ProcessEvidence = FormatEvents(receipt.Events);
        PolicyEvidence = FormatEvents(receipt.Events.Where(e =>
            e.Kind.Contains("den", StringComparison.OrdinalIgnoreCase) ||
            e.Kind.Contains("policy", StringComparison.OrdinalIgnoreCase)));
        DependencyEvidence = string.Join("\n", receipt.Changes.Where(c => c.DependencyManifest || c.Lockfile)
            .Select(c => $"{c.Kind}: {c.Path} (evidence {c.Id})"));
        if (DependencyEvidence.Length == 0) DependencyEvidence = "No supported manifest/lockfile changes recorded.";
        DependencyEvidence += "\n\nA changed manifest is not proof of a successful dependency installation.";
        Changes.Clear();
        foreach (var change in receipt.Changes) Changes.Add(new(change));
        Diff = "Select a changed file. Diffs may contain sensitive source text.";
    }

    public void ClearReceipt()
    {
        SelectedReceipt = null;
        OnPropertyChanged(nameof(HasReceipt));
        ReceiptHeading = "No session selected";
        Summary = "Select a session from history or complete a new session.";
        Coverage = SnapshotCoverage = Findings = ProcessEvidence = PolicyEvidence = DependencyEvidence = "";
        Changes.Clear();
        Diff = "Select a changed file.";
    }

    private static string FormatEvents(IEnumerable<EvidenceEvent> events)
    {
        var lines = events.Select(e => $"{e.Timestamp:O}  {e.Kind}  PID {e.ProcessId?.ToString() ?? "?"}\n" +
            $"Source: {e.Source} | Evidence: {e.Id}\n{e.Message}");
        return EscapeForDisplay(string.Join("\n\n", lines.DefaultIfEmpty("No matching events recorded. Absence of events is not proof of absence.")));
    }

    public static string EscapeForDisplay(string value)
    {
        var result = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))
                result.Append("\\u").Append(((int)character).ToString("x4"));
            else result.Append(character);
        }
        return result.ToString();
    }
}

public sealed record SessionRow(SessionReceipt Receipt)
{
    public string Label => $"{Receipt.StartedAt.ToLocalTime():g}  |  {Receipt.Status}  |  {Receipt.Launch.Executable}";
    public string Detail => $"{Receipt.Launch.WorkingDirectory}  |  {Receipt.Changes.Count} changes  |  {Receipt.Id}";
}

public sealed record ChangeRow(FileChange Change)
{
    public string Label => $"{Change.Kind}  {Change.Path}";
    public string Detail => $"Evidence {Change.Id} | {Change.Attribution}";
}

public sealed class SessionInput : TextReader
{
    private readonly Channel<string> channel = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private string pending = "";
    private int offset;
    public void Send(string value)
    {
        if (!channel.Writer.TryWrite(value)) throw new InvalidOperationException("Session input is closed.");
    }
    public void Complete() => channel.Writer.TryComplete();
    public override Task<string?> ReadLineAsync() => ReadLineAsync(CancellationToken.None).AsTask();
    public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var buffer = new char[1];
        while (await ReadAsync(buffer.AsMemory(), cancellationToken) != 0)
        {
            if (buffer[0] == '\n') return line.ToString();
            if (buffer[0] != '\r') line.Append(buffer[0]);
        }
        return line.Length == 0 ? null : line.ToString();
    }
    public override Task<int> ReadAsync(char[] buffer, int index, int count) =>
        ReadAsync(buffer.AsMemory(index, count)).AsTask();
    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.Length == 0) return 0;
        while (offset >= pending.Length)
        {
            if (!await channel.Reader.WaitToReadAsync(cancellationToken)) return 0;
            if (!channel.Reader.TryRead(out var line)) continue;
            pending = line + Environment.NewLine;
            offset = 0;
        }
        var count = Math.Min(buffer.Length, pending.Length - offset);
        pending.AsMemory(offset, count).CopyTo(buffer);
        offset += count;
        return count;
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) Complete();
        base.Dispose(disposing);
    }
}
