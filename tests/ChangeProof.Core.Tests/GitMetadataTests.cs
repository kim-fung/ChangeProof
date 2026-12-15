using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ChangeProof.Core;
using Xunit;

namespace ChangeProof.Core.Tests;

public sealed class GitMetadataTests : IDisposable
{
    private readonly string root = Path.Combine(Directory.GetCurrentDirectory(),
        "git-metadata-fixture-" + Guid.NewGuid().ToString("N"));

    public GitMetadataTests() => Directory.CreateDirectory(root);

    [Fact]
    public async Task NoGitDirectoryReturnsNull()
    {
        Assert.Null(await GitMetadataReader.CaptureAsync(root, new()));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task CapturesStagedUnstagedAndUntrackedBaselineSeparatelyFromSessionChanges(int version)
    {
        await InitAsync();
        // The long name requires a multi-byte v4 removal; the last pair shares only
        // the first byte of a two-byte UTF-8 character after the directory prefix.
        var longName = "nested/long-" + new string('\u4e00', 46);
        await WriteAsync("tracked.txt", "committed\n");
        await WriteAsync(longName, "long\n");
        await WriteAsync("nested/unchanged.txt", "unchanged\n");
        await WriteAsync("nested/\u00e8.txt", "one\n");
        await WriteAsync("nested/\u00e9.txt", "two\n");
        await CommitAsync();
        await UseIndexVersionAsync(version);
        Assert.Empty(await GitStatusAsync());
        var clean = await CaptureAsync();
        Assert.Equal(5, clean.Paths.Count);
        Assert.All(clean.Paths, p => AssertState(clean, p.Path, "unchanged", "unchanged"));

        await WriteAsync("tracked.txt", "staged\n");
        await WriteAsync("nested/\u00e8.txt", "staged only\n");
        await GitAsync("add", "tracked.txt", "nested/\u00e8.txt");
        await WriteAsync("nested/\u00e9.txt", "unstaged only\n");
        await WriteAsync("tracked.txt", "pre-existing user edit\n");
        await WriteAsync("untracked.txt", "pre-existing untracked\n");
        await UseIndexVersionAsync(version);
        Assert.Equal([" M nested/\u00e9.txt", "?? untracked.txt", "M  nested/\u00e8.txt", "MM tracked.txt"],
            (await GitStatusAsync()).Order(StringComparer.Ordinal));
        var index = await File.ReadAllBytesAsync(IndexPath);
        Assert.Equal(version, BinaryPrimitives.ReadInt32BigEndian(index.AsSpan(4)));

        var scanner = new WorkspaceScanner();
        var baseline = await scanner.CaptureAsync(root);
        var state = await CaptureAsync(baseline);
        Assert.Equal(6, state.Paths.Count);
        AssertState(state, longName, "unchanged", "unchanged");
        AssertState(state, "nested/\u00e8.txt", "modified", "unchanged");
        AssertState(state, "nested/\u00e9.txt", "unchanged", "modified");
        AssertState(state, "tracked.txt", "modified", "modified");
        AssertState(state, "untracked.txt", "untracked", "untracked");
        AssertState(state, "nested/unchanged.txt", "unchanged", "unchanged");
        Assert.Equal(index, await File.ReadAllBytesAsync(IndexPath));
        await WriteAsync("tracked.txt", "session edit\n");
        var changes = WorkspaceScanner.Compare(baseline, await scanner.CaptureAsync(root));
        var change = Assert.Single(changes);
        Assert.Equal("tracked.txt", change.Path);
        Assert.Contains("pre-existing user edit", change.Diff);
        AssertState(state, "tracked.txt", "modified", "modified");
    }

    [Fact]
    public async Task PackedBranchWithLooseObjectsUsesExactNameAndYieldsToLooseUpdates()
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "first\n");
        await CommitAsync();
        await GitAsync("branch", "main-backup");
        await GitAsync("tag", "-a", "v1", "-m", "Annotated fixture");
        await WriteAsync("tracked.txt", "second\n");
        await CommitAsync();
        await GitAsync("pack-refs", "--all");
        Assert.False(File.Exists(Path.Combine(root, ".git", "refs", "heads", "main")));
        AssertState(await CaptureAsync(), "tracked.txt", "unchanged", "unchanged");

        await GitAsync("symbolic-ref", "HEAD", "refs/heads/mai");
        var unborn = await CaptureAsync();
        AssertState(unborn, "tracked.txt", "added", "unchanged");
        Assert.Contains(unborn.Limitations, l => l.Contains("unborn", StringComparison.Ordinal));

        await GitAsync("symbolic-ref", "HEAD", "refs/heads/main");
        await WriteAsync("tracked.txt", "third\n");
        await GitAsync("add", "tracked.txt");
        AssertState(await CaptureAsync(), "tracked.txt", "modified", "unchanged");
        await GitAsync("commit", "--quiet", "-m", "Loose update");
        AssertState(await CaptureAsync(), "tracked.txt", "unchanged", "unchanged");
    }

    [Fact]
    public async Task AmbiguousTruncatedOrLockedPackedReferencesCannotSupplyHead()
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await CommitAsync();
        await GitAsync("pack-refs", "--all");
        var packed = await File.ReadAllTextAsync(Path.Combine(root, ".git", "packed-refs"));
        var entry = packed.Split('\n').Single(line => line.EndsWith(" refs/heads/main", StringComparison.Ordinal));
        foreach (var invalid in new[] { packed + entry + "\n", packed.TrimEnd(), packed + "not a reference\n",
                     packed + "^" + entry[..40] + "\n", entry[..40] + " refs/heads/../main\n", "bad refs/heads/main\n" })
        {
            await WriteAsync(".git/packed-refs", invalid);
            await AssertUnavailableAsync();
        }
        await WriteAsync(".git/packed-refs", packed);
        await WriteAsync(".git/packed-refs.lock", "");
        await AssertUnavailableAsync();
    }

    [Fact]
    public async Task CapturesStagedDeletionAndAdditionAndUnstagedDeletion()
    {
        await InitAsync();
        await WriteAsync("deleted.txt", "delete me\n");
        await WriteAsync("missing.txt", "missing later\n");
        await CommitAsync();
        await GitAsync("rm", "deleted.txt");
        File.Delete(Path.Combine(root, "missing.txt"));
        await WriteAsync("added.txt", "new staged file\n");
        await GitAsync("add", "added.txt");

        var state = await CaptureAsync();
        AssertState(state, "deleted.txt", "deleted", "unchanged");
        AssertState(state, "added.txt", "added", "unchanged");
        AssertState(state, "missing.txt", "unchanged", "deleted");
    }

    [Fact]
    public async Task UnbornBranchHandlesMissingIndexAndStagedAddition()
    {
        await InitAsync();
        await WriteAsync("new.txt", "new\n");
        AssertState(await CaptureAsync(), "new.txt", "untracked", "untracked");
        await GitAsync("add", "new.txt");
        AssertState(await CaptureAsync(), "new.txt", "added", "unchanged");
    }

    [Fact]
    public async Task PackedTreeObjectsAreExplicitlyUnavailable()
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await CommitAsync();
        var id = (await File.ReadAllTextAsync(Path.Combine(root, ".git", "refs", "heads", "main"))).Trim();
        var commitPath = Path.Combine(root, ".git", "objects", id[..2], id[2..]);
        var looseCommit = await File.ReadAllBytesAsync(commitPath);
        await GitAsync("gc", "--prune=now");
        // Keep HEAD and its commit loose, so the unsupported object is the packed tree.
        await WriteAsync(".git/refs/heads/main", id + "\n");
        Directory.CreateDirectory(Path.GetDirectoryName(commitPath)!);
        await File.WriteAllBytesAsync(commitPath, looseCommit);
        var state = await GitMetadataReader.CaptureAsync(root, await new WorkspaceScanner().CaptureAsync(root));
        Assert.NotNull(state);
        Assert.False(state.Available);
        Assert.Empty(state.Paths);
        Assert.Contains(state.Limitations, l => l.Contains("packed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task HooksFiltersHelpersAndConfigIncludesAreNeverExecuted()
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await CommitAsync();
        var command = "sh -c 'echo executed > marker-executed'";
        await GitAsync("config", "core.fsmonitor", command);
        await GitAsync("config", "filter.malicious.clean", command);
        await GitAsync("config", "filter.malicious.smudge", command);
        await GitAsync("config", "diff.external", command);
        await GitAsync("config", "core.sshCommand", command);
        await GitAsync("config", "include.path", "../must-not-be-read");
        await WriteAsync(".git/hooks/post-index-change", "#!/bin/sh\necho executed > marker-executed\n");
        await WriteAsync(".git/hooks/pre-auto-gc", "#!/bin/sh\necho executed > marker-executed\n");
        await WriteAsync(".gitattributes", "*.txt filter=malicious\n");
        await WriteAsync("tracked.txt", "user edit\n");

        var state = await CaptureAsync();
        AssertState(state, "tracked.txt", "unchanged", "unknown");
        Assert.False(File.Exists(Path.Combine(root, "marker-executed")));
        Assert.Contains(state.Limitations, l => l.Contains("never executed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("input")]
    public async Task NewlineNormalizationDoesNotInventCleanWorktree(string autocrlf)
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await CommitAsync();
        await WriteAsync("tracked.txt", "staged\n");
        await GitAsync("add", "tracked.txt");
        await GitAsync("config", "core.autocrlf", autocrlf);
        AssertState(await CaptureAsync(), "tracked.txt", "modified", "unknown");
    }

    [Fact]
    public async Task SnapshotMismatchAndIncompleteDeletionRemainUnknown()
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "one\n");
        await WriteAsync("deleted.txt", "delete\n");
        await CommitAsync();
        var scanner = new WorkspaceScanner();
        var snapshot = await scanner.CaptureAsync(root);
        await WriteAsync("tracked.txt", "two\n");
        AssertState(await CaptureAsync(snapshot), "tracked.txt", "unchanged", "unknown");
        File.Delete(Path.Combine(root, "deleted.txt"));
        snapshot = await scanner.CaptureAsync(root);
        AssertState(await CaptureAsync(snapshot with { IncompletePaths = ["deleted.txt"] }),
            "deleted.txt", "unchanged", "unknown");
    }

    [Fact]
    public async Task CorruptIndexIsUnavailableRatherThanClean()
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await CommitAsync();
        var index = await File.ReadAllBytesAsync(IndexPath);
        index[20] ^= 1;
        await File.WriteAllBytesAsync(IndexPath, index);
        var state = await AssertUnavailableAsync();
        Assert.Contains(state.Limitations, l => l.Contains("checksum", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task UnsupportedIndexVersionsAreUnavailable(int version)
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await CommitAsync();
        var index = await File.ReadAllBytesAsync(IndexPath);
        BinaryPrimitives.WriteInt32BigEndian(index.AsSpan(4, 4), version);
        await WriteIndexAsync(index[..^20]);
        var state = await AssertUnavailableAsync();
        Assert.Contains(state.Limitations, l => l.Contains("index version", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NativeExtendedEntriesRemainUnsupportedInV3AndV4()
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await CommitAsync();
        await GitAsync("update-index", "--skip-worktree", "tracked.txt");
        foreach (int version in new[] { 3, 4 })
        {
            await GitAsync("update-index", $"--index-version={version}");
            var index = await File.ReadAllBytesAsync(IndexPath);
            Assert.Equal(version, BinaryPrimitives.ReadInt32BigEndian(index.AsSpan(4)));
            var state = await AssertUnavailableAsync();
            Assert.Contains(state.Limitations, l => l.Contains("extended", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task MalformedV4EntriesFailEvenWithValidChecksums()
    {
        await InitAsync();
        await WriteAsync("a", "one");
        await WriteAsync("b", "two");
        await GitAsync("add", ".");
        await UseIndexVersionAsync(4);
        var index = await File.ReadAllBytesAsync(IndexPath);
        const int firstName = 12 + 62;
        const int secondName = firstName + 3 + 62; // removal count, 'a', NUL, fixed entry
        var header = index[..secondName];
        foreach (byte[] invalid in new byte[][]
        {
            [.. header, 0x80],                         // unterminated removal
            [.. header, 0xff, 0xff, 0xff, 0xff, 0],     // excessive removal
            [.. header, 2, (byte)'b', 0],              // longer than previous name
            [.. header, 1, (byte)'b'],                 // no terminator before checksum
            [.. header, 0, (byte)'b', 0],              // length flags describe suffix, not full name
            [.. header, 1, 0xff, 0],                   // invalid UTF-8
            [.. header, 0, 0],                         // duplicate path
            [.. header, 1, (byte)'A', 0],              // out of order
            [.. header, 1, (byte)'b', 0, 0]            // v4 has no padding
        })
        {
            await WriteIndexAsync(invalid);
            await AssertUnavailableAsync();
        }
        header[^1] = 4;
        await WriteIndexAsync([.. header, 0, .. "/.."u8, 0]); // reconstructed a/..
        var unsafePath = await AssertUnavailableAsync();
        Assert.Contains(unsafePath.Limitations, l => l.Contains("Unsafe", StringComparison.Ordinal));
        var conflicted = index[..^20];
        conflicted[firstName - 2] |= 0x10;
        await WriteIndexAsync(conflicted);
        await AssertUnavailableAsync();
        var sparse = index[..^20];
        BinaryPrimitives.WriteInt32BigEndian(sparse.AsSpan(12 + 24), 0x4000);
        await WriteIndexAsync(sparse);
        await AssertUnavailableAsync();
        var nullId = index[..^20];
        nullId.AsSpan(12 + 40, 20).Clear();
        await WriteIndexAsync(nullId);
        var invalidId = await AssertUnavailableAsync();
        Assert.Contains(invalidId.Limitations, l => l.Contains("Null index object", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompressedPathsStillRespectTheExpandedIndexBudget()
    {
        await InitAsync();
        await WriteAsync("a", "one");
        await GitAsync("add", ".");
        await UseIndexVersionAsync(4);
        var index = await File.ReadAllBytesAsync(IndexPath);
        const int entries = 4100;
        BinaryPrimitives.WriteInt32BigEndian(index.AsSpan(8), entries);
        var entry = index[12..(12 + 62)];
        BinaryPrimitives.WriteUInt16BigEndian(entry.AsSpan(60), 0xfff);
        using var body = new MemoryStream();
        body.Write(index, 0, 12);
        for (int i = 0; i < entries; i++)
        {
            body.Write(entry);
            body.WriteByte(i == 0 ? (byte)0 : (byte)4);
            if (i == 0) body.Write(Encoding.ASCII.GetBytes(new string('a', 4092)));
            body.Write(Encoding.ASCII.GetBytes($"{i:D4}"));
            body.WriteByte(0);
        }
        await WriteIndexAsync(body.ToArray());
        var state = await AssertUnavailableAsync();
        Assert.Contains(state.Limitations, l => l.Contains("Expanded index", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GitdirFileIsNotFollowed()
    {
        await WriteAsync(".git", "gitdir: ../outside-repository\n");
        var state = await GitMetadataReader.CaptureAsync(root, new());
        Assert.NotNull(state);
        Assert.False(state.Available);
        Assert.Contains(state.Limitations, l => l.Contains("Gitdir files", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IgnoreRulesLeaveUntrackedCandidatesUnknown()
    {
        await InitAsync();
        await WriteAsync(".gitignore", "*.log\n");
        await WriteAsync("ignored.log", "ignored\n");
        AssertState(await CaptureAsync(), "ignored.log", "untracked", "unknown");
    }

    [Fact]
    public async Task CancellationIsNotReportedAsCleanOrUnavailable()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GitMetadataReader.CaptureAsync(root, new(), source.Token));
    }

    [Fact]
    public async Task V4UsesUnsignedUtf8OrderRatherThanUtf16Order()
    {
        await InitAsync();
        // U+10000 follows U+E000 in UTF-8 but starts with a lower UTF-16 surrogate.
        string[] names = ["a", "\ue000", "\U00010000"];
        foreach (var name in names) await WriteAsync(name, "tracked");
        await GitAsync("add", ".");
        await UseIndexVersionAsync(4);

        var state = await CaptureAsync();
        foreach (var name in names) AssertState(state, name, "added", "unchanged");
    }

    [Theory]
    [InlineData("core.sparseCheckout")]
    [InlineData("index.sparse")]
    public async Task SparseSettingsAreUnknownEvenWhenAllEntriesAreOrdinary(string setting)
    {
        await InitAsync();
        await WriteAsync("a", "tracked");
        await GitAsync("add", ".");
        await UseIndexVersionAsync(4);
        AssertState(await CaptureAsync(), "a", "added", "unchanged");
        await WriteAsync(".git/info/sparse-checkout", "/*\n");
        await GitAsync("config", setting, "true");
        var state = await AssertUnavailableAsync();
        Assert.Contains(state.Limitations, l => l.Contains("sparse", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task V4PathLimitIncludesRetainedBytesBeforeUtf8Decoding()
    {
        await InitAsync();
        await WriteAsync("a", "first");
        await WriteAsync("ab", "second");
        await GitAsync("add", ".");
        await UseIndexVersionAsync(4);
        var index = await File.ReadAllBytesAsync(IndexPath);
        Assert.Equal(4, BinaryPrimitives.ReadInt32BigEndian(index.AsSpan(4)));

        // Git retained "a" and wrote a zero strip count followed by "b" for entry two.
        const int secondEntry = 12 + 62 + 3;
        const int suffixOffset = secondEntry + 62 + 1;
        Assert.Equal(new byte[] { 0, (byte)'b', 0 }, index[(suffixOffset - 1)..(suffixOffset + 2)]);
        var suffix = Encoding.UTF8.GetBytes(string.Concat(
            Enumerable.Repeat(new string('\u00e9', 127) + "/b", 16)));
        Assert.Equal(4096, suffix.Length);
        BinaryPrimitives.WriteUInt16BigEndian(index.AsSpan(secondEntry + 60), 0xfff);
        await WriteIndexAsync([.. index[..suffixOffset], .. suffix, 0]);

        var state = await AssertUnavailableAsync();
        Assert.Contains(state.Limitations, l => l.Contains("Invalid index path", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LinkedLooseRefAncestorPreventsPackedFallback()
    {
        await PackedSnapshotAsync();
        var gitDirectory = Path.Combine(root, ".git");
        var refs = Path.Combine(gitDirectory, "refs");
        Directory.Move(refs, Path.Combine(gitDirectory, "saved-refs"));
        if (OperatingSystem.IsWindows())
            await RunAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/d", "/c", "mklink", "/J", @".git\refs", @".git\saved-refs");
        else Directory.CreateSymbolicLink(refs, "saved-refs");
        try
        {
            var state = await AssertUnavailableAsync();
            Assert.Contains(state.Limitations, l => l.Contains("Linked repository path", StringComparison.Ordinal));
        }
        finally { Directory.Delete(refs); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackedHeadIsRecheckedWhenRefChangesDuringCapture(bool looseRefAppears)
    {
        var (snapshot, id) = await PackedSnapshotAsync();
        var files = new FilesDuringCapture(snapshot.Files, () =>
        {
            if (looseRefAppears)
            {
                var heads = Directory.CreateDirectory(Path.Combine(root, ".git", "refs", "heads"));
                File.WriteAllText(Path.Combine(heads.FullName, "main"), id + "\n");
            }
            else
                File.WriteAllText(Path.Combine(root, ".git", "packed-refs"), id + " refs/heads/other\n");
        });

        var state = await AssertUnavailableAsync(snapshot with { Files = files });
        Assert.Contains(state.Limitations, l => l.Contains("changed during capture", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancellationAfterPackedHeadReadPropagates()
    {
        var (snapshot, _) = await PackedSnapshotAsync();
        using var source = new CancellationTokenSource();
        var files = new FilesDuringCapture(snapshot.Files, source.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GitMetadataReader.CaptureAsync(root, snapshot with { Files = files }, source.Token));
    }

    private string IndexPath => Path.Combine(root, ".git", "index");

    private async Task UseIndexVersionAsync(int version)
    {
        await GitAsync("update-index", $"--index-version={version}");
        var index = await File.ReadAllBytesAsync(IndexPath);
        // Git writes v2 when v3 needs no extended flags. Their ordinary entries
        // are identical; promote only the header and checksum, then verify with Git.
        if (version == 3 && BinaryPrimitives.ReadInt32BigEndian(index.AsSpan(4)) == 2)
        {
            BinaryPrimitives.WriteInt32BigEndian(index.AsSpan(4), version);
            await WriteIndexAsync(index[..^20]);
        }
    }

    private Task WriteIndexAsync(byte[] body) =>
        File.WriteAllBytesAsync(IndexPath, [.. body, .. SHA1.HashData(body)]);

    private async Task<string[]> GitStatusAsync() =>
        (await GitAsync("--no-optional-locks", "status", "--porcelain=v1", "-z", "--untracked-files=all"))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private async Task<GitWorkspaceState> AssertUnavailableAsync(WorkspaceSnapshot? snapshot = null)
    {
        var state = Assert.IsType<GitWorkspaceState>(await GitMetadataReader.CaptureAsync(root, snapshot ?? new()));
        Assert.False(state.Available);
        Assert.Empty(state.Paths);
        Assert.Contains(state.Limitations, l => l.Contains("no clean state inferred", StringComparison.OrdinalIgnoreCase));
        return state;
    }

    private async Task<GitWorkspaceState> CaptureAsync(WorkspaceSnapshot? snapshot = null)
    {
        var state = await GitMetadataReader.CaptureAsync(root,
            snapshot ?? await new WorkspaceScanner().CaptureAsync(root));
        Assert.NotNull(state);
        Assert.True(state.Available, string.Join("; ", state.Limitations));
        return state;
    }

    private static void AssertState(GitWorkspaceState state, string path, string index, string worktree)
    {
        var entry = Assert.Single(state.Paths, p => p.Path == path);
        Assert.Equal(index, entry.IndexStatus);
        Assert.Equal(worktree, entry.WorktreeStatus);
    }

    private async Task<(WorkspaceSnapshot Snapshot, string Id)> PackedSnapshotAsync()
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await CommitAsync();
        await UseIndexVersionAsync(4);
        var loosePath = Path.Combine(root, ".git", "refs", "heads", "main");
        var id = (await File.ReadAllTextAsync(loosePath)).Trim();
        await GitAsync("pack-refs", "--all");
        Assert.False(File.Exists(loosePath));
        var snapshot = await new WorkspaceScanner().CaptureAsync(root);
        Assert.NotNull(snapshot.GitState);
        AssertState(snapshot.GitState, "tracked.txt", "unchanged", "unchanged");
        return (snapshot, id);
    }

    // Capture enumerates the snapshot after reading HEAD and before rechecking mutable metadata.
    private sealed class FilesDuringCapture(IReadOnlyList<FileState> files, Action onRead) : IReadOnlyList<FileState>
    {
        public FileState this[int index] => files[index];
        public int Count => files.Count;
        public IEnumerator<FileState> GetEnumerator()
        {
            onRead();
            return files.GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private async Task InitAsync()
    {
        var template = Path.Combine(root, "empty-template");
        Directory.CreateDirectory(template);
        await GitAsync("init", "--initial-branch=main", "--template=" + template, ".");
        Directory.Delete(template);
        await GitAsync("config", "user.name", "ChangeProof Fixture");
        await GitAsync("config", "user.email", "fixture@example.invalid");
        await GitAsync("config", "core.autocrlf", "false");
        await GitAsync("config", "core.filemode", "false");
        await GitAsync("config", "commit.gpgsign", "false");
    }

    private async Task CommitAsync()
    {
        await GitAsync("add", ".");
        await GitAsync("commit", "--quiet", "-m", "Fixture baseline");
    }

    private async Task WriteAsync(string path, string content)
    {
        var fullPath = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, content);
    }

    // External commands are used only for disposable fixtures, never by production capture.
    private Task<string> GitAsync(params string[] arguments) =>
        RunAsync("git", ["-c", "core.longpaths=true", .. arguments]);

    private async Task<string> RunAsync(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(root, "nonexistent-global-config");
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        var stdout = await output;
        Assert.True(process.ExitCode == 0, stdout + (await error));
        return stdout;
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, true);
    }
}
