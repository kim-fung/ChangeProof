using System.Text.RegularExpressions;

namespace ChangeProof.Core;

public static class Redactor
{
    private const string Hidden = "[REDACTED]";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string SecretName = @"(?:password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|client[_-]?secret|accountkey|sharedaccesssignature|connectionstring|authorization|cookie|set-cookie|sig)";

    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            text = Replace(text, @"-----BEGIN [^\r\n]*PRIVATE KEY-----[\s\S]*?(?:-----END [^\r\n]*PRIVATE KEY-----|$)", Hidden);
            text = Replace(text, @"\b(?:Authorization|Proxy-Authorization)\s*:\s*[^\r\n]+", "Authorization: " + Hidden);
            text = Replace(text, @"\b(?:Bearer|Basic)\s+[A-Za-z0-9._~+/=-]+", "Bearer " + Hidden);
            text = Regex.Replace(text,
                @"(?<key>[""']?\b" + SecretName + @"[""']?\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s,;}&]+)",
                m => m.Groups["key"].Value + Hidden, Flags, RegexTimeout);
            text = Regex.Replace(text,
                @"(?<key>--?" + SecretName + @"\s+)(?:""[^""]*""|'[^']*'|\S+)",
                m => m.Groups["key"].Value + Hidden, Flags, RegexTimeout);
            text = Replace(text, @"\b(?:gh[pousr]_[A-Za-z0-9_]+|github_pat_[A-Za-z0-9_]+|sk-[A-Za-z0-9_-]{16,}|AKIA[A-Z0-9]{16})\b", Hidden);
            text = Replace(text, @"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\b", Hidden);
            text = Replace(text, @"\bS-1-(?:5-21|12-1)(?:-\d+){3,5}\b", "[USER-SID]");
            text = Replace(text, @"(?<=://)[^/\s:@]+:[^/\s@]+@", Hidden + "@");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                text = text.Replace(home, "~", StringComparison.OrdinalIgnoreCase);
                text = text.Replace(home.Replace('\\', '/'), "~", StringComparison.OrdinalIgnoreCase);
            }
            text = Replace(text, @"(?:[A-Z]:[\\/]+Users[\\/]+|[\\/]+home[\\/]+|[\\/]+Users[\\/]+)[^\\/\r\n""'<>:]+", "~");
            text = Replace(text, @"(?<![\w/])/root(?=/|\s|$)", "~");
            return text;
        }
        catch (RegexMatchTimeoutException)
        {
            // Never return the original evidence when sanitization cannot finish.
            return Hidden;
        }
    }

    public static SessionReceipt RedactReceipt(SessionReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var launch = receipt.Launch;
        var arguments = new List<string>();
        var redactNext = false;
        foreach (var argument in launch.Arguments)
        {
            arguments.Add(redactNext ? Hidden : Redact(argument));
            redactNext = Regex.IsMatch(argument, @"^--?" + SecretName + "$", Flags, RegexTimeout);
        }
        return receipt with
        {
            SchemaVersion = Redact(receipt.SchemaVersion),
            AgentVersion = Optional(receipt.AgentVersion),
            Summary = Redact(receipt.Summary),
            Launch = launch with
            {
                Executable = Redact(launch.Executable),
                Arguments = arguments,
                WorkingDirectory = Redact(launch.WorkingDirectory),
                Task = Optional(launch.Task),
                Environment = launch.Environment.Select(p => new KeyValuePair<string, string>(Redact(p.Key),
                    IsSecretName(p.Key) ? Hidden : Redact(p.Value)))
                    .GroupBy(p => p.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Value),
                Policy = launch.Policy with
                {
                    ReadOnlyPaths = launch.Policy.ReadOnlyPaths.Select(Redact).ToArray(),
                    WritablePaths = launch.Policy.WritablePaths.Select(Redact).ToArray(),
                    DeniedPaths = launch.Policy.DeniedPaths.Select(Redact).ToArray()
                }
            },
            Baseline = Snapshot(receipt.Baseline),
            Final = receipt.Final is null ? null : Snapshot(receipt.Final),
            Events = receipt.Events.Select(e => e with
            {
                Kind = Redact(e.Kind), Source = Redact(e.Source), Message = Redact(e.Message)
            }).ToArray(),
            Changes = receipt.Changes.Select(c => c with
            {
                Kind = Redact(c.Kind), Path = Redact(c.Path), PreviousPath = Optional(c.PreviousPath),
                BeforeHash = Optional(c.BeforeHash), AfterHash = Optional(c.AfterHash),
                Diff = Optional(c.Diff), Attribution = Redact(c.Attribution)
            }).ToArray(),
            Findings = receipt.Findings.Select(f => f with
            {
                Title = Redact(f.Title), Detail = Redact(f.Detail)
            }).ToArray(),
            Limitations = receipt.Limitations.Select(Redact).ToArray()
        };
    }

    private static WorkspaceSnapshot Snapshot(WorkspaceSnapshot snapshot) => snapshot with
    {
        Files = snapshot.Files.Select(f => f with { Path = Redact(f.Path), Hash = Redact(f.Hash), Text = null }).ToArray(),
        Errors = snapshot.Errors.Select(Redact).ToArray(),
        IncompletePaths = snapshot.IncompletePaths.Select(Redact).ToArray(),
        GitStatus = Optional(snapshot.GitStatus),
        GitState = snapshot.GitState is null ? null : snapshot.GitState with
        {
            Paths = snapshot.GitState.Paths.Select(p => p with
            {
                Path = Redact(p.Path),
                IndexStatus = Redact(p.IndexStatus),
                WorktreeStatus = Redact(p.WorktreeStatus)
            }).ToArray(),
            Limitations = snapshot.GitState.Limitations.Select(Redact).ToArray()
        }
    };

    private static bool IsSecretName(string value) =>
        Regex.IsMatch(value, SecretName, Flags, RegexTimeout);
    private static string? Optional(string? value) => value is null ? null : Redact(value);
    private static string Replace(string value, string pattern, string replacement) =>
        Regex.Replace(value, pattern, replacement, Flags, RegexTimeout);
}
