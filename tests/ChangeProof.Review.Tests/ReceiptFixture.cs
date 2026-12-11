using System.Security.Cryptography;
using System.Text;
using ChangeProof.Core;

namespace ChangeProof.Review.Tests;

internal static class ReceiptFixture
{
    internal static FileState State(string path, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new(path, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, text);
    }

    internal static SessionReceipt Receipt(params (string Path, string? Before, string? After)[] files)
    {
        var before = new List<FileState>();
        var after = new List<FileState>();
        var changes = new List<FileChange>();
        foreach (var (path, oldValue, newValue) in files)
        {
            var l = oldValue is null ? null : State(path, oldValue);
            var r = newValue is null ? null : State(path, newValue);
            if (l is not null) before.Add(l);
            if (r is not null) after.Add(r);
            if (l?.Hash != r?.Hash) changes.Add(new($"change-{changes.Count}", l is null ? "created" : r is null ? "deleted" : "modified",
                path, null, l?.Hash, r?.Hash, null, "Observed", false, false));
        }
        return new() { Status = SessionStatus.Completed, Launch = new() { Policy = new() { Mode = ExecutionMode.ObservationOnly } },
            Baseline = new() { Files = before }, Final = new() { Files = after }, Changes = changes };
    }
}
