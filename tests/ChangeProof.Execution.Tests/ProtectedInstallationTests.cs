using System.Security.AccessControl;
using System.Security.Principal;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;

internal static class ProtectedInstallationTests
{
    internal static int Run()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Protected installation controls require Windows.");
        var checks = 0;
        const string installer = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        const string stranger = "S-1-5-21-111-222-333-1001";
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User!.Value;

        void Check(RawSecurityDescriptor descriptor, bool directory, bool expected, string name, bool ancestor = false)
        {
            var accepted = true;
            try { ProtectedInstallation.VerifyDescriptor(descriptor, directory, ancestor); }
            catch (ExecutionRefusedException) { accepted = false; }
            if (accepted != expected) throw new Exception("FAIL protected installation: " + name);
            checks++;
            Console.WriteLine("PASS protected installation: " + name);
        }

        void Sddl(string sddl, bool expected, string name)
        {
            Check(new RawSecurityDescriptor(sddl), true, expected, name + " (directory)");
            Check(new RawSecurityDescriptor(sddl), false, expected, name + " (file)");
        }

        foreach (var owner in new[] { "BA", "SY", installer })
            Sddl($"O:{owner}G:SYD:(A;;FA;;;BA)(A;;FA;;;SY)(A;;FA;;;{installer})(A;;FRFX;;;BU)",
                true, "trusted owner and trusted updaters " + owner);
        Sddl("O:BAG:SYD:", true, "empty DACL is not a NULL DACL");
        foreach (var owner in new[] { stranger, current, "BU", "AU", "WD", "CO" }.Distinct())
            Sddl($"O:{owner}G:SYD:(A;;FR;;;WD)", false, "untrusted owner " + owner);
        Sddl("G:SYD:(A;;FA;;;BA)", false, "missing owner");
        Sddl("O:BAG:SY", false, "missing DACL");
        Sddl("O:BAG:SYD:NO_ACCESS_CONTROL", false, "NULL DACL");

        foreach (var trustee in new[] { stranger, current, "BU", "AU", "WD", "CO" }.Distinct())
        {
            Sddl($"O:BAG:SYD:(A;;FW;;;{trustee})", false, "untrusted write " + trustee);
            Sddl($"O:BAG:SYD:(A;;GRGX;;;{trustee})", true, "untrusted read/execute " + trustee);
        }

        foreach (var mask in new uint[] { 0x2, 0x4, 0x10, 0x100, 0x10000, 0x40000, 0x80000,
                     0x40000000, 0x10000000, 0x02000000 })
            Sddl($"O:BAG:SYD:(A;;0x{mask:X8};;;{stranger})", false, "individual mutation/generic/unknown right " + mask);
        Check(new RawSecurityDescriptor($"O:BAG:SYD:(A;;0x40;;;{stranger})"), true, false,
            "directory delete-child");
        foreach (var mask in new uint[] { 0x2, 0x4, 0x40000000 })
            Check(new RawSecurityDescriptor($"O:BAG:SYD:(A;;0x{mask:X8};;;BU)"), true, true,
                "ancestor permits ordinary create/write " + mask, ancestor: true);
        foreach (var mask in new uint[] { 0x40000, 0x80000, 0x10000000 })
            Check(new RawSecurityDescriptor($"O:BAG:SYD:(A;;0x{mask:X8};;;{stranger})"), true, false,
                "ancestor rejects ACL/ownership/generic-all " + mask, ancestor: true);
        Check(new RawSecurityDescriptor($"O:{stranger}G:SYD:(A;;FR;;;BU)"), true, false,
            "ancestor rejects untrusted owner", ancestor: true);
        Check(new RawSecurityDescriptor("O:BAG:SYD:NO_ACCESS_CONTROL"), true, false,
            "ancestor rejects NULL DACL", ancestor: true);
        Sddl("O:BAG:SYD:(D;;FA;;;WD)(A;;FW;;;BU)", false, "deny does not excuse an unsafe allow");
        Sddl("O:BAG:SYD:(D;;FA;;;WD)(A;;FA;;;BA)", true, "ordinary deny ACE supported");
        Sddl("O:BAG:SYD:(A;OICIIO;FA;;;BU)(A;;FR;;;WD)", true, "inherit-only grants do not apply here");
        Sddl("O:BAG:SYD:(A;ID;FW;;;BU)", false, "inherited effective grant still applies");
        Sddl("O:BAG:SYD:(A;OICI;FW;;;BU)", false, "inheritable grant without inherit-only applies here");
        Sddl("O:BAG:SYD:(OA;;FA;00112233-4455-6677-8899-aabbccddeeff;;BA)", false,
            "object ACE rejected even for trusted trustee");
        Sddl("O:BAG:SYD:(OA;IO;FA;00112233-4455-6677-8899-aabbccddeeff;;BA)", false,
            "inherit-only object ACE still rejected");

        foreach (var flags in new[] { AceFlags.None, AceFlags.InheritOnly })
        {
            var callback = new RawSecurityDescriptor("O:BAG:SYD:");
            callback.DiscretionaryAcl!.InsertAce(0, new CommonAce(flags, AceQualifier.AccessAllowed,
                0x1F01FF, new SecurityIdentifier("S-1-5-32-544"), isCallback: true, opaque: null));
            Check(callback, true, false, "callback ACE rejected " + flags);
            Check(callback, false, false, "callback file ACE rejected " + flags);
        }
        var audit = new RawSecurityDescriptor("O:BAG:SYD:");
        audit.DiscretionaryAcl!.InsertAce(0, new CommonAce(AceFlags.SuccessfulAccess, AceQualifier.SystemAudit,
            1, new SecurityIdentifier("S-1-1-0"), isCallback: false, opaque: null));
        Check(audit, true, false, "non-allow/deny ACE rejected");

        // Read-only inspection: no file creation, ACL changes, or elevation.
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var real = new DirectoryInfo(programFiles).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        Check(new RawSecurityDescriptor(real.GetSecurityDescriptorBinaryForm(), 0), true, true,
            "real Program Files descriptor (read-only inspection, not path-pin qualification)");

        var absent = Path.Combine(Environment.CurrentDirectory, "missing-acl-control-" + Guid.NewGuid().ToString("N"));
        foreach (var verify in new Action<string>[] {
                     ProtectedInstallation.Verify, ProtectedInstallation.VerifyFile, ProtectedInstallation.VerifyAncestor })
        {
            foreach (var path in new[] { absent, "", "invalid\0path" })
            {
                try
                {
                    verify(path);
                    throw new Exception("FAIL protected installation: invalid/missing path accepted");
                }
                catch (ExecutionRefusedException)
                {
                    checks++;
                    Console.WriteLine("PASS protected installation: path verification fails closed " + verify.Method.Name);
                }
            }
        }
        return checks;
    }
}
