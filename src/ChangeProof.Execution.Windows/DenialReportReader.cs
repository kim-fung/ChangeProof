using System.Globalization;
using System.Text.Json;
using ChangeProof.Core;

namespace ChangeProof.Execution.Windows;

public static class DenialReportReader
{
    public static async Task ReadAsync(string path, Func<EvidenceEvent, Task> onEvent,
        string source = "MXC native captureDenials/block", CancellationToken cancellationToken = default)
    {
        var events = new List<EvidenceEvent>();
        try
        {
            var info = new FileInfo(path);
            if (info.Length > 16 * 1024 * 1024)
                throw new InvalidDataException("Denial report exceeds the collection size limit.");
            await using var stream = File.OpenRead(path);
            using var report = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = report.RootElement;
            var denials = root.GetProperty("denials");
            if (denials.GetArrayLength() > 10_000)
                throw new InvalidDataException("Denial report exceeds the unique-denial limit.");
            foreach (var denial in denials.EnumerateArray())
            {
                var resource = denial.GetProperty("resource").GetString();
                var resourceType = denial.GetProperty("resourceType").GetString();
                var access = denial.GetProperty("accessType").GetString();
                var rawPid = denial.GetProperty("pid").GetUInt32();
                var filetime = long.Parse(denial.GetProperty("filetime").GetString()!, CultureInfo.InvariantCulture);
                events.Add(new EvidenceEvent
                {
                    Timestamp = DateTimeOffset.FromFileTime(filetime), Kind = "policy.denied", Source = source,
                    Message = Redactor.Redact($"Blocked {access} access to {resourceType}: {resource}"),
                    ProcessId = rawPid is > 0 and <= int.MaxValue ? (int)rawPid : null
                });
            }
            var summary = root.GetProperty("summary");
            if (summary.GetProperty("deniedResourcesTruncated").GetBoolean())
                events.Add(ExecutionSupport.Event("collector.failure", source, "MXC denial report is truncated; additional blocked operations may be absent."));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            events.Clear();
            events.Add(ExecutionSupport.Event("collector.failure", source,
                "Denial report could not be fully read (" + error.GetType().Name + "); policy evidence is incomplete."));
        }
        foreach (var evidence in events) await onEvent(evidence);
    }
}
