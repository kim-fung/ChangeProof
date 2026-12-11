using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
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

    [Fact]
    public async Task CapturesStagedUnstagedAndUntrackedBaselineSeparatelyFromSessionChanges()
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await WriteAsync("nested/unchanged.txt", "unchanged\n");
        await CommitAsync();
        await WriteAsync("tracked.txt", "staged\n");
        await GitAsync("add", "tracked.txt");
        await WriteAsync("tracked.txt", "pre-existing user edit\n");
        await WriteAsync("untracked.txt", "pre-existing untracked\n");

        var scanner = new WorkspaceScanner();
        var baseline = await scanner.CaptureAsync(root);
        var state = await CaptureAsync(baseline);
        AssertState(state, "tracked.txt", "modified", "modified");
        AssertState(state, "untracked.txt", "untracked", "untracked");
        AssertState(state, "nested/unchanged.txt", "unchanged", "unchanged");
        await WriteAsync("tracked.txt", "session edit\n");
        var changes = WorkspaceScanner.Compare(baseline, await scanner.CaptureAsync(root));
        var change = Assert.Single(changes);
        Assert.Equal("tracked.txt", change.Path);
        Assert.Contains("pre-existing user edit", change.Diff);
        AssertState(state, "tracked.txt", "modified", "modified");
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
    public async Task PackedHeadIsExplicitlyUnavailable()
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
        var indexPath = Path.Combine(root, ".git", "index");
        var index = await File.ReadAllBytesAsync(indexPath);
        index[20] ^= 1;
        await File.WriteAllBytesAsync(indexPath, index);
        var state = await GitMetadataReader.CaptureAsync(root, new());
        Assert.NotNull(state);
        Assert.False(state.Available);
        Assert.Contains(state.Limitations, l => l.Contains("checksum", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task UnsupportedIndexVersionsAreUnavailable(int version)
    {
        await InitAsync();
        await WriteAsync("tracked.txt", "committed\n");
        await CommitAsync();
        var indexPath = Path.Combine(root, ".git", "index");
        var index = await File.ReadAllBytesAsync(indexPath);
        BinaryPrimitives.WriteInt32BigEndian(index.AsSpan(4, 4), version);
        SHA1.HashData(index.AsSpan(0, index.Length - 20)).CopyTo(index, index.Length - 20);
        await File.WriteAllBytesAsync(indexPath, index);
        var state = await GitMetadataReader.CaptureAsync(root, new());
        Assert.NotNull(state);
        Assert.False(state.Available);
        Assert.Contains(state.Limitations, l => l.Contains("version 2", StringComparison.Ordinal));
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

    // Git is used only to construct disposable fixtures, never by production capture.
    private async Task GitAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(root, "nonexistent-global-config");
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.longpaths=true");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0, (await output) + (await error));
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, true);
    }
}
