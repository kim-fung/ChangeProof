using System.Security.Cryptography;
using ChangeProof.Core;
using Xunit;

namespace ChangeProof.Core.Tests;

public sealed class WorkspaceScannerTests
{
    private static FileState File(string path, string hash) => new(path, hash, 1, null);

    [Fact]
    public void OnlyUnambiguousHashesAmongRemovedAndAddedFilesInferRenames()
    {
        var before = new WorkspaceSnapshot
        {
            Files = [File("a", "two-old"), File("b", "two-old"), File("c", "two-new"),
                File("keep", "unique"), File("old", "unique"), File("same", "different")]
        };
        var after = new WorkspaceSnapshot
        {
            Files = [File("z", "two-new"), File("y", "two-new"), File("x", "two-old"),
                File("keep", "unique"), File("new", "unique"), File("same", "unique")]
        };

        var changes = WorkspaceScanner.Compare(before, after);
        Assert.Equal(["a", "b", "c", "new", "same", "x", "y", "z"], changes.Select(c => c.Path));
        Assert.Equal(["deleted", "deleted", "deleted", "renamed", "modified", "created", "created", "created"],
            changes.Select(c => c.Kind));
        Assert.Equal("old", Assert.Single(changes, c => c.Kind == "renamed").PreviousPath);
    }

    [Fact]
    public void CoverageMatchesBothSnapshotsAtExactOrdinalPathBoundaries()
    {
        var before = new WorkspaceSnapshot
        {
            Files = [File("missing/a", "X"), File("missing", "Y"), File("Missing/a", "Z"), File("missing-too/a", "W")],
            IncompletePaths = ["new/blocked/", "unreadable.txt"]
        };
        var after = new WorkspaceSnapshot
        {
            Files = [File("new/blocked/nested/b", "Z"), File("new/blocked-more/b", "X"), File("unreadable.txt", "W")],
            IncompletePaths = ["missing"]
        };

        var changes = WorkspaceScanner.Compare(before, after);
        Assert.Equal(["Missing/a", "missing-too/a", "new/blocked-more/b"], changes.Select(c => c.Path));
        Assert.All(changes, change => Assert.Null(change.PreviousPath));
        Assert.Empty(WorkspaceScanner.Compare(before with { IncompletePaths = ["."] }, after));
        Assert.Empty(WorkspaceScanner.Compare(before, after with { Errors = ["Unknown scope"], IncompletePaths = [] }));
    }

    [Fact]
    public void RenameDiffBudgetFollowsCreationOrderBeforeDeletesAddsAndModifications()
    {
        var text = new string('a', 128 * 1024);
        var removed = Enumerable.Range(0, 8).Select(i => new FileState($"old{i}", $"hash{i}", text.Length, text)).ToArray();
        var moved = removed.Reverse().Select(f => f with { Path = "new" + f.Path }).ToArray();
        var before = new WorkspaceSnapshot { Files = [.. removed, new("a-deleted", "delete", text.Length, text)] };
        var after = new WorkspaceSnapshot { Files = [new("b-created", "create", text.Length, text), .. moved] };
        var changes = WorkspaceScanner.Compare(before, after);

        Assert.StartsWith("--- old7", changes.Single(c => c.Path == "newold7").Diff);
        Assert.StartsWith("Text diff omitted: aggregate", changes.Single(c => c.Path == "newold0").Diff);
        Assert.StartsWith("--- a-deleted", changes.Single(c => c.Path == "a-deleted").Diff);
        Assert.StartsWith("Text diff omitted: aggregate", changes.Single(c => c.Path == "b-created").Diff);
        Assert.InRange(changes.Sum(c => c.Diff?.Length ?? 0), 1, 2 * 1024 * 1024);
    }

    [Theory]
    [InlineData("deps/requirements-dev.txt", true, false)]
    [InlineData("deps/REQUIREMENTS-Test.TXT", true, false)]
    [InlineData("src/project.FsPrOj", true, false)]
    [InlineData("src/legacy.vbproj", true, false)]
    [InlineData("Directory.Packages.props", true, false)]
    [InlineData("packages.lock.json", false, true)]
    [InlineData("requirements-dev.txt.bak", false, false)]
    [InlineData("foo.fsproj/readme.txt", false, false)]
    public void DependencyFlagsFollowTheFileNameOnBothSidesOfARename(string path, bool manifest, bool lockfile)
    {
        var state = new WorkspaceSnapshot { Files = [File(path, "one")] };
        var other = new WorkspaceSnapshot { Files = [File("archived", "one")] };
        foreach (var changes in new[] { WorkspaceScanner.Compare(state, other), WorkspaceScanner.Compare(other, state),
                     WorkspaceScanner.Compare(state, new()), WorkspaceScanner.Compare(new(), state) })
        {
            var change = Assert.Single(changes);
            Assert.Equal(manifest, change.DependencyManifest);
            Assert.Equal(lockfile, change.Lockfile);
        }
    }

    [Fact]
    public void LargeComparisonKeepsUniqueAndAmbiguousGroupsSeparateAndSkipsMissingSubtrees()
    {
        const int count = 3000;
        var before = new WorkspaceSnapshot
        {
            Files = Enumerable.Range(0, count).SelectMany(i => new[]
                { File($"old/{i}", $"move{i}"), File($"removed/{i}", "repeated"), File($"missing/{i}/old", $"extra{i}") }).ToArray()
        };
        var after = new WorkspaceSnapshot
        {
            Files = Enumerable.Range(0, count).SelectMany(i => new[]
                { File($"new/{i}", $"move{i}"), File($"added/{i}", "repeated"), File($"extra/{i}", $"extra{i}") }).ToArray(),
            IncompletePaths = Enumerable.Range(0, count).Select(i => $"missing/{i}").ToArray()
        };
        var changes = WorkspaceScanner.Compare(before, after);
        Assert.Equal(count, changes.Count(c => c.Kind == "renamed" && c.PreviousPath == "old/" + c.Path["new/".Length..]));
        Assert.Equal(count, changes.Count(c => c.Kind == "deleted"));
        Assert.Equal(2 * count, changes.Count(c => c.Kind == "created"));
        Assert.Equal(4 * count, changes.Count);
        Assert.Equal(changes.Select(c => c.Path).Order(StringComparer.Ordinal), changes.Select(c => c.Path));
    }

    [Fact]
    public async Task CaptureHashesExactBytesEvenWhenTextCannotBeRetained()
    {
        var root = Directory.CreateTempSubdirectory("changeproof-scanner-");
        try
        {
            var inputs = new Dictionary<string, byte[]>
            {
                ["empty"] = [],
                ["exact"] = Enumerable.Repeat((byte)'x', 128 * 1024).ToArray(),
                ["large"] = Enumerable.Repeat((byte)'y', 128 * 1024 + 1).ToArray(),
                ["binary"] = [1, 0, 2],
                ["invalid"] = [0xff],
                [".env"] = "private"u8.ToArray(),
                ["redact"] = "token=synthetic-value"u8.ToArray()
            };
            foreach (var (path, bytes) in inputs)
                await System.IO.File.WriteAllBytesAsync(Path.Combine(root.FullName, path), bytes);
            var scanner = new WorkspaceScanner();
            var snapshot = await scanner.CaptureAsync(root.FullName);
            Assert.Empty(snapshot.Errors);
            Assert.Equal(inputs.Count, snapshot.Files.Count);
            foreach (var file in snapshot.Files)
            {
                Assert.Equal(Convert.ToHexString(SHA256.HashData(inputs[file.Path])), file.Hash);
                if (file.Path is "empty" or "exact") Assert.Equal(file.Length, file.Text!.Length);
                else Assert.Null(file.Text);
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scanner.CaptureAsync(root.FullName, new(true)));
        }
        finally { root.Delete(true); }
    }
}
