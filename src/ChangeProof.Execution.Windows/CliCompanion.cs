using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChangeProof.Core;
using Microsoft.Win32.SafeHandles;

namespace ChangeProof.Execution.Windows;

public sealed record CliCompanionIdentity(bool IsUnpackaged, bool IsElevated, string? PackageFamilyName);

/// <summary>Explicit provisioning and build-bound acquisition of the independently distributed CLI.</summary>
public static class CliCompanion
{
    internal const string ManifestName = "ChangeProof.Companion.json";
    private const int MaximumManifestBytes = 1_048_576;
    private const int MaximumFiles = 4096;
    private const string ExecutableName = "changeproof.exe";

    public static CliCompanionIdentity ReadIdentity()
    {
        RequireWindows();
        using var process = Process.GetCurrentProcess();
        if (!OpenProcessToken(process.Handle, 0x0008 /* TOKEN_QUERY */, out var token))
            throw NativeFailure("OpenProcessToken");
        using (token)
        {
            if (!GetTokenInformation(token, 20 /* TokenElevation */, out var elevated, sizeof(int), out var length))
                throw NativeFailure("GetTokenInformation(TokenElevation)");
            if (length != sizeof(int))
                throw Refused("The native token elevation result has an unexpected length.");
            var unpackaged = TrustedModelPeer.IsUnpackagedProcess();
            return new(unpackaged, elevated != 0, unpackaged ? null : TrustedModelPeer.ReadCurrentPackageFamily());
        }
    }

    /// <summary>
    /// Called only by the explicit CLI install command, with its own distribution directory.
    /// Never called during session execution; existing, differing installs are never overwritten.
    /// </summary>
    public static string InstallMachineFromDistribution(string sourceDirectory)
    {
        var identity = ReadIdentity();
        if (!identity.IsUnpackaged || !identity.IsElevated)
            throw Refused("Machine companion installation requires an explicitly elevated, unpackaged CLI. " +
                "ChangeProof never requests elevation; provision only in an approved test environment.");
        using var source = new Pins();
        var sourceRoot = source.PinDirectoryTree(sourceDirectory);
        var manifestBytes = ReadManifest(source.PinFile(Path.Combine(sourceRoot, ManifestName)));
        var manifest = ParseManifest(manifestBytes);
        ValidateSelfContainedPayload(manifest);
        source.ValidatePayload(sourceRoot, manifest, manifestBytes);

        using var destination = new Pins();
        var destinationRoot = GetInstallationRoot(manifest.BuildId);
        destination.PinExistingAncestors(destinationRoot);
        if (Directory.Exists(destinationRoot) || File.Exists(destinationRoot))
        {
            destination.ValidatePayload(destinationRoot, manifest, manifestBytes, requireProtection: true);
            return Path.Combine(destinationRoot, ExecutableName);
        }

        // This is a one-time machine installation, not runtime extraction. An incomplete
        // installation is deliberately left in place on failure and will not be overwritten.
        destination.CreateDirectories(destinationRoot, requireProtection: true);
        foreach (var entry in manifest.Files)
        {
            var target = PayloadPath(destinationRoot, entry.Path);
            destination.CreateDirectories(Path.GetDirectoryName(target)!, requireProtection: true);
            var input = source.PinFile(PayloadPath(sourceRoot, entry.Path));
            input.Position = 0;
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            destination.PinFile(target);
            ProtectedInstallation.VerifyFile(target);
        }
        using (var output = new FileStream(Path.Combine(destinationRoot, ManifestName),
                   FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(manifestBytes);
            output.Flush(flushToDisk: true);
        }
        destination.ValidatePayload(destinationRoot, manifest, manifestBytes, requireProtection: true);
        return Path.Combine(destinationRoot, ExecutableName);
    }

    internal static PinnedCompanion Acquire(LaunchRequest request)
    {
        RequireWindows();
        var pins = new Pins();
        try
        {
            // This trust anchor is fixed application content, never the companion's claim
            // about itself, an environment variable, a command-line option, or a request field.
            var desktopRoot = pins.PinDirectoryTree(AppContext.BaseDirectory);
            pins.ValidateProtectedAncestors(desktopRoot);
            ProtectedInstallation.Verify(desktopRoot);
            var manifestPath = Path.Combine(desktopRoot, ManifestName);
            var bytes = ReadManifest(pins.PinFile(manifestPath));
            ProtectedInstallation.VerifyFile(manifestPath);
            var manifest = ParseManifest(bytes);
            ValidateSelfContainedPayload(manifest);
            var root = GetInstallationRoot(manifest.BuildId);
            pins.ValidateGrantOverlap(request, desktopRoot, root);
            pins.ValidatePayload(root, manifest, bytes, requireProtection: true);
            return new PinnedCompanion(pins, root);
        }
        catch
        {
            pins.Dispose();
            throw;
        }
    }

    internal sealed class PinnedCompanion(Pins pins, string installationDirectory) : IDisposable
    {
        internal string InstallationDirectory { get; } = installationDirectory;
        internal string ExecutablePath => Path.Combine(InstallationDirectory, ExecutableName);
        public void Dispose() => pins.Dispose();
    }

    private static string GetInstallationRoot(string buildId)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw Refused("The machine companion candidate requires a Windows x64 process.");
        var id = new Guid("6D809377-6AF0-444B-8957-A3773F02200E"); // FOLDERID_ProgramFilesX64
        var result = SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var value);
        try
        {
            Marshal.ThrowExceptionForHR(result);
            var programFiles = Marshal.PtrToStringUni(value)
                ?? throw Refused("The native ProgramFilesX64 known-folder path was empty.");
            return NormalizePath(Path.Combine(programFiles, "ChangeProof", "Companion", buildId));
        }
        finally { Marshal.FreeCoTaskMem(value); }
    }

    private static byte[] ReadManifest(FileStream stream)
    {
        if (stream.Length is <= 0 or > MaximumManifestBytes)
            throw Refused($"Companion manifest must be between 1 and {MaximumManifestBytes} bytes.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.Position = 0;
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal sealed record Entry(string Path, long Length, string Sha256);
    internal sealed record Manifest(string BuildId, List<Entry> Files);

    private static void ValidateSelfContainedPayload(Manifest manifest)
    {
        foreach (var required in new[]
                 { "changeproof.runtimeconfig.json", "coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "System.Private.CoreLib.dll" })
            if (!manifest.Files.Any(entry => entry.Path == required))
                throw Refused("A machine companion must be a complete self-contained Windows x64 CLI publish: missing " + required);
    }

    private static Manifest ParseManifest(byte[] bytes)
    {
        try
        {
            // Invalid UTF-8, BOM, duplicate/unknown fields, comments, trailing commas,
            // wrong casing/types and noncanonical hashes are all rejected.
            _ = new UTF8Encoding(false, true).GetString(bytes);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            RequireFields(root, "schemaVersion", "buildId", "executable", "files");
            if (root.GetProperty("schemaVersion").GetRawText() != "1" ||
                root.GetProperty("executable").GetString() != ExecutableName)
                throw Refused("Unsupported companion manifest schema or executable.");
            var buildId = root.GetProperty("buildId").GetString();
            if (!IsHex(buildId, uppercase: false))
                throw Refused("Companion buildId must be 64 lowercase hexadecimal characters.");
            var files = root.GetProperty("files");
            if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() is < 1 or > MaximumFiles)
                throw Refused($"Companion manifest must contain between 1 and {MaximumFiles} files.");
            var entries = new List<Entry>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? previous = null;
            using var buildHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in files.EnumerateArray())
            {
                RequireFields(file, "path", "length", "sha256");
                var path = file.GetProperty("path").GetString() ?? "";
                ValidateRelativePath(path);
                if (path.Equals(ManifestName, StringComparison.OrdinalIgnoreCase) || !names.Add(path) ||
                    (previous is not null && StringComparer.Ordinal.Compare(previous, path) >= 0))
                    throw Refused("Companion paths must be ordinal-sorted, case-insensitively unique payload names.");
                var lengthElement = file.GetProperty("length");
                if (!lengthElement.TryGetInt64(out var length) || length < 0 ||
                    lengthElement.GetRawText() != length.ToString(CultureInfo.InvariantCulture))
                    throw Refused("Companion file length must be a canonical nonnegative Int64.");
                var hash = file.GetProperty("sha256").GetString();
                if (!IsHex(hash, uppercase: true))
                    throw Refused("Companion sha256 must be 64 uppercase hexadecimal characters.");
                entries.Add(new(path, length, hash!));
                buildHash.AppendData(Encoding.UTF8.GetBytes(path + '\0' +
                    length.ToString(CultureInfo.InvariantCulture) + '\0' + hash + '\n'));
                previous = path;
            }
            foreach (var entry in entries)
            {
                var parent = entry.Path;
                while (parent.LastIndexOf('/') is var slash && slash >= 0)
                {
                    parent = parent[..slash];
                    if (names.Contains(parent) || parent.Equals(ManifestName, StringComparison.OrdinalIgnoreCase))
                        throw Refused("A companion payload file is also declared as a directory.");
                }
            }
            if (!names.Contains(ExecutableName) || !entries.Any(e => e.Path == ExecutableName) ||
                Convert.ToHexStringLower(buildHash.GetHashAndReset()) != buildId)
                throw Refused("The companion manifest buildId or executable entry does not match its canonical payload.");
            return new(buildId!, entries);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or
                                      FormatException or DecoderFallbackException or KeyNotFoundException)
        {
            throw new ExecutionRefusedException("Invalid companion manifest: " + error.Message, error);
        }
    }

    private static void RequireFields(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Refused("Companion manifest objects must be JSON objects.");
        var remaining = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
            if (!remaining.Remove(field.Name))
                throw Refused("Duplicate or unknown companion manifest field: " + field.Name);
        if (remaining.Count != 0) throw Refused("Missing companion manifest fields.");
    }

    private static bool IsHex(string? value, bool uppercase) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' ||
            (uppercase ? c is >= 'A' and <= 'F' : c is >= 'a' and <= 'f'));

    private static void ValidateRelativePath(string path)
    {
        if (path.Length is 0 or > 1024 || path.Contains('\\'))
            throw Refused("Companion payload paths must be bounded portable relative paths.");
        foreach (var segment in path.Split('/')) ValidateSegment(segment);
    }

    private static void ValidateSegment(string segment)
    {
        if (segment.Length is 0 or > 255 || segment is "." or ".." ||
            segment.EndsWith('.') || segment.EndsWith(' ') ||
            segment.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)))
            throw Refused("Unsafe Windows path component: " + segment);
        var stem = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                  stem.StartsWith("LPT", StringComparison.Ordinal)) &&
             "123456789\u00B9\u00B2\u00B3".Contains(stem[3])))
            throw Refused("Reserved Windows device path component: " + segment);
    }

    private static string NormalizePath(string path)
    {
        RequireWindows();
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' || path[2] != '\\' ||
            !char.IsAsciiLetter(path[0]) || path.Contains('/'))
            throw Refused("Companion boundary paths must be absolute local DOS paths.");
        foreach (var segment in path[3..].TrimEnd('\\').Split('\\', StringSplitOptions.None))
            if (segment.Length != 0 || path.Length > 3) ValidateSegment(segment);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var drive = new DriveInfo(Path.GetPathRoot(full)!);
        if (drive.DriveType != DriveType.Fixed)
            throw Refused("Companion boundary paths must be on a fixed local drive.");
        return full;
    }

    private static string PayloadPath(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', '\\'));

    internal sealed class Pins : IDisposable
    {
        private readonly Dictionary<string, SafeFileHandle> directories = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FileStream> files = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<IDisposable> retained = [];

        internal string PinDirectoryTree(string path)
        {
            path = NormalizePath(path);
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
            if (parent is not null) PinDirectoryTree(parent);
            if (!directories.ContainsKey(path))
            {
                var handle = OpenPinned(path, directory: true);
                directories.Add(path, handle);
                retained.Add(handle);
            }
            return path;
        }

        internal void PinExistingAncestors(string path)
        {
            path = NormalizePath(path);
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) == 0)
                    throw Refused("Expected a companion installation directory: " + path);
                PinDirectoryTree(path);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                var parent = Path.GetDirectoryName(path)
                    ?? throw Refused("No existing local ancestor for companion installation.");
                PinExistingAncestors(parent);
            }
        }

        internal void CreateDirectories(string path, bool requireProtection = false)
        {
            path = NormalizePath(path);
            if (directories.ContainsKey(path))
            {
                if (requireProtection) ProtectedInstallation.Verify(path);
                return;
            }
            var parent = Path.GetDirectoryName(path);
            // Existing ancestors are pinned against replacement; only the selected
            // Program Files subtree is created and required to reject non-admin writers.
            if (parent is not null && !Directory.Exists(parent))
                CreateDirectories(parent, requireProtection);
            Directory.CreateDirectory(path);
            PinDirectoryTree(path);
            if (requireProtection) ProtectedInstallation.Verify(path);
        }

        internal FileStream PinFile(string path, bool allowWrites = false)
        {
            path = NormalizePath(path);
            PinDirectoryTree(Path.GetDirectoryName(path)!);
            if (files.TryGetValue(path, out var existing)) return existing;
            var handle = OpenPinned(path, directory: false, share: allowWrites ? 3u : 1u);
            try
            {
                var stream = new FileStream(handle, FileAccess.Read);
                files.Add(path, stream);
                retained.Add(stream);
                return stream;
            }
            catch { handle.Dispose(); throw; }
        }

        internal static void RequireSingleLink(FileStream stream)
        {
            if (!GetFileInformationByHandle(stream.SafeFileHandle, out var information))
                throw NativeFailure("GetFileInformationByHandle(single-link file)");
            if (information.NumberOfLinks != 1)
                throw Refused("The selected file must have exactly one hard link.");
        }

        internal void ValidatePayload(string root, Manifest manifest, byte[] trustedManifest, bool requireProtection = false)
        {
            root = PinDirectoryTree(root);
            if (requireProtection)
            {
                ValidateProtectedAncestors(root);
                ProtectedInstallation.Verify(root);
            }
            var manifestPath = Path.Combine(root, ManifestName);
            if (!ReadManifest(PinFile(manifestPath)).AsSpan().SequenceEqual(trustedManifest))
                throw Refused("The installed companion manifest differs from the trusted build manifest.");
            if (requireProtection) ProtectedInstallation.VerifyFile(manifestPath);
            var expectedFiles = new HashSet<string>(StringComparer.Ordinal) { ManifestName };
            var expectedDirectories = new HashSet<string>(StringComparer.Ordinal) { "" };
            foreach (var entry in manifest.Files)
            {
                expectedFiles.Add(entry.Path);
                var relative = entry.Path;
                while (relative.LastIndexOf('/') is var slash && slash >= 0)
                {
                    relative = relative[..slash];
                    expectedDirectories.Add(relative);
                }
                var path = PayloadPath(root, entry.Path);
                var stream = PinFile(path);
                if (requireProtection) ProtectedInstallation.VerifyFile(path);
                stream.Position = 0;
                if (stream.Length != entry.Length || Convert.ToHexString(SHA256.HashData(stream)) != entry.Sha256)
                    throw Refused("Companion payload length or SHA256 mismatch: " + entry.Path);
                if (entry.Path == "changeproof.runtimeconfig.json")
                    CliCompanion.ValidateRuntimeConfiguration(stream);
            }
            var pending = new Stack<string>();
            pending.Push(root);
            var count = 0;
            while (pending.TryPop(out var directory))
            {
                PinDirectoryTree(directory);
                if (requireProtection) ProtectedInstallation.Verify(directory);
                foreach (var item in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++count > MaximumFiles * 1025)
                        throw Refused("Companion installation enumeration exceeded its bound.");
                    var relative = Path.GetRelativePath(root, item).Replace('\\', '/');
                    var attributes = File.GetAttributes(item);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw Refused("Companion payload contains a reparse point: " + relative);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!expectedDirectories.Contains(relative))
                            throw Refused("Unexpected companion payload directory: " + relative);
                        PinDirectoryTree(item);
                        pending.Push(item);
                    }
                    else if (!expectedFiles.Contains(relative))
                        throw Refused("Unexpected companion payload file: " + relative);
                }
            }
        }

        internal void ValidateProtectedAncestors(string path)
        {
            var ancestor = Path.GetDirectoryName(NormalizePath(path));
            while (ancestor is not null)
            {
                PinDirectoryTree(ancestor);
                ProtectedInstallation.VerifyAncestor(ancestor);
                ancestor = Path.GetDirectoryName(ancestor);
            }
        }

        internal void ValidateGrantOverlap(LaunchRequest request, params string[] installations)
        {
            foreach (var grant in request.Policy.WritablePaths.Append(request.WorkingDirectory))
            {
                var path = NormalizePath(grant);
                foreach (var installation in installations)
                {
                    var boundary = NormalizePath(installation);
                    if (ContainsPath(path, boundary) || ContainsPath(boundary, path))
                        throw Refused("Writable workload grants must not overlap the companion or trusted desktop installation: " + path);
                }
                // Retain every existing directory ancestor of grants too, so a validated
                // grant cannot subsequently be exchanged for a junction to protected files.
                var existing = path;
                while (true)
                {
                    try
                    {
                        var attributes = File.GetAttributes(existing);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            throw Refused("Writable grants must not traverse reparse points: " + existing);
                        if ((attributes & FileAttributes.Directory) != 0) PinDirectoryTree(existing);
                        else
                        {
                            using var handle = OpenPinned(existing, directory: false);
                            PinDirectoryTree(Path.GetDirectoryName(existing)!);
                        }
                        break;
                    }
                    catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                    {
                        existing = Path.GetDirectoryName(existing)
                            ?? throw Refused("Writable grant has no existing local ancestor.");
                    }
                }
            }
        }

        private static bool ContainsPath(string ancestor, string descendant) =>
            ancestor.Equals(descendant, StringComparison.OrdinalIgnoreCase) ||
            descendant.StartsWith(Path.TrimEndingDirectorySeparator(ancestor) + '\\', StringComparison.OrdinalIgnoreCase);

        public void Dispose()
        {
            for (var index = retained.Count - 1; index >= 0; index--) retained[index].Dispose();
            retained.Clear();
        }
    }

    internal static void ValidateRuntimeConfiguration(Stream stream)
    {
        if (stream.Length > MaximumManifestBytes)
            throw Refused("The companion runtime configuration exceeds its bound.");
        stream.Position = 0;
        try
        {
            using var document = JsonDocument.Parse(stream);
            RequireFields(document.RootElement, "runtimeOptions");
            var options = document.RootElement.GetProperty("runtimeOptions");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in options.EnumerateObject())
                if (!seen.Add(property.Name) ||
                    property.Name is not ("tfm" or "includedFrameworks" or "configProperties"))
                    throw Refused("Unexpected or duplicate companion runtime option: " + property.Name);
            if (!options.TryGetProperty("includedFrameworks", out var included) ||
                included.ValueKind != JsonValueKind.Array ||
                !included.EnumerateArray().Any(item => item.GetProperty("name").GetString() == "Microsoft.NETCore.App"))
                throw Refused("The companion must use its pinned self-contained runtime without external probing paths.");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new ExecutionRefusedException("Invalid companion runtime configuration.", error);
        }
    }

    private static SafeFileHandle OpenPinned(string path, bool directory, uint share = 1)
    {
        // OPEN_REPARSE_POINT opens the link itself, not its target. BACKUP_SEMANTICS
        // permits directory handles; it does not enable privileges or change identity.
        var handle = CreateFileW(path, 0x80000000 /* GENERIC_READ */, share,
            IntPtr.Zero, 3 /* OPEN_EXISTING */, 0x00200000 | 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = NativeFailure("CreateFileW(pin " + path + ")");
            handle.Dispose();
            throw error;
        }
        try
        {
            if (!GetFileInformationByHandle(handle, out var information))
                throw NativeFailure("GetFileInformationByHandle(" + path + ")");
            if ((information.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                ((information.Attributes & (uint)FileAttributes.Directory) != 0) != directory)
                throw Refused("Reparse point or unexpected file type at pinned path: " + path);
            var final = new StringBuilder(32768);
            var length = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
            if (length == 0) throw NativeFailure("GetFinalPathNameByHandleW(" + path + ")");
            if (length >= final.Capacity || !NormalizePath(final.ToString()).Equals(path, StringComparison.OrdinalIgnoreCase))
                throw Refused("The final opened path differs from the expected installation/grant path: " + path);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static ExecutionRefusedException NativeFailure(string operation)
    {
        var error = new Win32Exception(Marshal.GetLastWin32Error());
        return new ExecutionRefusedException($"{operation} failed ({error.NativeErrorCode}): {error.Message}", error);
    }

    private static ExecutionRefusedException Refused(string message) => new(message);
    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) throw Refused("CLI companion provisioning and pinning require Windows.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        internal uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        out int information, int informationLength, out int returnLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);
}
