using ChangeProof.Execution.Windows;
using Microsoft.Mxc.Sdk.V1;

internal static class HostProbeFixtures
{
    public static void Run(Action<bool, string> check)
    {
        var backend = new AvailableBackend
        {
            Backend = ContainmentBackend.ProcessContainer,
            Capabilities = [BackendCapability.FilesystemDeniedPaths]
        };
        static ProbeOutput Probe(bool? needsDacl, IsolationTier tier = IsolationTier.BaseContainer,
            bool displayRestriction = true, string? error = null) => new()
        {
            Tier = tier, NeedsDaclAugmentation = needsDacl, Error = error,
            Probes = new()
            {
                UiCapabilities = new()
                {
                    CanBlockClipboardRead = true, CanBlockClipboardWrite = true,
                    CanBlockInputInjection = true, CanBlockInputMethodChanges = true,
                    CanBlockExternalUiObjects = true, CanBlockGlobalUiNamespace = true,
                    CanBlockDesktopSwitching = true, CanBlockLogoffOrShutdown = true,
                    CanBlockSystemParameterChanges = true, CanBlockDisplaySettingsChanges = displayRestriction
                }
            }
        };

        var supported = MxcExecutionBackend.DescribeHost(backend, Probe(false));
        check(supported.Capability.Available && supported.Probe is
            { Status: MxcProbeStatus.Completed, ProcessContainer: true, BaseContainerWithoutDaclAugmentation: true,
              CaptureDenials: false, FilesystemDeniedPaths: true, IsolatedGuiPrerequisites: true },
            "host diagnostics separate base isolation, denied paths and denial capture");
        var partial = MxcExecutionBackend.DescribeHost(backend, Probe(true, displayRestriction: false));
        check(!partial.Capability.Available && partial.Probe is
            { BaseContainer: true, BaseContainerWithoutDaclAugmentation: false, IsolatedGuiPrerequisites: false },
            "DACL requirements and one missing GUI restriction fail their respective prerequisites");
        var omitted = MxcExecutionBackend.DescribeHost(backend, Probe(null));
        check(omitted.Capability.Available && omitted.Probe.BaseContainerWithoutDaclAugmentation is null &&
            MxcExecutionBackend.DescribeHost(backend, Probe(false, IsolationTier.Unknown)).Probe.BaseContainer is null,
            "omitted DACL flag and unknown tier are not affirmative diagnostic evidence");
        var missing = MxcExecutionBackend.DescribeHost(null, Probe(false));
        check(!missing.Capability.Available && missing.Probe is
            { Status: MxcProbeStatus.ProcessContainerUnavailable, ProcessContainer: false,
              BaseContainerWithoutDaclAugmentation: null, CaptureDenials: null, FilesystemDeniedPaths: null, IsolatedGuiPrerequisites: null },
            "absent ProcessContainer cannot inherit unrelated probe capabilities");
        var failed = MxcExecutionBackend.DescribeHost(backend, Probe(false, error: "untrusted diagnostic"));
        check(!failed.Capability.Available && failed.Probe is
            { Status: MxcProbeStatus.ProbeError, ProcessContainer: true,
              BaseContainerWithoutDaclAugmentation: null, CaptureDenials: null, FilesystemDeniedPaths: null, IsolatedGuiPrerequisites: null },
            "failed probe distinguishes backend discovery from unknown prerequisites");
    }
}
