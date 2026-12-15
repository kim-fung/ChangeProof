using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ChangeProof.Core;

/// <summary>
/// Reads bounded, in-root Git metadata without starting Git or evaluating configuration,
/// hooks, filters, includes, or helpers. Supports ordinary SHA-1 indexes v2-v4,
/// loose or packed local branch refs, and loose commit and tree objects only.
/// Status values are unchanged, added, modified,
/// deleted, untracked, and unknown; these are separate from session file deltas.
/// </summary>
public static class GitMetadataReader
{
    private const int MaxMetadataBytes = 16 * 1024 * 1024;
    private const int MaxPathBytes = 4096;
    private const int MaxPaths = 100_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static async Task<GitWorkspaceState?> CaptureAsync(string root, WorkspaceSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var reader = new Reader(Path.GetFullPath(root), cancellationToken);
            reader.ValidateRoot();
            if (!reader.Exists(".git")) return null;
            return await reader.CaptureAsync(snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidDataException or DecoderFallbackException or ArgumentException or OverflowException)
        {
            return new(false, [], [$"Git metadata unavailable: {ex.GetType().Name}; no clean state inferred."]);
        }
    }

    private sealed record Entry(string ObjectId, int Mode, bool AssumeValid = false);

    private sealed class Reader(string root, CancellationToken cancellationToken)
    {
        private readonly Dictionary<string, byte[]?> observed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> observedPresence = new(StringComparer.Ordinal);
        private readonly List<string> limitations = [];
        private long objectBudget = 64L * 1024 * 1024;
        private long workspaceBudget = 512L * 1024 * 1024;
        private int objectCount;

        private static InvalidDataException Unsupported(string message) => new(message);

        public void ValidateRoot()
        {
            for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw Unsupported("Linked repository root or ancestor.");
        }

        // Check every component, not merely the final file. No metadata-supplied path
        // may redirect a subsequent open through a directory junction or symlink.
        private string SafePath(string relative)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.IsPathRooted(relative) || relative.Contains('\\') ||
                relative.Split('/').Any(p => p is "" or "." or ".." || p.Contains(':')))
                throw Unsupported("Unsafe metadata path.");
            var current = root;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw Unsupported("Linked repository root.");
            foreach (var component in relative.Split('/'))
            {
                current = Path.Combine(current, component);
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw Unsupported("Linked repository path.");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            return current;
        }

        public bool Exists(string path)
        {
            try { _ = File.GetAttributes(SafePath(path)); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private bool ObserveExists(string path)
        {
            var exists = Exists(path);
            observedPresence.TryAdd(path, exists);
            return exists;
        }

        private async Task<byte[]?> ReadAsync(string path, int maximum, bool observe = false)
        {
            var fullPath = SafePath(path);
            byte[]? result;
            try
            {
                await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length > maximum) throw Unsupported("Git metadata exceeds read limit.");
                using var buffer = new MemoryStream();
                var block = new byte[8192];
                int count;
                while ((count = await stream.ReadAsync(block, cancellationToken)) > 0)
                {
                    if (buffer.Length + count > maximum) throw Unsupported("Git metadata exceeds read limit.");
                    buffer.Write(block, 0, count);
                }
                result = buffer.ToArray();
            }
            catch (FileNotFoundException) { result = null; }
            catch (DirectoryNotFoundException) { result = null; }
            if (observe) observed.TryAdd(path, result);
            return result;
        }

        public async Task<GitWorkspaceState> CaptureAsync(WorkspaceSnapshot snapshot)
        {
            try
            {
                if ((File.GetAttributes(SafePath(".git")) & FileAttributes.Directory) == 0)
                    throw Unsupported("Gitdir files (worktrees/submodules) are unsupported.");
                if (Exists(".git/index.lock") || Exists(".git/shallow") || Exists(".git/info/grafts"))
                    throw Unsupported("Locked, shallow, or grafted repositories are unsupported.");
                var configBytes = await ReadAsync(".git/config", 256 * 1024, true)
                    ?? throw Unsupported("Repository configuration is missing.");
                var config = ParseConfig(Utf8.GetString(configBytes));
                if (config.GetValueOrDefault("core.repositoryformatversion", "0") != "0" ||
                    config.ContainsKey("extensions.objectformat") || config.ContainsKey("extensions.worktreeconfig") ||
                    config.GetValueOrDefault("core.bare", "false") != "false")
                    throw Unsupported("Only ordinary non-bare SHA-1 repositories are supported.");
                if (config.GetValueOrDefault("core.sparsecheckout", "false") != "false" ||
                    config.GetValueOrDefault("index.sparse", "false") != "false")
                    throw Unsupported("Sparse checkout and sparse indexes are unsupported.");

                var index = ReadIndex(await ReadAsync(".git/index", MaxMetadataBytes, true));
                var head = await ReadHeadAsync();
                var files = new Dictionary<string, FileState>(StringComparer.Ordinal);
                foreach (var file in snapshot.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidatePath(file.Path);
                    if (!files.TryAdd(file.Path, file)) throw Unsupported("Duplicate snapshot path.");
                }
                var paths = index.Keys.Concat(head.Keys).Concat(files.Keys)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                if (paths.Length > MaxPaths || paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
                    throw Unsupported("Too many paths or case-ambiguous paths.");

                bool normalization = config.Any(p => p.Key.StartsWith("include.", StringComparison.Ordinal) ||
                    p.Key.StartsWith("includeif.", StringComparison.Ordinal) ||
                    p.Key.StartsWith("filter.", StringComparison.Ordinal) ||
                    p.Key is "core.attributesfile" or "core.eol" or "core.workingtreeencoding" or "core.worktree") ||
                    config.GetValueOrDefault("core.autocrlf") != "false" ||
                    paths.Any(p => p.Split('/').Last().Equals(".gitattributes", StringComparison.OrdinalIgnoreCase)) ||
                    ObserveExists(".git/info/attributes");
                bool ignoredUnknown = config.ContainsKey("core.excludesfile") ||
                    paths.Any(p => p.Split('/').Last().Equals(".gitignore", StringComparison.OrdinalIgnoreCase));
                foreach (var directory in paths.SelectMany(p => Ancestors(p)).Distinct(StringComparer.Ordinal))
                {
                    normalization |= ObserveExists(directory + ".gitattributes");
                    ignoredUnknown |= ObserveExists(directory + ".gitignore");
                }
                var excludes = await ReadAsync(".git/info/exclude", 256 * 1024, true);
                ignoredUnknown |= excludes is not null && Utf8.GetString(excludes).Split('\n')
                    .Any(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#'));
                if (normalization)
                    limitations.Add("Worktree status is unknown where attributes, filters, includes, or newline normalization may apply; explicit core.autocrlf=false is required.");
                if (ignoredUnknown)
                    limitations.Add("Ignore rules are not evaluated; untracked candidates have unknown worktree status.");
                limitations.Add("Read-only, non-atomic raw-byte metadata capture; system/global configuration and environment overrides are not read, Git is never executed, and rename detection is not performed.");
                if (snapshot.IncompletePaths.Count != 0 || snapshot.Errors.Count != 0)
                    limitations.Add("Snapshot coverage is incomplete; absence outside complete snapshot paths is not evidence of a clean worktree.");
                var states = new List<GitPathState>(paths.Length);
                foreach (var path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    index.TryGetValue(path, out var indexed);
                    head.TryGetValue(path, out var committed);
                    var staged = indexed is null ? committed is null ? "untracked" : "deleted"
                        : committed is null ? "added"
                        : indexed.ObjectId == committed.ObjectId && indexed.Mode == committed.Mode ? "unchanged" : "modified";
                    var worktree = "unknown";
                    if (WorkspaceScanner.IsPathComplete(snapshot, path) && !normalization &&
                        indexed?.AssumeValid != true)
                    {
                        files.TryGetValue(path, out var file);
                        var exists = Exists(path);
                        if (!exists && file is null)
                            worktree = indexed is null ? "unchanged" : "deleted";
                        else if (exists && file is not null)
                        {
                            var blob = await WorkspaceBlobAsync(path, file);
                            if (blob is not null)
                            {
                                if (indexed is null) worktree = ignoredUnknown ? "unknown" : "untracked";
                                else if (blob != indexed.ObjectId) worktree = "modified";
                                else worktree = WorktreeModeMatches(path, indexed.Mode, config) ? "unchanged" : "unknown";
                            }
                        }
                    }
                    states.Add(new(path, staged, worktree));
                }
                if (states.Any(s => s.WorktreeStatus == "unknown"))
                    limitations.Add("Unknown paths may be incomplete, excluded from the snapshot, unstable, linked, oversized, or subject to unsupported file-mode semantics.");
                // Detect mutable index/ref/config changes across the capture. Loose objects
                // are content-addressed and verified independently below.
                foreach (var pair in observed)
                {
                    var again = await ReadAsync(pair.Key, MaxMetadataBytes);
                    if (!(pair.Value is null ? again is null : again is not null && pair.Value.AsSpan().SequenceEqual(again)))
                        throw Unsupported("Git metadata changed during capture.");
                }
                foreach (var pair in observedPresence)
                    if (Exists(pair.Key) != pair.Value)
                        throw Unsupported("Git metadata presence changed during capture.");
                if (Exists(".git/index.lock")) throw Unsupported("Index became locked during capture.");
                return new(true, states, limitations);
            }
            catch (InvalidDataException ex)
            {
                return new(false, [], [$"Git metadata unsupported or invalid: {ex.Message} No clean state inferred."]);
            }
        }

        private static Dictionary<string, string> ParseConfig(string text)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            string? section = null;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is '#' or ';') continue;
                if (line.StartsWith('['))
                {
                    var end = line.IndexOf(']');
                    if (end < 0 || line[(end + 1)..].Trim() is { Length: > 0 } trailing &&
                        trailing[0] is not '#' and not ';')
                        throw Unsupported("Unsupported configuration syntax.");
                    var header = line[1..end].Trim();
                    var split = header.IndexOfAny([' ', '\t', '.']);
                    section = (split < 0 ? header : header[..split] + ".subsection").ToLowerInvariant();
                    if (section.Length == 0) throw Unsupported("Invalid configuration section.");
                    continue;
                }
                if (section is null || line.EndsWith('\\')) throw Unsupported("Unsupported configuration syntax.");
                var equals = line.IndexOf('=');
                var key = (equals < 0 ? line : line[..equals]).Trim().ToLowerInvariant();
                if (key.Length == 0 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                    throw Unsupported("Unsupported configuration key.");
                var value = equals < 0 ? "true" : line[(equals + 1)..].Trim();
                // Complex values do not need interpretation: they cannot authorize raw-byte
                // comparisons, and are never followed or executed.
                result[section + "." + key] = value.ToLowerInvariant();
            }
            return result;
        }

        private static IEnumerable<string> Ancestors(string path)
        {
            yield return "";
            for (int i = 0; i < path.Length; i++)
                if (path[i] == '/') yield return path[..(i + 1)];
        }

        private Dictionary<string, Entry> ReadIndex(byte[]? data)
        {
            var result = new Dictionary<string, Entry>(StringComparer.Ordinal);
            if (data is null) return result;
            if (data.Length < 32 || !data.AsSpan(0, 4).SequenceEqual("DIRC"u8))
                throw Unsupported("Invalid index header.");
            var version = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4));
            if (version is not (2 or 3 or 4)) throw Unsupported("Only index versions 2, 3 and 4 are supported.");
            if (!SHA1.HashData(data.AsSpan(0, data.Length - 20)).AsSpan().SequenceEqual(data.AsSpan(data.Length - 20)))
                throw Unsupported("Index checksum mismatch.");
            uint count = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8, 4));
            if (count > MaxPaths) throw Unsupported("Index entry count exceeds limit.");
            int offset = 12, end = data.Length - 20, expandedSize = data.Length;
            var pathBytes = new byte[MaxPathBytes];
            int previousLength = 0;
            for (int i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (end - offset < 63) throw Unsupported("Truncated index entry.");
                var start = offset;
                int mode = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(start + 24, 4)));
                if (mode is not 0x81a4 and not 0x81ed) throw Unsupported("Symlinks, submodules, and sparse index entries are unsupported.");
                var objectId = data.AsSpan(start + 40, 20);
                if (!objectId.ContainsAnyExcept((byte)0)) throw Unsupported("Null index object identifier.");
                var id = Convert.ToHexStringLower(objectId);
                ushort flags = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + 60, 2));
                if ((flags & 0x7000) != 0) throw Unsupported("Conflicted or extended index entries are unsupported.");
                offset += 62;
                // Git can share part of a UTF-8 character. Reconstruct bytes before decoding.
                var prefix = version == 4 ? ReadPrefixLength(data.AsSpan(0, end), ref offset, previousLength) : 0;
                expandedSize += prefix;
                if (expandedSize > MaxMetadataBytes) throw Unsupported("Expanded index exceeds read limit.");
                var nul = Array.IndexOf(data, (byte)0, offset, Math.Min(end - offset, MaxPathBytes - prefix + 1));
                if (nul < 0) throw Unsupported("Invalid index path.");
                var suffix = data.AsSpan(offset, nul - offset);
                var length = prefix + suffix.Length;
                if ((flags & 0xfff) != Math.Min(length, 0xfff)) throw Unsupported("Index path length mismatch.");
                if (i > 0 && suffix.SequenceCompareTo(pathBytes.AsSpan(prefix, previousLength - prefix)) <= 0)
                    throw Unsupported("Duplicate or out-of-order index path.");
                suffix.CopyTo(pathBytes.AsSpan(prefix));
                previousLength = length;
                var path = Utf8.GetString(pathBytes, 0, length);
                ValidatePath(path);
                if (!result.TryAdd(path, new(id, mode, (flags & 0x8000) != 0)))
                    throw Unsupported("Duplicate index path.");
                offset = version == 4 ? nul + 1 : start + ((nul - start + 8) / 8 * 8);
                if (offset > end || data.AsSpan(nul, offset - nul).ContainsAnyExcept((byte)0))
                    throw Unsupported("Invalid index padding.");
            }
            while (offset < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (end - offset < 8) throw Unsupported("Invalid index extension.");
                var name = Encoding.ASCII.GetString(data, offset, 4);
                int size = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + 4, 4)));
                if (name != "TREE" || size > end - offset - 8)
                    throw Unsupported("Unsupported index extension.");
                offset += 8 + size;
            }
            return result;
        }

        private static int ReadPrefixLength(ReadOnlySpan<byte> data, ref int offset, int previousLength)
        {
            // v4 uses Git's OFS_DELTA encoding: increment before each subsequent 7-bit group.
            int remove = 0;
            while (offset < data.Length)
            {
                var value = data[offset++];
                remove = (remove << 7) | (value & 0x7f);
                if (remove > previousLength) throw Unsupported("Invalid index prefix length.");
                if ((value & 0x80) == 0) return previousLength - remove;
                remove++;
            }
            throw Unsupported("Truncated index prefix length.");
        }

        private async Task<Dictionary<string, Entry>> ReadHeadAsync()
        {
            if (ObserveExists(".git/HEAD.lock")) throw Unsupported("HEAD is locked.");
            var headBytes = await ReadAsync(".git/HEAD", 4096, true)
                ?? throw Unsupported("HEAD is missing.");
            var head = Utf8.GetString(headBytes).TrimEnd('\r', '\n');
            if (head.StartsWith("ref: ", StringComparison.Ordinal))
            {
                var reference = head[5..];
                if (!reference.StartsWith("refs/heads/", StringComparison.Ordinal))
                    throw Unsupported("Only local branch HEAD references are supported.");
                ValidateReference(reference);
                if (ObserveExists(".git/" + reference + ".lock")) throw Unsupported("Branch reference is locked.");
                var refBytes = await ReadAsync(".git/" + reference, 4096, true);
                if (refBytes is null)
                {
                    if (ObserveExists(".git/packed-refs.lock")) throw Unsupported("Packed references are locked.");
                    var packed = await ReadAsync(".git/packed-refs", MaxMetadataBytes, true);
                    var id = packed is null ? null : FindPackedHead(packed, reference);
                    if (id is null)
                    {
                        limitations.Add("Current branch has no loose or packed reference; comparing the index to an empty tree (unborn branch).");
                        return new(StringComparer.Ordinal);
                    }
                    head = id;
                }
                else head = Utf8.GetString(refBytes).TrimEnd('\r', '\n');
            }
            ValidateId(head);
            var commit = await ObjectAsync(head.ToLowerInvariant(), "commit");
            var newline = Array.IndexOf(commit, (byte)'\n');
            if (newline != 45 || !commit.AsSpan(0, 5).SequenceEqual("tree "u8))
                throw Unsupported("Invalid commit tree header.");
            var tree = Encoding.ASCII.GetString(commit, 5, 40);
            ValidateId(tree);
            var result = new Dictionary<string, Entry>(StringComparer.Ordinal);
            await TreeAsync(tree, "", result, 0);
            return result;
        }

        private string? FindPackedHead(ReadOnlySpan<byte> data, string reference)
        {
            if (data.IsEmpty) throw Unsupported("Empty packed references file.");
            var header = "# pack-refs with:"u8;
            if (data.StartsWith(header))
            {
                int end = data.IndexOf((byte)'\n');
                if (end is < 0 or > 4096) throw Unsupported("Invalid packed reference header.");
                foreach (var trait in Utf8.GetString(data[header.Length..end]).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (trait is not ("peeled" or "fully-peeled" or "sorted"))
                        throw Unsupported("Unsupported packed reference header.");
                data = data[(end + 1)..];
            }
            string? head = null;
            ReadOnlySpan<byte> previous = default;
            bool canPeel = false;
            int count = 0;
            while (!data.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int newline = data.IndexOf((byte)'\n');
                if (newline is < 1 or > MaxPathBytes + 41) throw Unsupported("Malformed or truncated packed reference.");
                var line = data[..newline];
                data = data[(newline + 1)..];
                if (line[0] == '^')
                {
                    if (!canPeel) throw Unsupported("Unexpected peeled reference.");
                    ValidateId(Encoding.ASCII.GetString(line[1..]));
                    canPeel = false;
                    continue;
                }
                if (++count > MaxPaths || line.Length <= 41 || line[40] != ' ')
                    throw Unsupported("Invalid or excessive packed references.");
                var id = Encoding.ASCII.GetString(line[..40]);
                ValidateId(id);
                var name = line[41..];
                if (name.SequenceCompareTo(previous) <= 0) throw Unsupported("Duplicate or unsorted packed references.");
                previous = name;
                var path = Utf8.GetString(name);
                ValidateReference(path);
                canPeel = path.StartsWith("refs/tags/", StringComparison.Ordinal);
                // Scan through EOF even after a match so corruption cannot hide a second definition.
                if (path == reference) head = id;
            }
            return head;
        }

        private static void ValidateReference(string reference)
        {
            ValidatePath(reference);
            if (!reference.StartsWith("refs/", StringComparison.Ordinal) || reference.Contains("..", StringComparison.Ordinal) ||
                reference.Contains("@{", StringComparison.Ordinal) || reference.Any(c => c is ' ' or '~' or '^' or '[' or '\x7f') ||
                reference.Split('/').Any(p => p.StartsWith('.') || p.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)))
                throw Unsupported("Invalid Git reference name.");
        }

        private async Task TreeAsync(string id, string prefix, Dictionary<string, Entry> entries, int depth)
        {
            if (depth > 64) throw Unsupported("Tree depth exceeds limit.");
            var tree = await ObjectAsync(id, "tree");
            int offset = 0;
            while (offset < tree.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var space = Array.IndexOf(tree, (byte)' ', offset, Math.Min(tree.Length - offset, 8));
                if (space < 0) throw Unsupported("Invalid tree mode.");
                var mode = Encoding.ASCII.GetString(tree, offset, space - offset);
                var nul = Array.IndexOf(tree, (byte)0, space + 1, Math.Min(tree.Length - space - 1, 4097));
                if (nul < 0 || tree.Length - nul - 1 < 20) throw Unsupported("Invalid tree entry.");
                var name = Utf8.GetString(tree, space + 1, nul - space - 1);
                if (name.Contains('/')) throw Unsupported("Invalid tree filename.");
                var path = prefix + name;
                ValidatePath(path);
                var objectId = Convert.ToHexString(tree.AsSpan(nul + 1, 20)).ToLowerInvariant();
                offset = nul + 21;
                if (mode == "40000") await TreeAsync(objectId, path + "/", entries, depth + 1);
                else
                {
                    int bits = mode switch { "100644" => 0x81a4, "100755" => 0x81ed, _ => 0 };
                    if (bits == 0) throw Unsupported("Non-regular tree entries are unsupported.");
                    if (entries.Count >= MaxPaths || !entries.TryAdd(path, new(objectId, bits)))
                        throw Unsupported("Too many or duplicate tree paths.");
                }
            }
        }

        private async Task<byte[]> ObjectAsync(string id, string kind)
        {
            ValidateId(id);
            if (++objectCount > MaxPaths) throw Unsupported("Object count exceeds limit.");
            var compressed = await ReadAsync(".git/objects/" + id[..2] + "/" + id[2..], MaxMetadataBytes)
                ?? throw Unsupported("Required loose HEAD/commit/tree object is missing (packed objects are unsupported).");
            objectBudget -= compressed.Length;
            if (objectBudget < 0) throw Unsupported("Compressed object read limit exceeded.");
            using var input = new MemoryStream(compressed, false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await zlib.ReadAsync(buffer, cancellationToken)) > 0)
            {
                objectBudget -= count;
                if (objectBudget < 0 || output.Length + count > MaxMetadataBytes)
                    throw Unsupported("Inflated object read limit exceeded.");
                output.Write(buffer, 0, count);
            }
            var bytes = output.ToArray();
            if (!Convert.ToHexString(SHA1.HashData(bytes)).Equals(id, StringComparison.OrdinalIgnoreCase))
                throw Unsupported("Loose object checksum mismatch.");
            var nul = Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 64));
            if (nul < 0) throw Unsupported("Invalid object header.");
            var header = Encoding.ASCII.GetString(bytes, 0, nul);
            var expected = kind + " " + (bytes.Length - nul - 1).ToString(CultureInfo.InvariantCulture);
            if (header != expected) throw Unsupported("Object type or size mismatch.");
            return bytes[(nul + 1)..];
        }

        private async Task<string?> WorkspaceBlobAsync(string path, FileState snapshot)
        {
            if (snapshot.Length < 0 || snapshot.Length > 64L * 1024 * 1024 || snapshot.Length > workspaceBudget)
                return null;
            workspaceBudget -= snapshot.Length;
            try
            {
                var fullPath = SafePath(path);
                var before = new FileInfo(fullPath);
                var length = before.Length;
                var modified = before.LastWriteTimeUtc;
                if (length != snapshot.Length) return null;
                await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var blob = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                blob.AppendData(Encoding.ASCII.GetBytes("blob " + length.ToString(CultureInfo.InvariantCulture) + "\0"));
                var buffer = new byte[8192];
                long read = 0;
                int count;
                while ((count = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    if ((read += count) > length) return null;
                    blob.AppendData(buffer, 0, count);
                    sha256.AppendData(buffer, 0, count);
                }
                var after = new FileInfo(SafePath(path));
                if (read != length || after.Length != length || after.LastWriteTimeUtc != modified ||
                    !Convert.ToHexString(sha256.GetHashAndReset()).Equals(snapshot.Hash, StringComparison.OrdinalIgnoreCase))
                    return null;
                return Convert.ToHexString(blob.GetHashAndReset()).ToLowerInvariant();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        private bool WorktreeModeMatches(string path, int mode, Dictionary<string, string> config)
        {
            if (config.GetValueOrDefault("core.filemode") == "false") return true;
            if (OperatingSystem.IsWindows()) return false;
            var executable = (File.GetUnixFileMode(SafePath(path)) & UnixFileMode.UserExecute) != 0;
            return executable == (mode == 0x81ed);
        }

        private static void ValidateId(string id)
        {
            if (id.Length != 40 || id.All(c => c == '0') || id.Any(c => !char.IsAsciiHexDigit(c)))
                throw Unsupported("Only SHA-1 object identifiers are supported.");
        }

        private static void ValidatePath(string path)
        {
            if (path.Length is 0 or > 4096 || path.Contains('\\') || path.Any(c => c < 32 || "<>:\"|?*".Contains(c)))
                throw Unsupported("Unsupported repository path.");
            foreach (var part in path.Split('/'))
            {
                var stem = part.Split('.')[0].ToUpperInvariant();
                if (part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                    stem is "CON" or "PRN" or "AUX" or "NUL" ||
                    stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                        stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '0' and <= '9')
                    throw Unsupported("Unsafe or platform-ambiguous repository path.");
            }
        }
    }
}
