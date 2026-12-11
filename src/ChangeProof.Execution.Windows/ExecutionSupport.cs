using System.Text;
using ChangeProof.Core;

namespace ChangeProof.Execution.Windows;

internal static class ExecutionSupport
{
    internal static string Validate(LaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Executable))
            throw new ArgumentException("An executable is required.");
        var workspace = Path.GetFullPath(request.WorkingDirectory);
        if (!Directory.Exists(workspace))
            throw new DirectoryNotFoundException("The selected workspace does not exist.");
        if (request.Arguments.Any(a => a.Contains('\0')) ||
            request.Environment.Any(e => string.IsNullOrEmpty(e.Key) ||
                e.Key.Contains('=') || e.Key.Contains('\0') || e.Value.Contains('\0')))
            throw new ArgumentException("Arguments or environment contain invalid characters.");
        return workspace;
    }

    // Windows CRT escaping preserves empty arguments, embedded quotes and trailing backslashes.
    internal static string Quote(string value)
    {
        if (value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"')) return value;
        var result = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { backslashes++; continue; }
            if (character == '"')
            {
                result.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            result.Append('\\', backslashes).Append(character);
            backslashes = 0;
        }
        return result.Append('\\', backslashes * 2).Append('"').ToString();
    }

    internal static EvidenceEvent Event(string kind, string source, string message,
        int? pid = null, int? exitCode = null) => new()
    {
        Kind = kind, Source = source, Message = message, ProcessId = pid, ExitCode = exitCode
    };

    internal static async Task PumpOutputAsync(Stream stream, string kind, string source,
        int pid, Func<EvidenceEvent, Task> onEvent, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, leaveOpen: true);
        var buffer = new char[4096];
        var line = new StringBuilder();
        var discarded = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            foreach (var character in buffer.AsSpan(0, count).ToArray())
            {
                if (!discarded) line.Append(character);
                if (line.Length > 65_536)
                {
                    line.Clear();
                    discarded = true;
                    await onEvent(Event("collector.failure", source,
                        "A standard-stream line exceeded 64 KiB and was omitted rather than partially redacted.", pid));
                }
                if (character != '\n') continue;
                if (!discarded) await onEvent(Event(kind, source, Redactor.Redact(line.ToString()), pid));
                line.Clear();
                discarded = false;
            }
        }
        if (line.Length > 0)
            await onEvent(Event(kind, source, Redactor.Redact(line.ToString()), pid));
    }

    internal static async Task PumpInputAsync(TextReader input, Stream stream,
        CancellationToken cancellationToken)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true);
        var buffer = new char[1024];
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), cancellationToken).AsTask().WaitAsync(cancellationToken)) > 0)
        {
            await writer.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            await writer.FlushAsync(cancellationToken);
        }
        stream.Close();
    }

    internal static async Task SuperviseAsync(Task exit, params Task?[] streams)
    {
        var pending = streams.OfType<Task>().Append(exit).ToList();
        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending);
            await completed;
            if (completed == exit) return;
            pending.Remove(completed);
        }
    }
}
