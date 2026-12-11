using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChangeProof.Core;

public enum ExecutionMode { Enforced, ObservationOnly }
public enum SessionStatus { Running, Completed, Failed, Cancelled, Refused, Interrupted }
public sealed record ExecutionPolicy
{
    public ExecutionMode Mode { get; init; } = ExecutionMode.Enforced;
    public bool AllowNetwork { get; init; }
    public IReadOnlyList<string> ReadOnlyPaths { get; init; } = [];
    public IReadOnlyList<string> WritablePaths { get; init; } = [];
    public IReadOnlyList<string> DeniedPaths { get; init; } = [];
    public bool RequireDenialCapture { get; init; }
    public bool AllowIsolatedGui { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowLocalModel { get; init; }
}
public sealed record LaunchRequest
{
    public string Executable { get; init; } = "";
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string WorkingDirectory { get; init; } = "";
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public ExecutionPolicy Policy { get; init; } = new();
    public string? Task { get; init; }
}
public sealed record BackendCapability(string Name, bool Available, bool SupportsContainment,
    bool SupportsInteractiveTerminal, IReadOnlyList<string> Limitations);
public sealed record EvidenceEvent
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string Kind { get; init; } = "";
    public string Source { get; init; } = "";
    public string Message { get; init; } = "";
    public int? ProcessId { get; init; }
    public int? ParentProcessId { get; init; }
    public int? ExitCode { get; init; }
}
public interface IExecutionBackend
{
    BackendCapability GetCapability();
    Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
        TextReader? input = null, CancellationToken cancellationToken = default);
}
public sealed record ExecutionResult(int? ExitCode, bool Contained, bool Cancelled,
    IReadOnlyList<string> Limitations);
// Backends may throw this only before admitting any workload, never for a child-process failure.
public sealed class ExecutionRefusedException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
}
public sealed record FileState(string Path, string Hash, long Length, string? Text);
public sealed record GitPathState(string Path, string IndexStatus, string WorktreeStatus);
public sealed record GitWorkspaceState(bool Available, IReadOnlyList<GitPathState> Paths,
    IReadOnlyList<string> Limitations);
public sealed record WorkspaceSnapshot
{
    public DateTimeOffset CapturedAt { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<FileState> Files { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
    public IReadOnlyList<string> IncompletePaths { get; init; } = [];
    public string? GitStatus { get; init; }
    public GitWorkspaceState? GitState { get; init; }
    public string? RootPathHash { get; init; }
}
public sealed record FileChange(string Id, string Kind, string Path, string? PreviousPath,
    string? BeforeHash, string? AfterHash, string? Diff, string Attribution,
    bool DependencyManifest, bool Lockfile);
public sealed record ReviewFinding(string Title, string Detail, IReadOnlyList<string> EvidenceIds,
    bool Verified = true);
public sealed record SessionReceipt
{
    public string SchemaVersion { get; init; } = "0.1";
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; init; }
    public SessionStatus Status { get; init; } = SessionStatus.Running;
    public LaunchRequest Launch { get; init; } = new();
    public bool Contained { get; init; }
    public int? ExitCode { get; init; }
    public string? AgentVersion { get; init; }
    public WorkspaceSnapshot Baseline { get; init; } = new();
    public WorkspaceSnapshot? Final { get; init; }
    public IReadOnlyList<EvidenceEvent> Events { get; init; } = [];
    public IReadOnlyList<FileChange> Changes { get; init; } = [];
    public IReadOnlyList<ReviewFinding> Findings { get; init; } = [];
    public string Summary { get; init; } = "";
    public IReadOnlyList<string> Limitations { get; init; } = [];
}
public static class ReceiptJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
}
public interface ILocalAnalyzer
{
    Task<IReadOnlyList<ReviewFinding>> AnalyzeAsync(SessionReceipt receipt, CancellationToken cancellationToken = default);
}
