using System.Security.Cryptography;
using System.Text;
using ChangeProof.Core;

namespace ChangeProof.Review;

internal sealed class SnapshotEvidence(SessionReceipt receipt)
{
    private readonly ILookup<string, FileState> before = receipt.Baseline.Files.ToLookup(f => Key(f.Path), StringComparer.OrdinalIgnoreCase);
    private readonly ILookup<string, FileState> after = (receipt.Final?.Files ?? []).ToLookup(f => Key(f.Path), StringComparer.OrdinalIgnoreCase);
    private readonly ILookup<string, FileChange> changes = receipt.Changes.ToLookup(c => Key(c.Path), StringComparer.OrdinalIgnoreCase);
    private readonly ILookup<string, FileChange> previous = receipt.Changes.Where(c => c.PreviousPath is not null)
        .ToLookup(c => Key(c.PreviousPath!), StringComparer.OrdinalIgnoreCase);
    private readonly ILookup<string, string> ids = receipt.Changes.Select(c => c.Id).Concat(receipt.Events.Select(e => e.Id))
        .ToLookup(id => id, StringComparer.Ordinal);

    internal IEnumerable<FileChange> ChangesFor(string path) => changes[path];
    private static string Key(string path) => path.Replace('\\', '/');

    internal bool TryStates(string path, out FileState? left, out FileState? right)
    {
        left = before[path].FirstOrDefault();
        right = after[path].FirstOrDefault();
        return receipt.Final is not null && WorkspaceScanner.IsPathComplete(receipt.Baseline, path) &&
            WorkspaceScanner.IsPathComplete(receipt.Final, path) && previous[path].Count() == 0 &&
            before[path].Count() <= 1 && after[path].Count() <= 1 &&
            (left is null || left.Path == path && Valid(left)) && (right is null || right.Path == path && Valid(right));
    }

    internal bool Matches(FileChange change, out FileState? left, out FileState? right)
    {
        if (!TryStates(change.Path, out left, out right) || changes[change.Path].Count() != 1 ||
            change.PreviousPath is not null || string.IsNullOrWhiteSpace(change.Id) || ids[change.Id].Count() != 1 ||
            !EqualHash(left?.Hash, change.BeforeHash) || !EqualHash(right?.Hash, change.AfterHash)) return false;
        return change.Kind switch
        {
            "created" => left is null && right is not null,
            "deleted" => left is not null && right is null,
            "modified" => left is not null && right is not null && !EqualHash(left.Hash, right.Hash),
            _ => false
        };
    }

    internal static bool EqualHash(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Valid(FileState f) => f.Length >= 0 && f.Hash is { Length: 64 } && f.Hash.All(char.IsAsciiHexDigit);

    internal static string? VerifiedText(FileState file)
    {
        if (file.Text is null || file.Length > 128 * 1024 || file.Text.Length > 128 * 1024) return null;
        byte[] bytes;
        try { bytes = new UTF8Encoding(false, true).GetBytes(file.Text); }
        catch (EncoderFallbackException) { return null; }
        if (bytes.LongLength != file.Length || !EqualHash(Convert.ToHexString(SHA256.HashData(bytes)), file.Hash)) return null;
        return file.Text.StartsWith('\uFEFF') ? file.Text[1..] : file.Text;
    }
}
