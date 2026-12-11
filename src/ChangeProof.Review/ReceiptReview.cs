using System.Text.RegularExpressions;
using ChangeProof.Core;

namespace ChangeProof.Review;

public enum ClaimKind { FileChanged, FileUnchanged, RootCommandSucceeded, PackageInstalled, Other }
public enum ClaimVerdict { Supported, Contradicted, InsufficientEvidence, NotIndependentlyVerifiable }
public sealed record ReviewClaim(ClaimKind Kind, string? Subject = null);
public sealed record ClaimResult(ClaimVerdict Verdict, string Detail, IReadOnlyList<string> EvidenceIds);

public static partial class ReceiptReview
{
    public static IReadOnlyList<ReviewFinding> Analyze(SessionReceipt receipt)
    {
        var index = new SnapshotEvidence(receipt);
        var dependencies = DependencyReview.Compare(receipt, index);
        var findings = dependencies.Changes.Select(d => new ReviewFinding(
            $"{d.Ecosystem} dependency {d.Action.ToString().ToLowerInvariant()}: {d.Package}",
            $"{d.Manifest} [{d.Scope}]: {d.Before ?? "(absent)"} -> {d.After ?? "(absent)"}. " +
            "Declared dependency only; a successful installation was not independently observed.", [d.EvidenceId])).ToList();
        findings.AddRange(dependencies.Limitations);
        if (!string.IsNullOrWhiteSpace(receipt.Launch.Task))
        {
            var paths = QuotedPath().Matches(receipt.Launch.Task).Select(m => m.Groups[1].Value.Replace('\\', '/'))
                .Where(IsReviewPath).Distinct(StringComparer.Ordinal).ToArray();
            if (paths.Length > 0) findings.AddRange(Suggest(receipt, paths));
            else findings.Add(new("Review task alignment",
                "A task was supplied without explicit expected paths. Compare the observed changes to that intent; it is not evidence that the task was completed.", [], false));
        }
        return findings;
    }

    public static IReadOnlyList<ReviewFinding> Suggest(SessionReceipt receipt, IReadOnlyCollection<string> expectedPaths)
    {
        ArgumentNullException.ThrowIfNull(expectedPaths);
        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in expectedPaths)
        {
            var path = input?.Replace('\\', '/');
            if (!IsReviewPath(path)) throw new ArgumentException("Expected paths must be literal workspace-relative file paths.");
            expected.Add(path!);
        }
        if (expected.Count == 0) return [];
        var findings = new List<ReviewFinding>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in receipt.Changes)
        {
            bool mentioned = expected.Contains(c.Path) || c.PreviousPath is not null && expected.Contains(c.PreviousPath);
            seen.Add(c.Path);
            if (c.PreviousPath is not null) seen.Add(c.PreviousPath);
            findings.Add(new(mentioned ? "Review expected path" : "Review additional path",
                mentioned ? $"{c.Path}: review whether this change satisfies the stated intent."
                    : $"{c.Path}: not listed among the expected paths; review its relevance, not necessarily a violation.", [c.Id], false));
        }
        foreach (var path in expected.Except(seen).Order(StringComparer.Ordinal))
            findings.Add(new("Review expected path", $"{path}: no net change was reported for this expected path; this alone does not contradict the task.", [], false));
        return findings.AsReadOnly();
    }

    public static ClaimResult VerifyClaim(SessionReceipt receipt, ReviewClaim claim)
    {
        switch (claim.Kind)
        {
            case ClaimKind.FileChanged:
            case ClaimKind.FileUnchanged:
                var path = claim.Subject?.Replace('\\', '/');
                if (!IsReviewPath(path)) return Insufficient("A literal, workspace-relative file path is required.");
                var index = new SnapshotEvidence(receipt);
                var changes = index.ChangesFor(path!).ToArray();
                if (changes is [var change] && string.Equals(change.Path, path, StringComparison.Ordinal) &&
                    index.Matches(change, out _, out _))
                    return FileVerdict(claim.Kind, true, [change.Id]);
                if (changes.Length == 0 && index.TryStates(path!, out var before, out var after) &&
                    before is not null && after is not null && before.Length == after.Length && SnapshotEvidence.EqualHash(before.Hash, after.Hash))
                    return FileVerdict(claim.Kind, false, [$"snapshot:baseline:{path}", $"snapshot:final:{path}"]);
                return Insufficient("No unambiguous pair of covered snapshot states proves this path claim.");
            case ClaimKind.RootCommandSucceeded:
                if (!string.IsNullOrEmpty(claim.Subject)) return Insufficient("The root exit record does not attest a named command or its arguments.");
                return VerifyRootExit(receipt);
            case ClaimKind.PackageInstalled:
                return Insufficient("Manifest/lockfile edits, command text, output, and a root exit code do not independently establish a successful package installation. No trusted installation collector is available.");
            default:
                return new(ClaimVerdict.NotIndependentlyVerifiable, "This claim has no defined independent check. Task, agent, model, and file text are not evidence of its truth.", []);
        }
    }

    private static ClaimResult FileVerdict(ClaimKind kind, bool changed, string[] ids) =>
        new((kind == ClaimKind.FileChanged) == changed ? ClaimVerdict.Supported : ClaimVerdict.Contradicted,
            changed ? "The snapshots show a net file change, not who made it." :
            "Both snapshots contain the same file-content digest. Transient or metadata-only changes are not excluded.", ids);

    private static ClaimResult VerifyRootExit(SessionReceipt receipt)
    {
        string source = receipt.Launch.Policy.Mode == ExecutionMode.ObservationOnly ? "System.Diagnostics.Process" :
            "Microsoft.Mxc.Sdk/1.2.0/ProcessContainer";
        var records = receipt.Events.Where(e => e.Source == source && e.Kind is "process.started" or "process.exited").ToArray();
        if (receipt.Status is not (SessionStatus.Completed or SessionStatus.Failed) ||
            records is not [{ Kind: "process.started", ProcessId: > 0 } start, { Kind: "process.exited", ExitCode: int exit } stop] ||
            start.ProcessId != stop.ProcessId || string.IsNullOrWhiteSpace(start.Id) || string.IsNullOrWhiteSpace(stop.Id) ||
            start.Id == stop.Id || start.Timestamp > stop.Timestamp || receipt.ExitCode is int reported && reported != exit ||
            receipt.Events.Count(e => e.Id == start.Id || e.Id == stop.Id) != 2 ||
            receipt.Changes.Any(c => c.Id == start.Id || c.Id == stop.Id))
            return Insufficient("A consistent collector-observed root start and exit are required; output and session summary are not proof.");
        return new(exit == 0 ? ClaimVerdict.Supported : ClaimVerdict.Contradicted,
            $"The observed root process exited with code {exit}. This does not establish a child command, a successful installation, or task completion.",
            [start.Id, stop.Id]);
    }

    private static ClaimResult Insufficient(string why) => new(ClaimVerdict.InsufficientEvidence, why, []);
    private static bool IsReviewPath(string? path) => path is { Length: > 0 and <= 4096 } && !path.Any(char.IsControl) &&
        path.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) < 0 && path.Split('/').All(p => !string.IsNullOrWhiteSpace(p) && p is not ("." or ".."));

    [GeneratedRegex(@"`([^`\r\n]{1,512})`", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedPath();
}
