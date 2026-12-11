using ChangeProof.Core;
using System.Runtime.InteropServices;
using System.Text;

namespace ChangeProof.Execution.Windows;

internal sealed class TrustedModelPeer
{
    internal const string CapabilityEnvironmentVariable = "CHANGEPROOF_LOCAL_MODEL_TOKEN";
    public required Uri Endpoint { get; init; }
    public required string Model { get; init; }
    public required string PackageFamilyName { get; init; }
    public required string Capability { get; init; }

    public override string ToString() => nameof(TrustedModelPeer);

    public void Validate()
    {
        if (Endpoint.Scheme != "http" || Endpoint.Host != "127.0.0.1" ||
            Endpoint.AbsolutePath != "/v1" || Endpoint.Query.Length != 0 || Endpoint.Fragment.Length != 0 ||
            Endpoint.UserInfo.Length != 0 || string.IsNullOrWhiteSpace(PackageFamilyName) ||
            string.IsNullOrWhiteSpace(Model) || Capability.Length != 64 || Capability.Any(c => !Uri.IsHexDigit(c)))
            throw new ExecutionRefusedException("Invalid trusted local-model execution scope.");
    }

    public void ConfigureNativeEnvironment(Dictionary<string, string> environment)
    {
        Validate();
        if (environment.ContainsKey("COPILOT_PROVIDERS_CONFIG"))
            throw new ExecutionRefusedException("A provider-file override is incompatible with the selected model-only bridge.");
        environment[CapabilityEnvironmentVariable] = Capability;
        environment["CHANGEPROOF_LOCAL_MODEL_ENDPOINT"] = Endpoint.AbsoluteUri;
        environment["COPILOT_PROVIDER_BASE_URL"] = Endpoint.AbsoluteUri;
        environment["COPILOT_PROVIDER_TYPE"] = "openai";
        environment["COPILOT_PROVIDER_WIRE_API"] = "completions";
        environment["COPILOT_PROVIDER_TRANSPORT"] = "http";
        environment["COPILOT_PROVIDER_BEARER_TOKEN"] = Capability;
        environment["COPILOT_MODEL"] = Model;
        environment["COPILOT_PROVIDER_WIRE_MODEL"] = Model;
        environment["COPILOT_PROVIDER_MAX_PROMPT_TOKENS"] = "32768";
        environment["COPILOT_PROVIDER_MAX_OUTPUT_TOKENS"] = "128";
        environment["COPILOT_PROVIDER_VISION"] = "false";
        environment["COPILOT_OFFLINE"] = "true";
        environment["NO_PROXY"] = "127.0.0.1";
        environment["no_proxy"] = "127.0.0.1";
    }

    public string Redact(string value) =>
        value.Replace(Capability, "[REDACTED local-model capability]", StringComparison.OrdinalIgnoreCase);

    public EvidenceEvent Redact(EvidenceEvent evidence) => evidence with { Message = Redact(evidence.Message) };

    internal static string ReadCurrentPackageFamily()
    {
        if (!OperatingSystem.IsWindows()) throw new ExecutionRefusedException("A verified Windows package identity is required.");
        uint length = 0;
        var result = GetCurrentPackageFamilyName(ref length, null);
        if (length == 0) throw new ExecutionRefusedException("A verified in-process package identity is required (native code " + result + ").");
        var family = new StringBuilder(checked((int)length));
        result = GetCurrentPackageFamilyName(ref length, family);
        if (result != 0) throw new ExecutionRefusedException("The current package identity could not be verified.", new System.ComponentModel.Win32Exception(result));
        return family.ToString();
    }

    internal static bool IsUnpackagedProcess()
    {
        uint length = 0;
        return GetCurrentPackageFamilyName(ref length, null) == 15700;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFamilyName(ref uint length, StringBuilder? packageFamily);
}
