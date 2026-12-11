using System.Text.Json;

namespace ChangeProof.Execution.Windows;

public sealed record AgentDefinition(string Id, string Executable,
    IReadOnlyList<string> DefaultArguments, bool InteractiveValidated = false);
public sealed record DiscoveredAgent(AgentDefinition Definition, string? ExecutablePath);

public static class ExecutableDiscovery
{
    public static IReadOnlyList<AgentDefinition> BuiltInAgents { get; } =
    [
        new("claude", "claude", []),
        new("codex", "codex", []),
        new("copilot", "copilot", []),
        new("opencode", "opencode", [])
    ];

    public static IReadOnlyList<AgentDefinition> LoadDefinitions(string path) =>
        JsonSerializer.Deserialize<AgentDefinition[]>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidDataException("Agent configuration must contain a JSON array.");

    public static IReadOnlyList<DiscoveredAgent> Discover(IEnumerable<AgentDefinition>? definitions = null) =>
        (definitions ?? BuiltInAgents).Select(a => new DiscoveredAgent(a, Resolve(a.Executable))).ToArray();

    public static string? Resolve(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable)) return null;
        if (Path.IsPathRooted(executable))
            return File.Exists(executable) ? Path.GetFullPath(executable) : null;
        // Never resolve an executable from the untrusted workload's current directory.
        if (executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar))
            return null;
        var extensions = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".com" }
            : new[] { "" };
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
            foreach (var extension in Path.HasExtension(executable) ? new[] { "" } : extensions)
            {
                var candidate = Path.Combine(path.Trim('"'), executable + extension);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        }
        return null;
    }
}
