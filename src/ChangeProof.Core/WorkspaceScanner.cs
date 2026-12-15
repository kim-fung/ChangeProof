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
                        string hash;
                        string? text = null;
                        if (length <= MaxTextBytes && length <= remainingTextBytes && !SensitivePath(relative))
                        {
                            // Read one extra byte to detect growth without buffering an unbounded file.
                            var bytes = new byte[(int)length + 1];
                            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, cancellationToken);
                            if (count != length)
                            {
                                errors.Add($"File changed during snapshot: {relative}");
                                incomplete.Add(relative);
                                continue;
                            }
                            hash = Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, count)));
                            if (!bytes.AsSpan(0, count).Contains((byte)0))
                            {
                                try
                                {
                                    text = new UTF8Encoding(false, true).GetString(bytes, 0, count);
                                    remainingTextBytes -= count;
                                    if (Redactor.Redact(text) != text) text = null;
                                }
                                catch (DecoderFallbackException) { /* Binary/non-UTF8 content has hash evidence only. */ }
                            }
                        }
                        else hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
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
        if (!IsPathComplete(baseline, ".") || !IsPathComplete(final, ".")) return [];
        var omitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in baseline.IncompletePaths.Concat(final.IncompletePaths))
        {
            omitted.Add(path);
            omitted.Add(path.TrimEnd('/') + "/");
        }
        bool Covered(string path)
        {
            if (omitted.Count == 0) return true;
            if (omitted.Contains(path)) return false;
            var prefixes = omitted.GetAlternateLookup<ReadOnlySpan<char>>();
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (prefixes.Contains(path.AsSpan(0, slash + 1))) return false;
            return true;
        }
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
        var renamed = new HashSet<string>(StringComparer.Ordinal);
        if (created.Count > 0 && deleted.Count > 0)
        {
            var byHash = deleted.ToLookup(f => f.Hash, StringComparer.Ordinal);
            // GroupBy preserves first appearance in the created list, including for diff budgeting.
            foreach (var group in created.GroupBy(f => f.Hash, StringComparer.Ordinal))
            {
                var matches = byHash[group.Key];
                if (group.Count() != 1 || matches.Count() != 1) continue;
                changes.Add(CreateChange("renamed", matches.Single(), group.Single()));
                renamed.Add(group.Key);
            }
        }
        foreach (var file in deleted)
            if (!renamed.Contains(file.Hash)) changes.Add(CreateChange("deleted", file, null));
        foreach (var file in created)
            if (!renamed.Contains(file.Hash)) changes.Add(CreateChange("created", null, file));
        changes.AddRange(before.Values.Where(f => after.TryGetValue(f.Path, out var a) && f.Hash != a.Hash)
            .Select(f => CreateChange("modified", f, after[f.Path])));
        return changes.OrderBy(c => c.Path, StringComparer.Ordinal).ToArray();
    }

    private static FileChange Change(string kind, FileState? before, FileState? after)
    {
        var path = (after ?? before!).Path;
        var previousPath = kind == "renamed" ? before!.Path : null;
        var (manifest, lockfile) = DependencyFlags(path);
        if (previousPath is not null)
        {
            var previous = DependencyFlags(previousPath);
            manifest |= previous.Manifest;
            lockfile |= previous.Lockfile;
        }
        return new(Guid.NewGuid().ToString("N"), kind, path, previousPath,
            before?.Hash, after?.Hash, Diff(before, after),
            "Observed during session; concurrent external changes cannot be attributed to the agent", manifest, lockfile);
    }

    private static (bool Manifest, bool Lockfile) DependencyFlags(string path)
    {
        var name = Path.GetFileName(path);
        var manifest = name is "package.json" or "pyproject.toml" or "requirements.txt" or "Cargo.toml"
            or "Directory.Packages.props" ||
            (name.StartsWith("requirements-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) ||
            name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);
        var lockfile = name is "package-lock.json" or "yarn.lock" or "pnpm-lock.yaml" or "Cargo.lock"
            or "poetry.lock" or "uv.lock" or "packages.lock.json";
        return (manifest, lockfile);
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
