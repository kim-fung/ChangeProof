using System.Text;
using System.Text.Json;

namespace ChangeProof.Core;

public static class ReceiptExporter
{
    public static string ToJson(SessionReceipt receipt) =>
        JsonSerializer.Serialize(Redactor.RedactReceipt(receipt), ReceiptJson.Options);

    public static string ToMarkdown(SessionReceipt receipt)
    {
        var safe = Redactor.RedactReceipt(receipt);
        var text = new StringBuilder("# ChangeProof receipt\n\n");
        void Field(string name, string? value) =>
            text.Append("**").Append(name).Append(":** ").Append(Escape(value ?? "Not recorded")).Append("\n\n");
        static string? Recorded(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
        Field("Session", safe.Id);
        Field("Schema version", safe.SchemaVersion);
        Field("Started", safe.StartedAt.ToString("O"));
        Field("Ended", safe.EndedAt?.ToString("O"));
        Field("Status", safe.Status.ToString());
        Field("Execution mode", safe.Launch.Policy.Mode.ToString());
        Field("Containment", safe.Contained ? "Reported contained" : "Not contained / not established");
        Field("Exit code", safe.ExitCode?.ToString());
        Field("Executable", safe.Launch.Executable);
        var version = Recorded(safe.AgentVersion);
        Field("Agent version", version);
        if (version is not null)
        {
            var evidence = safe.Events.FirstOrDefault(e =>
                (e.Kind is "agent.version" or "executable.version") && e.Message == version);
            Field("Version evidence", evidence is null ? null : $"{evidence.Kind} from {evidence.Source} ({evidence.Id})");
        }
        Field("Arguments", string.Join(" ", safe.Launch.Arguments));
        Field("Working directory", safe.Launch.WorkingDirectory);
        Field("Task", safe.Launch.Task);
        text.Append("## Requested execution policy\n\n");
        Field("Policy enforcement", safe.Launch.Policy.Mode == ExecutionMode.ObservationOnly
            ? "UNENFORCED: observation-only settings do not restrict host access."
            : "Requested MXC policy. Containment outcome and coverage must be reviewed separately.");
        Field("Network access", safe.Launch.Policy.AllowNetwork ? "Requested allow" : "Requested deny");
        Field("Isolated GUI initialization", safe.Launch.Policy.AllowIsolatedGui ? "Explicitly requested" : "Disabled");
        Field("Denial capture required", safe.Launch.Policy.RequireDenialCapture.ToString());
        Field("Workspace grant", safe.Launch.Policy.Mode == ExecutionMode.ObservationOnly
            ? "Observation only: no workspace policy is enforced."
            : "Review requested grants and denials together. Paths may overlap or look identical after redaction; the request does not establish effective workspace access.");
        Field("Read-only paths", safe.Launch.Policy.ReadOnlyPaths.Count == 0 ? "None" : string.Join("; ", safe.Launch.Policy.ReadOnlyPaths));
        Field("Additional writable paths", safe.Launch.Policy.WritablePaths.Count == 0 ? "None" : string.Join("; ", safe.Launch.Policy.WritablePaths));
        Field("Denied paths", safe.Launch.Policy.DeniedPaths.Count == 0 ? "None" : string.Join("; ", safe.Launch.Policy.DeniedPaths));
        text.Append("## Evidence coverage and attribution\n\n")
            .Append("Evidence records observations, not proof of intent or causation. Workspace differences may include concurrent or unrelated edits; attribution is reported per change. Missing events do not prove an action did not occur. Model findings are not independently verified.\n\n")
            .Append("Full snapshot file text is omitted. Evidence is redacted; redaction is best effort. Coverage is limited to the configured backend and captured snapshots, not a complete system audit.\n\n");
        Field("Baseline capture", safe.Baseline.CapturedAt.ToString("O"));
        Field("Final capture", safe.Final?.CapturedAt.ToString("O"));
        Field("Snapshot files", $"{safe.Baseline.Files.Count} baseline; {safe.Final?.Files.Count.ToString() ?? "unknown"} final");
        void IncompletePaths(string name, WorkspaceSnapshot? snapshot)
        {
            if (snapshot is null)
                Field(name, "Not captured; coverage unknown");
            else if (snapshot.IncompletePaths.Count == 0)
                Field(name, "None reported; this is not proof of complete coverage");
            else
                foreach (var path in snapshot.IncompletePaths)
                    Field(name, path == "." ? ". (all workspace coverage unknown)" : path);
        }
        IncompletePaths("Baseline incomplete path", safe.Baseline);
        IncompletePaths("Final incomplete path", safe.Final);
        text.Append("## Git workspace state\n\n")
            .Append("Index status describes staged changes; worktree status describes unstaged changes. Untracked and unknown states are reported explicitly, not treated as unchanged. Git state does not establish which process caused a change.\n\n");
        void GitState(string name, WorkspaceSnapshot? snapshot)
        {
            if (snapshot?.GitStatus is not null)
                Field(name + " Git summary", snapshot.GitStatus);
            if (snapshot?.GitState is not { } state)
            {
                Field(name + " Git availability", "Not captured; unknown");
                return;
            }
            Field(name + " Git availability", state.Available ? "Available within reported limitations" : "Unavailable; coverage unknown");
            foreach (var path in state.Paths)
                Field(name + " Git path", $"{path.Path}; staged/index: {path.IndexStatus}; unstaged/worktree: {path.WorktreeStatus}");
            foreach (var limitation in state.Limitations)
                Field(name + " Git limitation", limitation);
        }
        GitState("Baseline", safe.Baseline);
        GitState("Final", safe.Final);
        text.Append("## Summary\n\n").Append(Escape(safe.Summary)).Append("\n\n## Limitations\n\n");
        foreach (var limitation in safe.Limitations.Concat(safe.Baseline.Errors).Concat(safe.Final?.Errors ?? []))
            text.Append("- ").Append(Escape(limitation)).Append('\n');
        text.Append("\n## Observed events\n\n");
        foreach (var item in safe.Events)
        {
            Field("Evidence ID", item.Id);
            Field("Event", $"{item.Timestamp:O} | {item.Kind} | source: {item.Source}");
            Field("Message", item.Message);
            if (item.ProcessId is { } pid) Field("Process ID", pid.ToString());
            if (item.ParentProcessId is { } parent) Field("Parent process ID", parent.ToString());
            if (item.ExitCode is { } exit) Field("Observed process exit code", exit.ToString());
        }
        text.Append("## Workspace changes\n\n");
        foreach (var change in safe.Changes)
        {
            Field("Evidence ID", change.Id);
            Field("Change", $"{change.Kind}: {change.Path}");
            Field("Previous path", change.PreviousPath);
            Field("Before SHA-256", Recorded(change.BeforeHash) ?? (change.Kind == "created" ? "Not applicable (created)" : null));
            Field("After SHA-256", Recorded(change.AfterHash) ?? (change.Kind == "deleted" ? "Not applicable (deleted)" : null));
            Field("Attribution", change.Attribution);
            Field("Dependency manifest / lockfile", $"{change.DependencyManifest} / {change.Lockfile}");
            if (change.Diff is not null)
            {
                text.Append("Redacted diff:\n\n");
                // Indented code cannot terminate a fenced block or introduce active HTML.
                foreach (var line in change.Diff.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                    text.Append("    ").Append(new string(line.Select(c =>
                        char.IsControl(c) && c != '\t' ? '\uFFFD' : c).ToArray())).Append('\n');
                text.Append('\n');
            }
        }
        text.Append("## Findings\n\n");
        foreach (var finding in safe.Findings)
        {
            Field("Finding", finding.Title);
            Field("Verification", finding.Verified ? "Verified by recorded deterministic review" : "Unverified; requires independent review");
            Field("Detail", finding.Detail);
            Field("Evidence references", finding.EvidenceIds.Count == 0 ? "None (unsupported by references)" : string.Join(", ", finding.EvidenceIds));
        }
        return text.ToString();
    }

    private static string Escape(string value)
    {
        var escaped = new StringBuilder();
        for (var index = 0; index < value.Length; index++)
        {
            var c = value[index];
            if (char.IsControl(c))
            {
                escaped.Append(c is '\r' or '\n' or '\t' ? ' ' : '\uFFFD');
                continue;
            }
            if (char.IsAsciiLetterOrDigit(c) || c == ' '
                || c == '.' && index > 0 && index + 1 < value.Length
                    && !char.IsWhiteSpace(value[index - 1]) && !char.IsWhiteSpace(value[index + 1]))
                escaped.Append(c);
            else
                escaped.Append("&#").Append((int)c).Append(';');
        }
        return escaped.ToString();
    }
}
