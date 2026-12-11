using System.Diagnostics;
using System.Text.Json;
using ChangeProof.Core;
using Xunit;
using static ChangeProof.Review.Tests.ReceiptFixture;

namespace ChangeProof.Review.Tests;

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Requires Windows NTFS guarded file handles."; }
}

public class WorkspaceTests
{
    private sealed class Fixture : IDisposable
    {
        internal readonly DirectoryInfo Scratch = Directory.CreateTempSubdirectory("changeproof-review-");
        internal string Source => Path.Combine(Scratch.FullName, "isolated");
        internal string Target => Path.Combine(Scratch.FullName, "target");
        internal string Other => Path.Combine(Scratch.FullName, "outside");
        internal SessionReceipt Receipt { get; set; }
        internal Fixture(params (string Path, string? Before, string? After)[] files)
        {
            foreach (var dir in new[] { Source, Target, Other }) Directory.CreateDirectory(dir);
            foreach (var (path, oldValue, newValue) in files)
            {
                if (oldValue is not null) Write(Target, path, oldValue);
                if (newValue is not null) Write(Source, path, newValue);
            }
            Receipt = ReceiptFixture.Receipt(files) with { Launch = new() { WorkingDirectory = Source } };
        }
        internal static void Write(string root, string path, string value)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, value);
        }
        internal WorkspacePreview Preview(params string[] paths) => WorkspaceAcceptance.Preview(Receipt, Source, Target, paths);
        internal WorkspacePreview Ready(params string[] paths)
        {
            var p = Preview(paths);
            Assert.All(p.Items, item => Assert.True(item.CanApply, item.Detail));
            return p;
        }
        public void Dispose() => Scratch.Delete(recursive: true);
    }

    [WindowsFact]
    public async Task ScannerToSelectiveApplyAndRollbackPreservesUnselectedFilesAndPrivateBytes()
    {
        using var f = new Fixture(("a.txt", "private-original", "private-original"), ("untouched", "1", "1"));
        var scanner = new WorkspaceScanner();
        var before = await scanner.CaptureAsync(f.Source);
        Fixture.Write(f.Source, "a.txt", "private-agent-proposal");
        Fixture.Write(f.Source, "new", "added");
        Fixture.Write(f.Source, "untouched", "do not accept");
        var after = await scanner.CaptureAsync(f.Source);
        f.Receipt = f.Receipt with { Baseline = before, Final = after, Changes = WorkspaceScanner.Compare(before, after) };
        var p = f.Ready("new", "untouched", "a.txt");
        Assert.False(File.Exists(Path.Combine(f.Target, "new")));
        var applied = WorkspaceAcceptance.Apply(p, ["new", "a.txt"]);
        Assert.All(applied.Outcomes, x => Assert.True(x.Succeeded, x.Detail));
        Assert.Equal("private-agent-proposal", File.ReadAllText(Path.Combine(f.Target, "a.txt")));
        Assert.Equal("1", File.ReadAllText(Path.Combine(f.Target, "untouched")));
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(applied) + JsonSerializer.Serialize(p));
        var undo = WorkspaceAcceptance.Rollback(applied, ["a.txt", "new"]);
        Assert.All(undo, x => Assert.True(x.Succeeded, x.Detail));
        Assert.False(File.Exists(Path.Combine(f.Target, "new")));
        Assert.Equal("private-original", File.ReadAllText(Path.Combine(f.Target, "a.txt")));
        Assert.Throws<ArgumentException>(() => WorkspaceAcceptance.Rollback(applied, ["new"]));
    }

    [WindowsFact]
    public void ChangedSincePreviewOrUnreviewedSelectionCannotOverwriteWork()
    {
        using var f = new Fixture(("a", "base", "proposed"), ("b", null, "new"), ("c", "old", "newer"));
        var p = f.Ready("a", "b", "c");
        Assert.Throws<ArgumentException>(() => WorkspaceAcceptance.Apply(p, []));
        Assert.Throws<ArgumentException>(() => WorkspaceAcceptance.Apply(p, ["a", "unknown"]));
        Fixture.Write(f.Target, "a", "changed locally");
        Fixture.Write(f.Target, "b", "late arrival");
        Fixture.Write(f.Source, "c", "unreviewed");
        var result = WorkspaceAcceptance.Apply(p, ["a", "b", "c"]);
        Assert.False(result.Succeeded);
        Assert.All(result.Outcomes, o => Assert.False(o.Succeeded));
        Assert.Equal("changed locally", File.ReadAllText(Path.Combine(f.Target, "a")));
        Assert.Equal("late arrival", File.ReadAllText(Path.Combine(f.Target, "b")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(f.Target, "c")));
    }

    [WindowsFact]
    public void RollbackRefusesNewContentAndSameContentReplacementIdentity()
    {
        using var f = new Fixture(("mod", "orig", "proposal"), ("add", null, "same bytes"));
        var applied = WorkspaceAcceptance.Apply(f.Ready("mod", "add"), ["mod", "add"]);
        Assert.All(applied.Outcomes, x => Assert.True(x.Succeeded, x.Detail));
        Fixture.Write(f.Target, "mod", "later user's data");
        File.Move(Path.Combine(f.Target, "add"), Path.Combine(f.Target, "moved"));
        Fixture.Write(f.Target, "add", "same bytes");
        Assert.All(WorkspaceAcceptance.Rollback(applied, ["mod", "add"]), o => Assert.False(o.Succeeded));
        Assert.Equal("later user's data", File.ReadAllText(Path.Combine(f.Target, "mod")));
        Assert.Equal("same bytes", File.ReadAllText(Path.Combine(f.Target, "add")));
    }

    [WindowsFact]
    public void RefusesTamperedIncompleteAndRenamedEvidence()
    {
        using var f = new Fixture(("name", "a", "b"));
        var original = f.Receipt;
        foreach (var invalid in new[] { original with { Changes = [original.Changes[0] with { BeforeHash = null }] },
                     original with { Final = original.Final! with { IncompletePaths = ["name"] } },
                     original with { Changes = [original.Changes[0] with { Kind = "renamed", PreviousPath = "x" }] },
                     original with { Baseline = original.Baseline with { Errors = ["unknown coverage"] } } })
        {
            f.Receipt = invalid;
            var preview = f.Preview("name");
            Assert.False(Assert.Single(preview.Items).CanApply);
            Assert.False(WorkspaceAcceptance.Apply(preview, ["name"]).Succeeded);
        }
        Assert.Equal("a", File.ReadAllText(Path.Combine(f.Target, "name")));
    }

    [WindowsFact]
    public void RejectsAlternateStreamsHardlinksTraversalAndOverlappingRoots()
    {
        using var f = new Fixture(("name", "a", "b"));
        foreach (var bad in new[] { @"..\outside\x", @"C:\file", "/file", "folder//name", "name:stream", ".git/config",
                     "a./name", "nul.log", "CONOUT$", "COM\u00b9.txt", "a~1", @"\\?\C:\file" })
            Assert.Throws<ArgumentException>(() => f.Preview(bad));
        Assert.Throws<ArgumentException>(() => WorkspaceAcceptance.Preview(f.Receipt, f.Source, f.Source, ["name"]));
        Assert.Throws<ArgumentException>(() => WorkspaceAcceptance.Preview(f.Receipt, f.Target, f.Other, ["name"]));
        var file = Path.Combine(f.Target, "name");
        File.WriteAllText(file + ":extra", "metadata");
        Assert.False(Assert.Single(f.Preview("name").Items).CanApply);
        File.Delete(file + ":extra");
        Link(f.Scratch.FullName, "/H", @"outside\alias", @"target\name");
        Assert.False(Assert.Single(f.Preview("name").Items).CanApply);
        Assert.Equal("a", File.ReadAllText(Path.Combine(f.Other, "alias")));
    }

    [WindowsFact]
    public void RechecksPinnedParentIdentityAndRejectsJunctionAfterPreview()
    {
        using var f = new Fixture(("dir/name", "base", "proposed"));
        Fixture.Write(f.Other, "name", "base");
        var p = f.Ready("dir/name");
        var parent = Path.Combine(f.Target, "dir");
        Directory.Move(parent, parent + "-moved");
        Link(f.Scratch.FullName, "/J", @"target\dir", f.Other);
        try
        {
            Assert.False(WorkspaceAcceptance.Apply(p, ["dir/name"]).Succeeded);
            Assert.False(Assert.Single(f.Preview("dir/name").Items).CanApply);
            Assert.Equal("base", File.ReadAllText(Path.Combine(f.Other, "name")));
        }
        finally { Directory.Delete(parent); }
    }

    private static void Link(string cwd, string option, string name, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, WorkingDirectory = cwd,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.Arguments = $"/d /c mklink {option} \"{name}\" \"{target}\"";
        using var p = Process.Start(start)!;
        Assert.True(p.WaitForExit(10000) && p.ExitCode == 0, p.StandardError.ReadToEnd());
    }
}
