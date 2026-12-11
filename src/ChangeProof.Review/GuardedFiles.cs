using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace ChangeProof.Review;

internal sealed record FileIdentity(uint Volume, ulong Index, ulong Created);
internal sealed record FileStamp(FileIdentity Identity, long Written, long Changed, uint Attributes, int Length, string Hash);
internal sealed record FileImage(FileStamp Stamp, byte[] Bytes);

internal static class WorkspacePaths
{
    internal static string Root(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var path = value.Replace('/', '\\').TrimEnd('\\');
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new ArgumentException("Choose a local absolute directory below a drive root; device, UNC and relative paths are refused.");
        foreach (var component in path[3..].Split('\\')) Check(component);
        var drive = new DriveInfo(path[..3]);
        if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Guarded writes require a fixed local NTFS volume.");
        return path;
    }

    internal static string Relative(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var path = value.Replace('\\', '/');
        if (path.Length > 4096) throw new ArgumentException("Workspace-relative path too long.");
        foreach (var part in path.Split('/')) Check(part);
        return path;
    }

    private static void Check(string part)
    {
        if (part.Length is 0 or > 255 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
            part.IndexOfAny([':', '*', '?', '"', '<', '>', '|', '~']) >= 0 ||
            part.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            throw new ArgumentException("Ambiguous, device, traversal, or non-literal path component refused.");
        var name = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (name is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
            (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal))
             && "0123456789\u00b9\u00b2\u00b3".Contains(name[3])) ||
            part.ToUpperInvariant() is ".GIT" or ".HG" or ".SVN" or ".CHANGEPROOF")
            throw new ArgumentException("Reserved device or workspace metadata path refused.");
    }
}

// Each lookup after the drive root is a single, no-reparse NT lookup relative to an open
// directory handle. A string prefix check followed by a path-based File.WriteAllBytes is not a guard.
internal sealed class PinnedFile : IDisposable
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    private readonly List<SafeFileHandle> directories = [];
    internal List<FileIdentity> Parents { get; } = [];
    private readonly string fullName;

    internal PinnedFile(string root, string relative)
    {
        fullName = root + "\\" + relative.Replace('/', '\\');
        try
        {
            var current = fullName[..3];
            var dir = NativeFile.Drive(current);
            Pin(dir, current);
            var parts = fullName[3..].Split('\\');
            foreach (var part in parts[..^1])
            {
                current = Path.Combine(current, part);
                dir = NativeFile.Relative(dir, part, NativeFile.DirectoryAccess, 3, directory: true)
                    ?? throw new IOException("A parent directory is missing; implicit directory creation is refused.");
                Pin(dir, current);
            }
        }
        catch { Dispose(); throw; }
    }

    private void Pin(SafeFileHandle dir, string expectedName)
    {
        directories.Add(dir);
        NativeFile.CheckName(dir, expectedName);
        var info = NativeFile.Info(dir);
        if (((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
            NativeFile.CaseSensitive(dir)) throw new IOException("Linked or case-sensitive directory refused.");
        Parents.Add(info.Identity);
    }

    internal SafeFileHandle? Open(bool write = false, bool create = false, bool mayDelete = false)
    {
        var access = NativeFile.Read | (write ? NativeFile.Write : 0) | (mayDelete ? NativeFile.Delete : 0);
        var file = NativeFile.Relative(directories[^1], Path.GetFileName(fullName), access, write || mayDelete ? 0u : 1u, create: create);
        if (file is null) return null;
        try { NativeFile.CheckName(file, fullName); return file; }
        catch
        {
            try { if (create) NativeFile.MarkForDeletion(file); }
            finally { file.Dispose(); }
            throw;
        }
    }

    internal FileImage? Read()
    {
        using var handle = Open();
        return handle is null ? null : Read(handle);
    }

    internal static FileImage Read(SafeFileHandle handle)
    {
        var info = NativeFile.Info(handle);
        const FileAttributes allowed = FileAttributes.Normal | FileAttributes.Archive | FileAttributes.NotContentIndexed;
        if (info.Links != 1 || ((FileAttributes)info.Attributes & ~allowed) != 0)
            throw new IOException("Not an ordinary, single-link, writable file.");
        NativeFile.RequireUnnamedStream(handle);
        var basic = NativeFile.Basic(handle);
        var length = RandomAccess.GetLength(handle);
        if (length is < 0 or > MaxBytes) throw new IOException("File exceeds the 4 MiB guarded-write limit.");
        var bytes = new byte[(int)length];
        int pos = 0;
        while (pos < bytes.Length)
        {
            int n = RandomAccess.Read(handle, bytes.AsSpan(pos), pos);
            if (n == 0) throw new IOException("File length changed during read.");
            pos += n;
        }
        return new(new(info.Identity, basic.Written, basic.Changed, basic.Attributes, bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes))), bytes);
    }

    internal static void Write(SafeFileHandle handle, byte[] bytes)
    {
        RandomAccess.Write(handle, bytes, 0);
        RandomAccess.SetLength(handle, bytes.Length);
        RandomAccess.FlushToDisk(handle);
    }

    public void Dispose()
    {
        for (int i = directories.Count - 1; i >= 0; i--) directories[i].Dispose();
    }
}

internal static unsafe class NativeFile
{
    internal const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x10000;
    internal const uint DirectoryAccess = 0x80 | 0x20; // FILE_READ_ATTRIBUTES | FILE_TRAVERSE
    private const uint Synchronize = 0x100000, OpenReparsePoint = 0x200000;

    [StructLayout(LayoutKind.Sequential)] private struct UnicodeName { public ushort Size, Capacity; public char* Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes
    { public uint Size; public nint Parent; public UnicodeName* Name; public uint Flags; public nint Security, Quality; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { public nint Status; public nuint Information; }
    [StructLayout(LayoutKind.Sequential)] internal struct ByHandleInfo
    {
        public uint Attributes, CreatedLo, CreatedHi, AccessLo, AccessHi, WrittenLo, WrittenHi, Volume, SizeHi, SizeLo, Links, IndexHi, IndexLo;
        internal readonly FileIdentity Identity => (IndexHi | IndexLo) != 0
            ? new(Volume, (ulong)IndexHi << 32 | IndexLo, (ulong)CreatedHi << 32 | CreatedLo)
            : throw new IOException("No stable NTFS file identity available.");
    }
    [StructLayout(LayoutKind.Sequential)] internal struct BasicInfo { public long Created, Accessed, Written, Changed; public uint Attributes; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, char* buffer, uint size, uint flags);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attrs, out IoStatus status,
        nint allocationSize, uint fileAttrs, uint share, uint disposition, uint options, nint ea, uint eaLength);
    [DllImport("ntdll.dll", ExactSpelling = true)] private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleInfo info);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, void* dest, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, void* value, uint size);

    internal static SafeFileHandle Drive(string root)
    {
        var h = CreateFileW(@"\\?\" + root, DirectoryAccess, 3, 0, 3, 0x02000000 | OpenReparsePoint, 0);
        if (!h.IsInvalid) return h;
        var error = Marshal.GetLastPInvokeError();
        h.Dispose();
        throw Error(error);
    }

    internal static SafeFileHandle? Relative(SafeFileHandle parent, string part, uint access, uint share, bool directory = false, bool create = false)
    {
        fixed (char* chars = part)
        {
            var size = checked((ushort)(part.Length * 2));
            var name = new UnicodeName { Size = size, Capacity = size, Buffer = chars };
            var attrs = new ObjectAttributes { Size = (uint)sizeof(ObjectAttributes), Parent = parent.DangerousGetHandle(), Name = &name,
                Flags = 0x40 | 0x1000 }; // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
            var status = NtCreateFile(out var file, access | Synchronize, ref attrs, out _, 0, 0x80, share,
                create ? 2u : 1u, OpenReparsePoint | 0x20 | (directory ? 1u : 0x40u), 0, 0);
            GC.KeepAlive(parent);
            if (status >= 0) return file;
            file?.Dispose();
            int error = checked((int)RtlNtStatusToDosError(status));
            if (error == 2 && !create) return null;
            throw Error(error);
        }
    }

    internal static void CheckName(SafeFileHandle h, string path)
    {
        var buffer = new char[path.Length + 8];
        fixed (char* p = buffer)
        {
            uint n = GetFinalPathNameByHandleW(h, p, (uint)buffer.Length, 0);
            if (n == 0) throw Error(Marshal.GetLastPInvokeError());
            if (n >= buffer.Length || !new string(p, 0, (int)n).Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Noncanonical, aliased, or redirected file path refused.");
        }
    }

    internal static ByHandleInfo Info(SafeFileHandle h) =>
        GetFileInformationByHandle(h, out var i) ? i : throw Error(Marshal.GetLastPInvokeError());
    internal static BasicInfo Basic(SafeFileHandle h)
    {
        BasicInfo info;
        if (!GetFileInformationByHandleEx(h, 0, &info, (uint)sizeof(BasicInfo))) throw Error(Marshal.GetLastPInvokeError());
        return info;
    }

    internal static bool CaseSensitive(SafeFileHandle h)
    {
        uint flags;
        if (!GetFileInformationByHandleEx(h, 23, &flags, sizeof(uint))) throw Error(Marshal.GetLastPInvokeError());
        return flags != 0;
    }

    internal static void RequireUnnamedStream(SafeFileHandle h)
    {
        byte* entry = stackalloc byte[512];
        if (!GetFileInformationByHandleEx(h, 7, entry, 512)) throw Error(Marshal.GetLastPInvokeError());
        // FILE_STREAM_INFO: next offset, UTF-16 name byte length, size, allocation, then name.
        if (*(uint*)entry != 0 || *(uint*)(entry + 4) != 14 || new string((char*)(entry + 24), 0, 7) != "::$DATA")
            throw new IOException("Alternate or ambiguous data streams refused.");
    }

    internal static void MarkForDeletion(SafeFileHandle h)
    {
        byte delete = 1;
        if (!SetFileInformationByHandle(h, 4, &delete, 1)) throw Error(Marshal.GetLastPInvokeError());
    }

    private static IOException Error(int code) => new($"Windows file guard refused the operation ({code}: {new Win32Exception(code).Message}).");
}
