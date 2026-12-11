using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using ChangeProof.Core;

namespace ChangeProof.Execution.Windows;

/// <summary>Checks ACL policy only; callers must first pin and validate every path and object.</summary>
internal static class ProtectedInstallation
{
    private const string Administrators = "S-1-5-32-544";
    private const string SystemAccount = "S-1-5-18";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    internal static void Verify(string directory) => VerifyPath(directory, isDirectory: true);

    internal static void VerifyFile(string path) => VerifyPath(path, isDirectory: false);

    internal static void VerifyAncestor(string path) => VerifyPath(path, isDirectory: true, isAncestor: true);

    private static void VerifyPath(string path, bool isDirectory, bool isAncestor = false)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                throw Refused("Windows security descriptors are required.");
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
                throw Refused("A nonempty path without embedded NULs is required.");
            // Read the native descriptor without CommonSecurityDescriptor/DACL
            // normalization, which could discard an unsupported ACE before inspection.
            const uint ownerAndDacl = 0x00000005;
            if (GetFileSecurityW(path, ownerAndDacl, null, 0, out var length) ||
                Marshal.GetLastWin32Error() != 122 /* ERROR_INSUFFICIENT_BUFFER */ ||
                length is 0 or > 1_048_576)
                throw Refused("The native security descriptor size could not be determined.");
            var bytes = new byte[checked((int)length)];
            if (!GetFileSecurityW(path, ownerAndDacl, bytes, length, out var actual))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetFileSecurityW");
            if (actual == 0 || actual > length)
                throw Refused("The native security descriptor has an unexpected length.");
            VerifyDescriptor(new RawSecurityDescriptor(bytes, 0), isDirectory, isAncestor);
        }
        catch (ExecutionRefusedException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                      System.Security.SecurityException or ArgumentException or
                                      InvalidOperationException or NotSupportedException or
                                      Win32Exception)
        {
            throw new ExecutionRefusedException(
                $"Protected companion security descriptor could not be verified for '{path}'.", error);
        }
    }

    internal static void VerifyDescriptor(RawSecurityDescriptor descriptor, bool isDirectory, bool isAncestor = false)
    {
        if (!OperatingSystem.IsWindows())
            throw Refused("Windows security descriptors are required.");
        if (descriptor is null || !IsTrusted(descriptor.Owner))
            throw Refused("The object owner is not Administrators, SYSTEM, or TrustedInstaller.");
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
            descriptor.DiscretionaryAcl is not { } dacl)
            throw Refused("A present, non-NULL DACL is required.");

        // Win32 file access rights: write/add (0x2), append/add-subdirectory (0x4),
        // write EA (0x10), delete-child (0x40), write attributes (0x100),
        // DELETE (0x10000), WRITE_DAC (0x40000), WRITE_OWNER (0x80000).
        const uint fileMutations = 0x000D0116;
        // Pinned ancestors may permit creating unrelated children, but must not
        // permit rewriting an inheritable ACL or transferring ownership.
        var mutations = isAncestor ? 0x000C0000u : fileMutations | (isDirectory ? 0x40u : 0u);
        var genericMutations = isAncestor ? 0x10000000u : 0x50000000u;
        const uint knownRights = 0xF01F01FF;
        foreach (GenericAce ace in dacl)
        {
            // Object/callback/conditional and other ACEs must not be silently reduced
            // to ordinary allow/deny rules, even if they are currently inherit-only.
            if (ace is not CommonAce common || common.IsCallback ||
                ace.AceType is not (AceType.AccessAllowed or AceType.AccessDenied))
                throw Refused("The DACL contains an unsupported ACE.");
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0 ||
                ace.AceType == AceType.AccessDenied)
                continue;

            var rights = unchecked((uint)common.AccessMask);
            if (!IsTrusted(common.SecurityIdentifier) &&
                ((rights & (mutations | genericMutations)) != 0 || (rights & ~knownRights) != 0))
                throw Refused($"The DACL grants mutation or unknown rights to untrusted trustee '{common.SecurityIdentifier}'.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrusted(SecurityIdentifier? sid) =>
        sid?.Value is Administrators or SystemAccount or TrustedInstaller;

    private static ExecutionRefusedException Refused(string reason) =>
        new("Protected companion installation refused: " + reason);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileSecurityW(string path, uint information,
        [Out] byte[]? descriptor, uint length, out uint lengthNeeded);
}
