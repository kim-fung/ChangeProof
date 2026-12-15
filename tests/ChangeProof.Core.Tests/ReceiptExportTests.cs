using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChangeProof.Core;
using Json.Schema;
using Xunit;

namespace ChangeProof.Core.Tests;

public sealed class ReceiptExportTests : IDisposable
{
    private static readonly JsonSchema Schema = LoadSchema();
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("changeproof-export-");
    private SessionStore Store => new(Path.Combine(root.FullName, "store"));

    public void Dispose() => root.Delete(true);

    private static JsonSchema LoadSchema()
    {
        var document = JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "receipt-0.1.schema.json")));
        Assert.Equal(MetaSchemas.Draft202012Id.AbsoluteUri, document.GetProperty("$schema").GetString());
        Assert.True(MetaSchemas.Draft202012.Evaluate(document).IsValid, "Invalid Draft 2020-12 receipt schema");
        return JsonSchema.Build(document, new BuildOptions
        {
            Dialect = Dialect.Draft202012,
            SchemaRegistry = new() { Fetch = (uri, _) => throw new InvalidOperationException($"Unexpected external schema: {uri}") }
        });
    }

    private static EvaluationResults Validate(JsonElement export) => Schema.Evaluate(export, new EvaluationOptions
    {
        RequireFormatValidation = true,
        OutputFormat = OutputFormat.List
    });

    [Theory]
    [InlineData(SessionStatus.Completed)]
    [InlineData(SessionStatus.Refused)]
    [InlineData(SessionStatus.Interrupted)]
    public async Task SessionExportsMatchSchemaAndSurviveReopening(SessionStatus expected)
    {
        var receipt = await RunSession(expected);
        var json = JsonElement.Parse(ReceiptExporter.ToJson(receipt));
        var result = Validate(json);
        Assert.True(result.IsValid, "Invalid receipt at " + string.Join(", ",
            (result.Details ?? []).Where(d => !d.IsValid).Select(d => d.InstanceLocation)));
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(receipt, ReceiptJson.Options), json));
        Assert.Equal(receipt.Id, json.GetProperty("id").GetString());
        Assert.Equal(JsonNamingPolicy.CamelCase.ConvertName(expected.ToString()), json.GetProperty("status").GetString());

        var reopened = Assert.IsType<SessionReceipt>(await Store.GetAsync(receipt.Id));
        Assert.True(JsonElement.DeepEquals(json, JsonElement.Parse(ReceiptExporter.ToJson(reopened))));
        var markdown = ReceiptExporter.ToMarkdown(reopened);
        Assert.Equal(ReceiptExporter.ToMarkdown(receipt), markdown);
        var lines = WebUtility.HtmlDecode(markdown).Split('\n');
        Assert.Contains($"**Session:** {receipt.Id}", lines);
        Assert.Contains($"**Schema version:** {receipt.SchemaVersion}", lines);
        Assert.Contains($"**Status:** {expected}", lines);
        Assert.Contains($"**Agent version:** {receipt.AgentVersion ?? "Not recorded"}", lines);
        Assert.All(receipt.Limitations, limitation => Assert.Contains($"- {limitation}", lines));

        var policy = receipt.Launch.Policy;
        Assert.Contains($"**Execution mode:** {policy.Mode}", lines);
        Assert.Contains($"**Network access:** Requested {(policy.AllowNetwork ? "allow" : "deny")}", lines);
        Assert.Contains($"**Isolated GUI initialization:** {(policy.AllowIsolatedGui ? "Explicitly requested" : "Disabled")}", lines);
        Assert.Contains($"**Denial capture required:** {policy.RequireDenialCapture}", lines);
        Assert.Contains($"**Read-only paths:** {string.Join("; ", policy.ReadOnlyPaths)}", lines);
        Assert.Contains($"**Additional writable paths:** {string.Join("; ", policy.WritablePaths)}", lines);
        Assert.Contains($"**Denied paths:** {string.Join("; ", policy.DeniedPaths)}", lines);
        if (expected == SessionStatus.Refused)
        {
            Assert.Null(receipt.Final);
            Assert.Null(receipt.AgentVersion);
            Assert.Contains("**Final incomplete path:** Not captured; coverage unknown", lines);
            var refusal = Assert.Single(receipt.Events, e => e.Kind == "executionRefused");
            Assert.Contains($"**Message:** {refusal.Message}", lines);
        }
        if (expected == SessionStatus.Interrupted)
        {
            Assert.Equal(0, receipt.ExitCode);
            var failure = Assert.Single(receipt.Events, e => e.Kind == "collector.failure" && e.Source == "fixture");
            Assert.Contains($"**Message:** {failure.Message}", lines);
            Assert.Contains("locked.txt", receipt.Final!.IncompletePaths);
            Assert.Contains("**Final incomplete path:** locked.txt", lines);
            Assert.DoesNotContain(receipt.Changes, c => c.Path == "locked.txt");
            Assert.Contains(receipt.Changes, c => c.Path == "package.json");
        }
    }

    [Fact]
    public void WorkspacePolicyDoesNotResolveConflictsOrInferAccessFromRedactedPaths()
    {
        const string workspace = @"C:\Users\Fixture One\work";
        var policy = new ExecutionPolicy { WritablePaths = [workspace], DeniedPaths = [workspace] };
        string Export(ExecutionPolicy requested) => WebUtility.HtmlDecode(ReceiptExporter.ToMarkdown(new()
        {
            Launch = new() { WorkingDirectory = workspace, Policy = requested }
        }));

        var conflict = Export(policy);
        Assert.Contains("Review requested grants and denials together", conflict);
        Assert.Contains("does not establish effective workspace access", conflict);
        Assert.DoesNotContain("requested writable", conflict);
        var different = Export(policy with { DeniedPaths = [@"C:\Users\Fixture Two\work"] });
        Assert.Contains(@"**Denied paths:** ~\work", different);
        Assert.DoesNotContain("Workspace root explicitly denied", different);
        Assert.Contains("look identical after redaction", different);
        Assert.Contains("Observation only: no workspace policy is enforced", Export(policy with { Mode = ExecutionMode.ObservationOnly }));
    }

    [Fact]
    public async Task MarkdownLinksVersionChangesAndFindingsToRecordedEvidence()
    {
        var receipt = await RunSession(SessionStatus.Completed);
        var markdown = ReceiptExporter.ToMarkdown(receipt);
        Assert.DoesNotContain("hiddenvalue", markdown);
        Assert.DoesNotContain("<1.2>", markdown);
        var lines = WebUtility.HtmlDecode(markdown).Split('\n');
        var version = Assert.Single(receipt.Events, e => e.Kind == "agent.version");
        Assert.Equal("Protocol-reported version: <1.2> token=[REDACTED]", receipt.AgentVersion);
        Assert.Contains($"**Version evidence:** {version.Kind} from {version.Source} ({version.Id})", lines);
        Assert.Contains($"**Evidence ID:** {version.Id}", lines);
        Assert.Contains("UNENFORCED", markdown);
        Assert.Equal(["created", "deleted", "modified", "renamed"], receipt.Changes.Select(c => c.Kind).Order());
        foreach (var change in receipt.Changes)
        {
            var block = lines.SkipWhile(line => line != $"**Evidence ID:** {change.Id}").Skip(1)
                .TakeWhile(line => !line.StartsWith("**Evidence ID:**", StringComparison.Ordinal)).ToArray();
            Assert.Contains($"**Change:** {change.Kind}: {change.Path}", block);
            var before = receipt.Baseline.Files.SingleOrDefault(f => f.Path == (change.PreviousPath ?? change.Path));
            var after = receipt.Final!.Files.SingleOrDefault(f => f.Path == change.Path);
            Assert.Equal(before?.Hash, change.BeforeHash);
            Assert.Equal(after?.Hash, change.AfterHash);
            Assert.Contains($"**Before SHA-256:** {before?.Hash ?? "Not applicable (created)"}", block);
            Assert.Contains($"**After SHA-256:** {after?.Hash ?? "Not applicable (deleted)"}", block);
        }
        var manifest = Assert.Single(receipt.Changes, c => c.DependencyManifest);
        Assert.Contains(receipt.Findings, finding => finding.EvidenceIds.Contains(manifest.Id));
        foreach (var finding in receipt.Findings)
        {
            Assert.Contains($"**Evidence references:** {string.Join(", ", finding.EvidenceIds)}", lines);
            Assert.All(finding.EvidenceIds, id => Assert.Single(lines, line => line == $"**Evidence ID:** {id}"));
        }
    }

    [Fact]
    public void MissingEvidenceIsNotInferredFromUnrelatedVersionsOrChangeKind()
    {
        var receipt = new SessionReceipt
        {
            AgentVersion = "1.2",
            Events = [new() { Kind = "executable.version", Source = "fixture", Message = "2.0" }],
            Changes = [new("change", "modified", "file", null, null, null, null, "unknown", false, false)]
        };
        var markdown = ReceiptExporter.ToMarkdown(receipt);
        Assert.Contains("**Version evidence:** Not recorded", markdown);
        Assert.Contains("**Agent version:** Not recorded", ReceiptExporter.ToMarkdown(receipt with { AgentVersion = " " }));
        Assert.Contains("**Before SHA-256:** Not recorded", markdown);
        Assert.Contains("**After SHA-256:** Not recorded", markdown);
    }

    [Fact]
    public async Task SchemaRejectsInvalidVersionsPolicyTimestampsAndSnapshotContents()
    {
        var receipt = await RunSession(SessionStatus.Completed);
        var export = JsonNode.Parse(ReceiptExporter.ToJson(receipt))!;
        Assert.True(Validate(JsonSerializer.SerializeToElement(export)).IsValid);

        void Reject(Action<JsonNode> mutate)
        {
            var copy = export.DeepClone();
            mutate(copy);
            Assert.False(Validate(JsonSerializer.SerializeToElement(copy)).IsValid);
        }

        Reject(copy => copy["schemaVersion"] = "0.2");
        Reject(copy => copy["launch"]!["policy"]!.AsObject().Remove("mode"));
        Reject(copy => copy["events"]![0]!["timestamp"] = "not-a-timestamp");
        Reject(copy => copy["final"]!["files"]![0]!["text"] = "unexpected retained text");
        Reject(copy => copy["findings"]![0]!["evidenceIds"] = 42);
    }

    private async Task<SessionReceipt> RunSession(SessionStatus expected)
    {
        var workspace = root.CreateSubdirectory("workspace").FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace, "package.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(workspace, "remove.txt"), "removed");
        await File.WriteAllTextAsync(Path.Combine(workspace, "old.txt"), "renamed");
        await File.WriteAllTextAsync(Path.Combine(workspace, "locked.txt"), "unrelated");
        var refused = expected == SessionStatus.Refused;
        using var backend = new FixtureBackend(expected == SessionStatus.Interrupted);
        var receipt = await new SessionService(Store, backend).RunAsync(new()
        {
            Executable = "fixture",
            WorkingDirectory = workspace,
            Policy = new()
            {
                Mode = refused ? ExecutionMode.Enforced : ExecutionMode.ObservationOnly,
                AllowNetwork = !refused,
                RequireDenialCapture = refused,
                AllowIsolatedGui = refused,
                ReadOnlyPaths = ["shared & read-only"],
                WritablePaths = ["output"],
                DeniedPaths = ["private"]
            }
        });
        Assert.Equal(expected, receipt.Status);
        return receipt;
    }

    private sealed class FixtureBackend(bool interrupt) : IExecutionBackend, IDisposable
    {
        private FileStream? locked;
        public void Dispose() => locked?.Dispose();
        public BackendCapability GetCapability() => new("fixture", true, false, false, []);

        public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            await onEvent(new() { Kind = "agent.version", Source = "fixture", Message = "Protocol-reported version: <1.2> token=hiddenvalue" });
            var workspace = request.WorkingDirectory;
            await File.WriteAllTextAsync(Path.Combine(workspace, "package.json"), """{"name":"fixture"}""", cancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(workspace, "new.bin"), [0, 1], cancellationToken);
            File.Delete(Path.Combine(workspace, "remove.txt"));
            File.Move(Path.Combine(workspace, "old.txt"), Path.Combine(workspace, "new.txt"));
            if (interrupt)
            {
                locked = File.Open(Path.Combine(workspace, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                await onEvent(new() { Kind = "collector.failure", Source = "fixture", Message = "Output capture interrupted" });
            }
            return new(0, false, false, []);
        }
    }
}
