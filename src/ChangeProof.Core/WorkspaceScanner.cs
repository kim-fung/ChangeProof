using System.Security.Cryptography;
using System.Text;

namespace ChangeProof.Core;

public sealed class WorkspaceScanner
{
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "node_modules", "bin", "obj", ".vs", ".venv", "venv", "target" };
    private const int MaxTextBytes = 128 * 1024;
    private const int MaxFiles = 100_000;

    public static string RootPathHash(string root)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
    }

    public async Task<WorkspaceSnapshot> CaptureAsync(string root, CancellationToken cancellationToken = default)
    {
        root = Path.GetFullPath(root);
        var files = new List<FileState>();
        var errors = new List<string>();
        var incomplete = new HashSet<string>(StringComparer.Ordinal);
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
                    if (Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                    var attributes = File.GetAttributes(path);
                    var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        errors.Add($"Skipped link/reparse point: {relative}");
                        incomplete.Add(relative);
                        continue;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!Excluded.Contains(Path.GetFileName(path))) pending.Push(path);
                        continue;
                    }
                    if (files.Count >= MaxFiles)
                    {
                        errors.Add($"Snapshot exceeds {MaxFiles} files; remaining coverage is unknown.");
                        incomplete.Add(".");
                        pending.Clear();
                        break;
                    }
                    try
                    {
                        var before = new FileInfo(path);
                        var length = before.Length;
                        var modified = before.LastWriteTimeUtc;
                        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                            FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
                        string? text = null;
                        if (length <= MaxTextBytes && length <= remainingTextBytes && !SensitivePath(relative))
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
                                    if (Redactor.Redact(text) != text) text = null;
                                }
                                catch (DecoderFallbackException) { /* Binary/non-UTF8 content has hash evidence only. */ }
                            }
                        }
                        var after = new FileInfo(path);
                        if (length != after.Length || modified != after.LastWriteTimeUtc)
                        {
                            errors.Add($"File changed during snapshot: {relative}");
                            incomplete.Add(relative);
                            continue;
                        }
                        files.Add(new(relative, hash, length, text));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        errors.Add($"Unable to capture {relative}: {ex.GetType().Name}");
                        incomplete.Add(relative);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var relative = Path.GetRelativePath(root, directory).Replace('\\', '/');
                errors.Add($"Incomplete directory {relative}: {ex.Message}");
                incomplete.Add(relative);
            }
        }
        var snapshot = new WorkspaceSnapshot
        {
            Files = files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray(),
            Errors = errors,
            IncompletePaths = incomplete.Order(StringComparer.Ordinal).ToArray(),
            RootPathHash = RootPathHash(root)
        };
        var git = await GitMetadataReader.CaptureAsync(root, snapshot, cancellationToken);
        return snapshot with
        {
            GitState = git,
            GitStatus = git is null ? null : git.Available
                ? string.Join("\n", git.Paths.Select(p => $"{p.IndexStatus} / {p.WorktreeStatus}: {p.Path}"))
                : "Git metadata unavailable: " + string.Join("; ", git.Limitations)
        };
    }

    private static bool SensitivePath(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        return name is ".env" or ".npmrc" or ".pypirc" or ".netrc" or "id_rsa" or "id_ed25519" ||
            name.StartsWith(".env.", StringComparison.Ordinal) ||
            name.Contains("credential", StringComparison.Ordinal) || name.Contains("secret", StringComparison.Ordinal) ||
            new[] { ".pem", ".key", ".pfx", ".p12" }.Any(name.EndsWith);
    }

    public static bool IsPathComplete(WorkspaceSnapshot snapshot, string path) =>
        !(snapshot.Errors.Count > 0 && snapshot.IncompletePaths.Count == 0) &&
        !snapshot.IncompletePaths.Any(p => p == "." || p == path || path.StartsWith(p.TrimEnd('/') + "/", StringComparison.Ordinal));

    public static IReadOnlyList<FileChange> Compare(WorkspaceSnapshot baseline, WorkspaceSnapshot final)
    {
        bool Covered(string path) => IsPathComplete(baseline, path) && IsPathComplete(final, path);
        var before = baseline.Files.Where(f => Covered(f.Path)).ToDictionary(f => f.Path, StringComparer.Ordinal);
        var after = final.Files.Where(f => Covered(f.Path)).ToDictionary(f => f.Path, StringComparer.Ordinal);
        var changes = new List<FileChange>();
        var remainingDiffCharacters = 2 * 1024 * 1024;
        FileChange CreateChange(string kind, FileState? oldFile, FileState? newFile)
        {
            var change = Change(kind, oldFile, newFile);
            if (change.Diff is { } diff)
            {
                if (diff.Length > remainingDiffCharacters)
                {
                    const string omitted = "Text diff omitted: aggregate 2 Mi-character display limit.";
                    if (remainingDiffCharacters < omitted.Length) return change with { Diff = null };
                    remainingDiffCharacters -= omitted.Length;
                    return change with { Diff = omitted };
                }
                remainingDiffCharacters -= diff.Length;
            }
            return change;
        }
        var deleted = before.Values.Where(f => !after.ContainsKey(f.Path)).ToList();
        var created = after.Values.Where(f => !before.ContainsKey(f.Path)).ToList();
        foreach (var file in created.ToArray())
        {
            var matches = deleted.Where(f => f.Hash == file.Hash).ToArray();
            if (matches.Length != 1 || created.Count(f => f.Hash == file.Hash) != 1) continue;
            changes.Add(CreateChange("renamed", matches[0], file));
            deleted.Remove(matches[0]);
            created.Remove(file);
        }
        changes.AddRange(deleted.Select(f => CreateChange("deleted", f, null)));
        changes.AddRange(created.Select(f => CreateChange("created", null, f)));
        changes.AddRange(before.Values.Where(f => after.TryGetValue(f.Path, out var a) && f.Hash != a.Hash)
            .Select(f => CreateChange("modified", f, after[f.Path])));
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
