using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChangeProof.Core;
using Xunit;

namespace ChangeProof.Review.Tests;

public class IntegrationTests
{
    [WindowsFact]
    public async Task PersistedRedactedReceiptDrivesReviewStrictVerificationAndGuardedAcceptance()
    {
        var scratch = Directory.CreateTempSubdirectory("changeproof-review-session-");
        try
        {
            var source = scratch.CreateSubdirectory("isolated").FullName;
            var target = scratch.CreateSubdirectory("target").FullName;
            const string path = "package.json";
            foreach (var root in new[] { source, target })
                await File.WriteAllTextAsync(Path.Combine(root, path), """{"dependencies":{"example":"1"}}""");
            var store = new SessionStore(Path.Combine(scratch.FullName, "receipt-store"));
            var service = new SessionService(store, new FixtureBackend(), reviewer: ReceiptReview.Analyze);
            var ended = await service.RunAsync(new LaunchRequest { Executable = "fixture", WorkingDirectory = source,
                Policy = new() { Mode = ExecutionMode.ObservationOnly }, Task = "Update `package.json`." });
            var stored = Assert.IsType<SessionReceipt>(await store.GetAsync(ended.Id));
            Assert.Equal(Redactor.Redact(source), stored.Launch.WorkingDirectory);
            Assert.All(stored.Final!.Files, f => Assert.Null(f.Text));
            Assert.Contains(stored.Findings, f => f.Title == "npm dependency changed: example" && f.Verified &&
                f.EvidenceIds.SequenceEqual([Assert.Single(stored.Changes).Id]));
            using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var seal = ReceiptIntegrity.Seal(stored, k);
            using var exported = new MemoryStream(Encoding.UTF8.GetBytes(ReceiptExporter.ToJson(stored)));
            using var sealJson = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(seal, ReceiptJson.Options));
            Assert.True(ReceiptIntegrity.Verify(exported, sealJson, k).SignatureVerified);
            var preview = WorkspaceAcceptance.Preview(stored, source, target, [path]);
            Assert.True(preview.Items[0].CanApply, preview.Items[0].Detail);
            var applied = WorkspaceAcceptance.Apply(preview, [path]);
            Assert.True(applied.Succeeded, applied.Outcomes[0].Detail);
            Assert.True(WorkspaceAcceptance.Rollback(applied, [path])[0].Succeeded);
            foreach (var invalid in new[] { stored with { Final = stored.Final with { RootPathHash = null } },
                         stored with { Baseline = stored.Baseline with { RootPathHash = WorkspaceScanner.RootPathHash(target) } },
                         stored with { Launch = stored.Launch with { WorkingDirectory = target } },
                         stored with { Launch = stored.Launch with { WorkingDirectory = @"~\legacy" },
                             Baseline = stored.Baseline with { RootPathHash = null }, Final = stored.Final with { RootPathHash = null } } })
                Assert.Throws<ArgumentException>(() => WorkspaceAcceptance.Preview(invalid, source, target, [path]));
        }
        finally { scratch.Delete(recursive: true); }
    }

    private sealed class FixtureBackend : IExecutionBackend
    {
        public BackendCapability GetCapability() => new("fixture", true, false, false, []);
        public async Task<ExecutionResult> ExecuteAsync(LaunchRequest request, Func<EvidenceEvent, Task> onEvent,
            TextReader? input = null, CancellationToken cancellationToken = default)
        {
            await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "package.json"),
                """{"dependencies":{"example":"2"}}""", cancellationToken);
            return new(0, false, false, []);
        }
    }
}
