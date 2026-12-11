using ChangeProof.Core;

namespace ChangeProof.Execution.Windows;

public interface ILocalModelBridge
{
    bool IsActive { get; }
    Task<ExecutionResult> ExecuteAsync(LaunchRequest request, string? denialOutputDirectory,
        Func<EvidenceEvent, Task> onEvent, TextReader? input, CancellationToken cancellationToken);
}
