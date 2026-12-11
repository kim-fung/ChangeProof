using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace ChangeProof.Core;

public sealed class WorkspaceScanner
{
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "node_modules", "bin", "obj", ".vs", ".venv", "venv", "target" };
    private const int MaxTextBytes = 128 * 1024;
    private const int MaxFiles = 100_000;

    public async Task<WorkspaceSnapshot> CaptureAsync(string root, CancellationToken cancellationToken = default)
    {
        root = Path.GetFullPath(root);
        var files = new List<FileState>();
        var errors = new List<string>();
        var pending = new Stack<string>();
        long remainingTextBytes = 16 * 1024 * 1024;
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var attributes = File.GetAttributes(path);
                    var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        errors.Add($"Skipped link/reparse point: {relative}");
                        continue;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!Excluded.Contains(Path.GetFileName(path))) pending.Push(path);
                        continue;
                    }
                    if (files.Count >= MaxFiles) throw new IOException($"Snapshot exceeds {MaxFiles} files.");
                    try
                    {
                        var before = new FileInfo(path);
                        var length = before.Length;
                        var modified = before.LastWriteTimeUtc;
                        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                            FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
                        string? text = null;
                        if (length <= MaxTextBytes && length <= remainingTextBytes)
                        {
                            stream.Position = 0;
                            using var memory = new MemoryStream();
                            await stream.CopyToAsync(memory, cancellationToken);
                            var bytes = memory.ToArray();
                            if (!bytes.Contains((byte)0))
                            {
                                try
                                {
                                    text = new UTF8Encoding(false, true).GetString(bytes);
                                    remainingTextBytes -= bytes.Length;
                                }
                                catch (DecoderFallbackException) { /* Binary/non-UTF8 content has hash evidence only. */ }
                            }
                        }
                        var after = new FileInfo(path);
                        if (length != after.Length || modified != after.LastWriteTimeUtc)
                            errors.Add($"File changed during snapshot: {relative}");
                        files.Add(new(relative, hash, length, text));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { errors.Add($"Unable to capture {relative}: {ex.GetType().Name}"); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { errors.Add($"Incomplete directory {Path.GetRelativePath(root, directory)}: {ex.Message}"); }
        }
        return new()
        {
            Files = files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray(),
            Errors = errors,
            GitStatus = await CaptureGitAsync(root, errors, cancellationToken)
        };
    }

    private static async Task<string?> CaptureGitAsync(string root, List<string> errors, CancellationToken ct)
    {
        try
        {
            using var process = new Process { StartInfo = new("git") { WorkingDirectory = root,
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true } };
            foreach (var argument in new[] { "--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=normal" })
                process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(true);
                ct.ThrowIfCancellationRequested();
                errors.Add("Git status timed out.");
                return null;
            }
            var stderr = await error;
            if (process.ExitCode == 0) return await output;
            if (!stderr.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
                errors.Add($"Git status unavailable (exit {process.ExitCode}).");
            return null;
        }
        catch (System.ComponentModel.Win32Exception) { errors.Add("Git executable unavailable."); return null; }
    }

    public static IReadOnlyList<FileChange> Compare(WorkspaceSnapshot baseline, WorkspaceSnapshot final)
    {
        var before = baseline.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var after = final.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var changes = new List<FileChange>();
        var deleted = before.Values.Where(f => !after.ContainsKey(f.Path)).ToList();
        var created = after.Values.Where(f => !before.ContainsKey(f.Path)).ToList();
        foreach (var file in created.ToArray())
        {
            var matches = deleted.Where(f => f.Hash == file.Hash).ToArray();
            if (matches.Length != 1 || created.Count(f => f.Hash == file.Hash) != 1) continue;
            changes.Add(Change("renamed", matches[0], file));
            deleted.Remove(matches[0]);
            created.Remove(file);
        }
        changes.AddRange(deleted.Select(f => Change("deleted", f, null)));
        changes.AddRange(created.Select(f => Change("created", null, f)));
        changes.AddRange(before.Values.Where(f => after.TryGetValue(f.Path, out var a) && f.Hash != a.Hash)
            .Select(f => Change("modified", f, after[f.Path])));
        // A failed read is not proof of a deletion or creation.
        if (baseline.Errors.Count != 0 || final.Errors.Count != 0)
            changes = changes.Select(c => c with { Attribution = "Potentially unattributed; incomplete snapshot coverage" }).ToList();
        return changes.OrderBy(c => c.Path, StringComparer.Ordinal).ToArray();
    }

    private static FileChange Change(string kind, FileState? before, FileState? after)
    {
        var path = (after ?? before!).Path;
        var name = Path.GetFileName(path);
        var manifest = name is "package.json" or "pyproject.toml" or "requirements.txt" or "Cargo.toml"
            or "Directory.Packages.props" || name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
        var lockfile = name is "package-lock.json" or "yarn.lock" or "pnpm-lock.yaml" or "Cargo.lock"
            or "poetry.lock" or "uv.lock" or "packages.lock.json";
        return new(Guid.NewGuid().ToString("N"), kind, path, kind == "renamed" ? before!.Path : null,
            before?.Hash, after?.Hash, Diff(before, after),
            "Observed during session; concurrent external changes cannot be attributed to the agent", manifest, lockfile);
    }

    private static string? Diff(FileState? before, FileState? after)
    {
        if ((before is not null && before.Text is null) || (after is not null && after.Text is null)) return null;
        var oldLines = (before?.Text ?? "").Replace("\r\n", "\n").Split('\n');
        var newLines = (after?.Text ?? "").Replace("\r\n", "\n").Split('\n');
        if (oldLines.Length + newLines.Length > 4000) return "Text diff omitted: exceeds 4000-line display limit.";
        var result = new StringBuilder($"--- {before?.Path ?? "/dev/null"}\n+++ {after?.Path ?? "/dev/null"}\n");
        result.AppendLine($"@@ -1,{(before is null ? 0 : oldLines.Length)} +1,{(after is null ? 0 : newLines.Length)} @@");
        if (before is not null) foreach (var line in oldLines) result.Append('-').AppendLine(line);
        if (after is not null) foreach (var line in newLines) result.Append('+').AppendLine(line);
        return result.ToString();
    }
}
