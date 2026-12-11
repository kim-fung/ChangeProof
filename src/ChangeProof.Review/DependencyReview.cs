using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ChangeProof.Core;
using Tomlyn;
using Tomlyn.Model;

namespace ChangeProof.Review;

public enum DependencyAction { Added, Removed, Changed }
public sealed record DependencyChange(string Ecosystem, string Manifest, string Scope, string Package,
    DependencyAction Action, string? Before, string? After, string EvidenceId);
public sealed record DependencyReport(IReadOnlyList<DependencyChange> Changes, IReadOnlyList<ReviewFinding> Limitations);

public static partial class DependencyReview
{
    private sealed record Key(string Scope, string Package);
    private sealed record Spec(string Value, string Display);
    private sealed class Ambiguous(string message) : Exception(message);
    private delegate void Reader(string text, Dictionary<Key, Spec> result);

    public static DependencyReport Compare(SessionReceipt receipt) => Compare(receipt, new(receipt));

    internal static DependencyReport Compare(SessionReceipt receipt, SnapshotEvidence evidence)
    {
        var deltas = new List<DependencyChange>();
        var limits = new List<ReviewFinding>();
        foreach (var c in receipt.Changes)
        {
            var name = c.Path.Split('/')[^1];
            (string Ecosystem, Reader? Parse) format = name switch
            {
                "package.json" => ("npm", ReadNpm),
                "Cargo.toml" => ("Cargo", ReadCargo),
                "requirements.txt" => ("Python", ReadRequirements),
                "pyproject.toml" => ("Python", ReadPyproject),
                _ when name.StartsWith("requirements-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    => ("Python", ReadRequirements),
                "Directory.Packages.props" => ("NuGet", ReadNuGet),
                _ when Path.GetExtension(name).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj" => ("NuGet", ReadNuGet),
                _ => ("", null)
            };
            var (ecosystem, parse) = format;
            if (parse is null && !c.DependencyManifest && !c.Lockfile) continue;
            void Limit(string why) => limits.Add(new("Dependency review limited", $"{c.Path}: {why}", [c.Id], false));
            if (!evidence.Matches(c, out var l, out var r)) { Limit("Incomplete, ambiguous, or inconsistent change evidence."); continue; }
            if (parse is null) { Limit(c.Lockfile ? "Lockfile changed; not evidence of a successful installation." : "Unsupported manifest format."); continue; }
            try
            {
                Dictionary<Key, Spec> Inventory(FileState? f)
                {
                    var entries = new Dictionary<Key, Spec>();
                    if (f is not null)
                        parse(SnapshotEvidence.VerifiedText(f) ?? throw new Ambiguous("Full hash-matching manifest text is unavailable."), entries);
                    return entries;
                }
                var before = Inventory(l);
                var after = Inventory(r);
                foreach (var key in before.Keys.Union(after.Keys).OrderBy(k => k.Scope, StringComparer.Ordinal)
                             .ThenBy(k => k.Package, StringComparer.Ordinal))
                {
                    before.TryGetValue(key, out var old);
                    after.TryGetValue(key, out var next);
                    if (old == next) continue;
                    var action = old is null ? DependencyAction.Added : next is null ? DependencyAction.Removed : DependencyAction.Changed;
                    deltas.Add(new(ecosystem, c.Path, key.Scope, key.Package, action, old?.Display, next?.Display, c.Id));
                }
            }
            catch (Ambiguous ex) { Limit(ex.Message); }
            catch (Exception ex) when (ex is JsonException or XmlException or TomlException)
            { Limit("Manifest is not valid in the supported format; no package deltas inferred."); }
        }
        return new(deltas.AsReadOnly(), limits.AsReadOnly());
    }

    private static void Put(Dictionary<Key, Spec> d, string scope, string name, string value, string? display = null)
    {
        if (!PackageName().IsMatch(name) || !d.TryAdd(new(scope, name), new(value, display ?? ShowSpec(value))))
            throw new Ambiguous("Unsupported or duplicate package declaration; no package deltas inferred.");
    }

    // Do not echo URLs, credentials, paths, or arbitrary manifest text in review summaries.
    private static string ShowSpec(string s) => s.Length is > 0 and <= 80 && VersionDisplay().IsMatch(s) ? s : "(reference)";

    private static void ReadNpm(string text, Dictionary<Key, Spec> d)
    {
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new Ambiguous("Expected an npm package object.");
        var sections = new HashSet<string>();
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            if (p.Name is not ("dependencies" or "devDependencies" or "optionalDependencies" or "peerDependencies")) continue;
            if (!sections.Add(p.Name) || p.Value.ValueKind != JsonValueKind.Object) throw new Ambiguous("Invalid or duplicate dependency section.");
            foreach (var dep in p.Value.EnumerateObject())
            {
                if (dep.Value.ValueKind != JsonValueKind.String) throw new Ambiguous("Expected string dependency specifications.");
                Put(d, p.Name, dep.Name, dep.Value.GetString()!);
            }
        }
    }

    private static void ReadRequirements(string text, Dictionary<Key, Spec> d)
    {
        foreach (var line in text.Split('\n'))
        {
            var entry = line.Trim();
            if (entry.Length == 0 || entry.StartsWith('#')) continue;
            var comment = InlineComment().Match(entry);
            if (comment.Success) entry = entry[..comment.Index];
            PutRequirement(d, "requirements", entry);
        }
    }

    private static void PutRequirement(Dictionary<Key, Spec> d, string scope, string entry)
    {
        var m = Requirement().Match(entry.Trim());
        if (!m.Success) throw new Ambiguous("Unsupported Python requirement (includes, options, URLs, markers and extras are not resolved).");
        var name = PythonSeparator().Replace(m.Groups[1].Value, "-").ToLowerInvariant();
        var spec = string.Concat(m.Groups[2].Value.Where(c => !char.IsWhiteSpace(c)));
        Put(d, scope, name, spec.Length == 0 ? "*" : spec);
    }

    private static void ReadPyproject(string text, Dictionary<Key, Spec> d)
    {
        var model = Toml.ToModel(text);
        if (!model.TryGetValue("project", out var obj) || obj is not TomlTable p)
            throw new Ambiguous("Only static PEP 621 [project] dependencies are supported.");
        if (p.TryGetValue("dynamic", out var dyn) && (dyn is not TomlArray a || a.Any(x => x is "dependencies" or "optional-dependencies")))
            throw new Ambiguous("Dynamic Python dependency declarations are not evaluated.");
        void ReadGroup(string group, object entries)
        {
            if (entries is not TomlArray values) throw new Ambiguous("Expected a dependency list.");
            foreach (var item in values)
                PutRequirement(d, group, item as string ?? throw new Ambiguous("Expected a requirement string."));
        }
        if (p.TryGetValue("dependencies", out var deps)) ReadGroup("project", deps);
        if (p.TryGetValue("optional-dependencies", out var optional))
        {
            if (optional is not TomlTable groups) throw new Ambiguous("Expected optional dependency groups.");
            foreach (var (group, entries) in groups)
            {
                if (!SimpleName().IsMatch(group)) throw new Ambiguous("Invalid optional dependency group.");
                ReadGroup($"optional:{group}", entries);
            }
        }
    }

    private static void ReadNuGet(string text, Dictionary<Key, Spec> d)
    {
        using var reader = XmlReader.Create(new StringReader(text), new() { DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null, MaxCharactersInDocument = 256 * 1024 });
        var root = XDocument.Load(reader).Root;
        if (root?.Name.LocalName != "Project" || root.Name.NamespaceName is not ("" or "http://schemas.microsoft.com/developer/msbuild/2003"))
            throw new Ambiguous("Expected an MSBuild Project.");
        foreach (var e in root.Descendants().Where(n => n.Name.LocalName is "PackageReference" or "PackageVersion"))
        {
            if (e.Parent?.Name != root.Name.Namespace + "ItemGroup" || e.Parent.Parent != root ||
                e.Name.Namespace != root.Name.Namespace || e.AncestorsAndSelf().Any(n => n.Attribute("Condition") is not null) ||
                e.Attribute("Update") is not null || e.Attribute("Remove") is not null ||
                e.Attribute("VersionOverride") is not null || e.Elements().Any(n => n.Name.LocalName == "VersionOverride"))
                throw new Ambiguous("Conditional, evaluated, Update/Remove, or overridden NuGet declarations are not resolved.");
            string? name = e.Attribute("Include")?.Value;
            var versions = e.Elements().Where(n => n.Name.LocalName == "Version").ToArray();
            var attribute = e.Attribute("Version");
            if (name is null || !SimpleName().IsMatch(name) || versions.Length + (attribute is null ? 0 : 1) > 1 ||
                versions.Any(v => v.HasAttributes || v.HasElements))
                throw new Ambiguous("Ambiguous NuGet package ID or version.");
            var version = attribute?.Value ?? versions.FirstOrDefault()?.Value;
            if (version is not null && (string.IsNullOrWhiteSpace(version) || version.IndexOfAny(['$', '@', '%', ';']) >= 0))
                throw new Ambiguous("Evaluated NuGet version not resolved.");
            Put(d, e.Name.LocalName, name.ToLowerInvariant(), version ?? "", version is null ? "(unspecified/central)" : null);
        }
    }

    private static void ReadCargo(string text, Dictionary<Key, Spec> d)
    {
        var model = Toml.ToModel(text);
        if (model.ContainsKey("target")) throw new Ambiguous("Target-specific Cargo sections are not evaluated.");
        void Read(TomlTable parent, string section, string scope)
        {
            if (!parent.TryGetValue(section, out var obj)) return;
            if (obj is not TomlTable deps) throw new Ambiguous("Expected a Cargo dependency table.");
            foreach (var (name, entry) in deps)
            {
                if (entry is string simple) { Put(d, scope, name, simple); continue; }
                if (entry is not TomlTable table || table.Count == 0) throw new Ambiguous("Unsupported Cargo declaration.");
                var parts = new SortedDictionary<string, object>(StringComparer.Ordinal);
                foreach (var (k, v) in table)
                {
                    parts[k] = (k, v) switch
                    {
                        ("version" or "path" or "git" or "branch" or "rev" or "tag" or "registry" or "package", string s) => s,
                        ("optional" or "default-features" or "workspace", bool b) => b,
                        ("features", TomlArray features) when features.All(f => f is string) => features.Cast<string>().Order(StringComparer.Ordinal).ToArray(),
                        _ => throw new Ambiguous("Unsupported Cargo dependency option.")
                    };
                }
                var version = parts.TryGetValue("version", out var v1) ? (string)v1 : null;
                if (parts.Count == 1 && version is not null) Put(d, scope, name, version);
                else Put(d, scope, name, JsonSerializer.Serialize(parts), version is null ? "(reference/options)" : $"{ShowSpec(version)} (options)");
            }
        }
        foreach (var section in new[] { "dependencies", "dev-dependencies", "build-dependencies" }) Read(model, section, section);
        if (model.TryGetValue("workspace", out var w) && w is TomlTable workspace) Read(workspace, "dependencies", "workspace.dependencies");
    }

    [GeneratedRegex(@"^(?:@[a-zA-Z0-9][a-zA-Z0-9._-]*/)?[a-zA-Z0-9_][a-zA-Z0-9._-]*\z", RegexOptions.NonBacktracking)]
    private static partial Regex PackageName();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]*\z", RegexOptions.NonBacktracking)]
    private static partial Regex SimpleName();
    [GeneratedRegex(@"^(?:[0-9xX. +*^~<>=,!|()[\]-]+|(?:[~^]?v?)?[0-9]+(?:\.[0-9]+)*(?:[-+][A-Za-z0-9.-]+)*|latest|next|beta|alpha)\z", RegexOptions.NonBacktracking)]
    private static partial Regex VersionDisplay();
    [GeneratedRegex(@"\s+#", RegexOptions.NonBacktracking)]
    private static partial Regex InlineComment();
    [GeneratedRegex(@"[-_.]+", RegexOptions.NonBacktracking)]
    private static partial Regex PythonSeparator();
    [GeneratedRegex(@"^([A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?)\s*((?:(?:===|==|~=|!=|<=|>=|<|>)\s*[A-Za-z0-9*][A-Za-z0-9.*+!_-]*(?:\s*,\s*(?:===|==|~=|!=|<=|>=|<|>)\s*[A-Za-z0-9*][A-Za-z0-9.*+!_-]*)*)?)\z", RegexOptions.NonBacktracking)]
    private static partial Regex Requirement();
}
