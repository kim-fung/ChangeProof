using ChangeProof.Core;
using Microsoft.Win32.SafeHandles;

namespace ChangeProof.Review;

public sealed record WorkspacePreviewItem(string Path, string Kind, string? BeforeHash, string? AfterHash,
    bool CanApply, string Detail, string? EvidenceId);
public sealed record WorkspaceOutcome(string Path, bool Succeeded, string Detail);

internal sealed record PlanEntry(FileIdentity[] SourceParents, FileIdentity[] TargetParents, FileStamp Source, FileStamp? Target);
internal sealed record UndoEntry(FileIdentity[] Parents, FileStamp Accepted, byte[]? OriginalBytes);

public sealed class WorkspacePreview
{
    public IReadOnlyList<WorkspacePreviewItem> Items { get; }
    internal string Isolated { get; }
    internal string Target { get; }
    internal Dictionary<string, PlanEntry> Plans { get; } = new(StringComparer.Ordinal);
    internal bool Consumed { get; set; }
    internal WorkspacePreview(string isolated, string target, List<WorkspacePreviewItem> items)
        => (Isolated, Target, Items) = (isolated, target, items.AsReadOnly());
}

public sealed class WorkspaceApplyResult
{
    public IReadOnlyList<WorkspaceOutcome> Outcomes { get; }
    public bool Succeeded => Outcomes.Count > 0 && Outcomes.All(o => o.Succeeded);
    internal string Target { get; }
    internal Dictionary<string, UndoEntry> Undo { get; } = new(StringComparer.Ordinal);
    internal WorkspaceApplyResult(string target, List<WorkspaceOutcome> outcomes)
        => (Target, Outcomes) = (target, outcomes.AsReadOnly());
}

public static class WorkspaceAcceptance
{
    public static WorkspacePreview Preview(SessionReceipt receipt, string isolatedRoot, string targetRoot, IReadOnlyCollection<string> paths)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Guarded acceptance is implemented only for Windows NTFS.");
        var source = WorkspacePaths.Root(isolatedRoot);
        var target = WorkspacePaths.Root(targetRoot);
        CheckSourceBinding(receipt, source);
        if ((source + "\\").StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase) ||
            (target + "\\").StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Isolated and target workspaces must be disjoint.");
        var selection = Select(paths);
        var index = new SnapshotEvidence(receipt);
        var items = new List<WorkspacePreviewItem>();
        var preview = new WorkspacePreview(source, target, items);
        foreach (var path in selection)
        {
            var matches = index.ChangesFor(path).ToArray();
            var c = matches.Length == 1 && matches[0].Path == path ? matches[0] : null;
            string detail;
            try
            {
                if (receipt.Status is SessionStatus.Running or SessionStatus.Refused || receipt.Final is null)
                    throw new IOException("A finished session with a final snapshot is required.");
                if (c is null) throw new IOException("No unique receipt change for this exact path.");
                if (c.Kind is not ("created" or "modified"))
                    throw new IOException("Preview only: deletion of an original or an inferred rename cannot be safely undone with this content ticket.");
                if (!index.Matches(c, out var before, out var after))
                    throw new IOException("Incomplete, ambiguous, or inconsistent snapshot/change evidence.");
                using var isolated = new PinnedFile(source, path);
                using var destination = new PinnedFile(target, path);
                var src = isolated.Read()?.Stamp;
                var dst = destination.Read()?.Stamp;
                if (src is null || src.Length != after!.Length || !SnapshotEvidence.EqualHash(src.Hash, after.Hash))
                    throw new IOException("Isolated file no longer matches the recorded final state.");
                if (dst?.Length != before?.Length || !SnapshotEvidence.EqualHash(dst?.Hash, before?.Hash))
                    throw new IOException("Target does not match the recorded baseline. Nothing written.");
                preview.Plans.Add(path, new([.. isolated.Parents], [.. destination.Parents], src, dst));
                detail = "Baseline and isolated content match. Explicit selection is required; state will be checked again.";
            }
            catch (Exception ex) when (GuardFailure(ex)) { detail = ex.Message; }
            items.Add(new(path, c?.Kind ?? "unknown", c?.BeforeHash, c?.AfterHash, preview.Plans.ContainsKey(path), detail, c?.Id));
        }
        return preview;
    }

    public static WorkspaceApplyResult Apply(WorkspacePreview preview, IReadOnlyCollection<string> selectedPaths)
    {
        var paths = Select(selectedPaths);
        var outcomes = new List<WorkspaceOutcome>();
        var result = new WorkspaceApplyResult(preview.Target, outcomes);
        lock (preview.Plans)
        {
            if (preview.Consumed) throw new InvalidOperationException("This preview was consumed; create a fresh preview.");
            if (paths.Any(p => !preview.Items.Any(i => i.Path == p)))
                throw new ArgumentException("Selection includes a path not in this preview; nothing written.");
            preview.Consumed = true;
            if (paths.Any(p => !preview.Plans.ContainsKey(p)))
            {
                foreach (var path in paths) outcomes.Add(new(path, false, "Selection contains a preview-only or conflicting path; nothing written."));
                return result;
            }
            foreach (var path in paths)
            {
                try
                {
                    var plan = preview.Plans[path];
                    using var source = new PinnedFile(preview.Isolated, path);
                    using var target = new PinnedFile(preview.Target, path);
                    CheckParents(source, plan.SourceParents);
                    CheckParents(target, plan.TargetParents);
                    var proposed = source.Read();
                    if (proposed is null || proposed.Stamp != plan.Source)
                        throw new IOException("Isolated file changed since preview; nothing written.");
                    FileImage? prior = null;
                    FileStamp written;
                    bool create = plan.Target is null;
                    using (var h = target.Open(write: true, create: create, mayDelete: create) ??
                           throw new IOException("Expected target disappeared; nothing written."))
                    {
                        if (!create)
                        {
                            prior = PinnedFile.Read(h);
                            if (prior.Stamp != plan.Target) throw new IOException("Target changed since preview; nothing written.");
                        }
                        written = Replace(h, proposed.Bytes, prior);
                    }
                    // NTFS finalizes write timestamps on close. Never issue an undo ticket for a
                    // replacement object or different bytes observed when reopening.
                    FileStamp? post;
                    try { post = target.Read()?.Stamp; }
                    catch (Exception ex) when (GuardFailure(ex))
                    { throw new IOException($"Content was written; could not confirm post-state. No undo ticket: {ex.Message}", ex); }
                    if (post is null || post.Identity != written.Identity || post.Hash != written.Hash || post.Attributes != written.Attributes)
                        throw new IOException("Content was written but target changed immediately afterward. No undo ticket.");
                    result.Undo.Add(path, new(plan.TargetParents, post, prior?.Bytes));
                    outcomes.Add(new(path, true, "Selected content applied; process-local rollback ticket retained."));
                }
                catch (Exception ex) when (GuardFailure(ex)) { outcomes.Add(new(path, false, ex.Message)); }
            }
        }
        return result;
    }

    public static IReadOnlyList<WorkspaceOutcome> Rollback(WorkspaceApplyResult result, IReadOnlyCollection<string> selectedPaths)
    {
        var paths = Select(selectedPaths);
        var outcomes = new List<WorkspaceOutcome>();
        lock (result.Undo)
        {
            if (paths.Any(p => !result.Undo.ContainsKey(p)))
                throw new ArgumentException("Each rollback selection needs an unused successful apply ticket; nothing written.");
            foreach (var path in paths)
            {
                try
                {
                    var undo = result.Undo[path];
                    using var target = new PinnedFile(result.Target, path);
                    CheckParents(target, undo.Parents);
                    using var h = target.Open(write: true, mayDelete: undo.OriginalBytes is null)
                        ?? throw new IOException("Accepted file is missing; nothing written.");
                    var current = PinnedFile.Read(h);
                    if (current.Stamp != undo.Accepted) throw new IOException("File changed after acceptance; refusing to overwrite newer state.");
                    if (undo.OriginalBytes is null) NativeFile.MarkForDeletion(h);
                    else Replace(h, undo.OriginalBytes, current);
                    result.Undo.Remove(path);
                    outcomes.Add(new(path, true, "Verified accepted state; restored original content or absence."));
                }
                catch (Exception ex) when (GuardFailure(ex)) { outcomes.Add(new(path, false, ex.Message)); }
            }
        }
        return outcomes.AsReadOnly();
    }

    private static FileStamp Replace(SafeFileHandle handle, byte[] next, FileImage? prior)
    {
        if (prior is null)
        {
            try
            {
                if (PinnedFile.Read(handle).Stamp.Length != 0) throw new IOException("New file was not empty.");
            }
            catch (Exception ex) when (GuardFailure(ex))
            {
                NativeFile.MarkForDeletion(handle);
                throw;
            }
        }
        try
        {
            PinnedFile.Write(handle, next);
            var written = PinnedFile.Read(handle);
            if (!next.AsSpan().SequenceEqual(written.Bytes)) throw new IOException("Content verification failed after write.");
            return written.Stamp;
        }
        catch (Exception ex) when (GuardFailure(ex))
        {
            try
            {
                if (prior is null) NativeFile.MarkForDeletion(handle);
                else PinnedFile.Write(handle, prior.Bytes);
            }
            catch (Exception recovery) when (GuardFailure(recovery))
            { throw new IOException($"Write failed and recovery failed; inspect this target before continuing: {ex.Message} / {recovery.Message}", recovery); }
            throw new IOException($"Write not accepted; original bytes or absence restored: {ex.Message}", ex);
        }
    }

    private static void CheckParents(PinnedFile file, FileIdentity[] expected)
    {
        if (!file.Parents.SequenceEqual(expected)) throw new IOException("Workspace or parent directory identity changed; nothing written.");
    }

    private static void CheckSourceBinding(SessionReceipt receipt, string source)
    {
        // A redacted ~\path is not unique. Never expand it or take a path from the receipt.
        var recorded = receipt.Launch.WorkingDirectory.Replace('/', '\\').TrimEnd('\\');
        var clearMatch = source.Equals(recorded, StringComparison.OrdinalIgnoreCase);
        var before = receipt.Baseline.RootPathHash;
        var after = receipt.Final?.RootPathHash;
        if (before is null && after is null && clearMatch) return; // Unredacted, pre-fingerprint receipt.
        var hash = WorkspaceScanner.RootPathHash(source);
        if (!SnapshotEvidence.EqualHash(before, hash) || !SnapshotEvidence.EqualHash(after, hash) ||
            !clearMatch && !Redactor.Redact(source).Equals(recorded, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Isolated root is not bound to both snapshots and the recorded launch path. Redacted legacy paths cannot be inferred.");
    }

    private static string[] Select(IReadOnlyCollection<string> input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Count is < 1 or > 16) throw new ArgumentException("Explicitly select 1 to 16 literal workspace paths.");
        var paths = input.Select(WorkspacePaths.Relative).ToArray();
        if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new ArgumentException("Duplicate or case-ambiguous selection; nothing written.");
        return paths;
    }

    private static bool GuardFailure(Exception e) => e is IOException or UnauthorizedAccessException;
}
