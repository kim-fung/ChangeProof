using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ChangeProof.Core;
using Xunit;

namespace ChangeProof.Core.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string root = Path.Combine(Directory.GetCurrentDirectory(), ".storage-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    [Fact]
    public async Task ModelOptInPreservesLegacyWireDefaultsAndPersistsExplicitConsent()
    {
        var receipt = new SessionReceipt { Id = "model-opt-in" };
        var legacyJson = ReceiptExporter.ToJson(receipt);
        using (var legacy = JsonDocument.Parse(legacyJson))
            Assert.False(legacy.RootElement.GetProperty("launch").GetProperty("policy")
                .TryGetProperty("allowLocalModel", out _));
        Assert.False(JsonSerializer.Deserialize<SessionReceipt>(legacyJson, ReceiptJson.Options)!
            .Launch.Policy.AllowLocalModel);

        receipt = receipt with { Launch = receipt.Launch with { Policy = new() { AllowLocalModel = true } } };
        await new SessionStore(root).SaveAsync(receipt);
        var loaded = Assert.IsType<SessionReceipt>(await new SessionStore(root).GetAsync(receipt.Id));
        Assert.True(loaded.Launch.Policy.AllowLocalModel);
        using var explicitOptIn = JsonDocument.Parse(ReceiptExporter.ToJson(loaded));
        Assert.True(explicitOptIn.RootElement.GetProperty("launch").GetProperty("policy")
            .GetProperty("allowLocalModel").GetBoolean());
    }

    [Fact]
    public async Task PersistsPartialReceiptsAcrossInstancesAndSupportsLiteralSearchUpdateAndDelete()
    {
        var store = new SessionStore(root);
        var receipt = new SessionReceipt
        {
            Id = "partial-session",
            Summary = "Observed package.json change",
            Events = [new() { Id = "event-1", Kind = "started", Message = "observed" }],
            Changes = [Change("change-1", "+ safe content")]
        };
        await store.SaveAsync(receipt);
        var reopened = new SessionStore(root);
        Assert.Equal(Path.GetFullPath(root), reopened.Root);
        var loaded = Assert.IsType<SessionReceipt>(await reopened.GetAsync(receipt.Id));
        Assert.Equal(SessionStatus.Running, loaded.Status);
        Assert.Null(loaded.EndedAt);
        Assert.Single(loaded.Events);
        Assert.Single(loaded.Changes);
        Assert.Contains(loaded.Limitations, l => l.Contains("interrupted", StringComparison.OrdinalIgnoreCase));
        Assert.Single(await reopened.ListAsync("PACKAGE.JSON"));
        Assert.Empty(await reopened.ListAsync("' OR 1=1 --"));
        Assert.Empty(await reopened.ListAsync("%"));
        await reopened.SaveAsync(receipt with { Status = SessionStatus.Completed, EndedAt = DateTimeOffset.UtcNow });
        Assert.Single(await reopened.ListAsync());
        Assert.Equal(SessionStatus.Completed, (await reopened.GetAsync(receipt.Id))!.Status);
        await reopened.DeleteAsync(receipt.Id);
        await reopened.DeleteAsync(receipt.Id);
        Assert.Null(await reopened.GetAsync(receipt.Id));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData(@"..\outside")]
    [InlineData(@"C:\outside")]
    [InlineData("bad'id")]
    [InlineData("")]
    public async Task RejectsUnsafeSessionIds(string id)
    {
        var store = new SessionStore(root);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.SaveAsync(new() { Id = id }));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.GetAsync(id));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.DeleteAsync(id));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task RetentionUsesCompletionTimeAndPreservesPotentiallyInterruptedReceipts()
    {
        var store = new SessionStore(root);
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        await store.SaveAsync(new() { Id = "expired", StartedAt = old, EndedAt = old, Status = SessionStatus.Completed });
        await store.SaveAsync(new() { Id = "running", StartedAt = old });
        await store.SaveAsync(new() { Id = "partial-failure", StartedAt = old, Status = SessionStatus.Failed });
        await store.SaveAsync(new() { Id = "recent-end", StartedAt = old, EndedAt = DateTimeOffset.UtcNow, Status = SessionStatus.Failed });
        Assert.Equal(1, await store.ApplyRetentionAsync(30));
        Assert.Null(await store.GetAsync("expired"));
        Assert.Equal(3, (await store.ListAsync()).Count);
        Assert.Equal(SessionStatus.Running, (await store.GetAsync("running"))!.Status);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ApplyRetentionAsync(-1));
    }

    [Fact]
    public async Task StorageAndExportsDeeplyRedactSecretsAndNeverPersistSnapshotText()
    {
        var receipt = new SessionReceipt
        {
            Id = "redaction",
            Launch = new()
            {
                Arguments = ["--password", "argument-secret"],
                Environment = new Dictionary<string, string> { ["CUSTOM_API_KEY"] = "environment-secret" },
                WorkingDirectory = @"C:\Users\Jane Doe\project"
            },
            Baseline = new() { Files = [new("file.txt", "hash", 20, "BASELINE-MUST-NEVER-PERSIST")] },
            Final = new() { Files = [new("file.txt", "hash2", 30, "FINAL-MUST-NEVER-PERSIST")] },
            Events = [new() { Message = "Authorization: Bearer authorization-secret" }],
            Changes = [Change("change-1", "+ safe content\n+ api_key=\"diff-secret\"")],
            Findings = [new("password=finding-secret", "token=detail-secret", ["change-1"])],
            Limitations = ["-----BEGIN PRIVATE KEY-----\nprivate-key-secret\n-----END PRIVATE KEY-----"],
            Summary = "https://user:url-secret@example.test/ /home/alice/private.txt"
        };
        var store = new SessionStore(root);
        await store.SaveAsync(receipt);
        var loaded = Assert.IsType<SessionReceipt>(await store.GetAsync(receipt.Id));
        Assert.Null(loaded.Baseline.Files[0].Text);
        Assert.Null(loaded.Final!.Files[0].Text);
        Assert.Contains("+ safe content", loaded.Changes[0].Diff);
        var json = ReceiptExporter.ToJson(receipt);
        var markdown = ReceiptExporter.ToMarkdown(receipt);
        var database = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(root, "sessions.db")));
        foreach (var secret in new[] { "argument-secret", "environment-secret", "Jane Doe", "authorization-secret",
                     "diff-secret", "finding-secret", "detail-secret", "private-key-secret", "url-secret", "alice",
                     "BASELINE-MUST-NEVER-PERSIST", "FINAL-MUST-NEVER-PERSIST" })
        {
            Assert.DoesNotContain(secret, json);
            Assert.DoesNotContain(secret, markdown);
            Assert.DoesNotContain(secret, database);
        }
        Assert.Equal("BASELINE-MUST-NEVER-PERSIST", receipt.Baseline.Files[0].Text);
    }

    [Theory]
    [InlineData("password=\"quoted secret\"", "quoted secret")]
    [InlineData("api_key=plain-secret", "plain-secret")]
    [InlineData("--token cli-secret", "cli-secret")]
    [InlineData("Bearer bearer-secret", "bearer-secret")]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz012345", "ghp_abcdefghijklmnopqrstuvwxyz012345")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJ1c2VyIjoiYSJ9.signature", "eyJhbGci")]
    public void RedactsCommonSecretFormats(string input, string secret)
    {
        Assert.DoesNotContain(secret, Redactor.Redact(input));
    }

    [Fact]
    public async Task IncompleteSnapshotPathsAreRedactedPersistedAndDisclosedInExports()
    {
        var receipt = new SessionReceipt
        {
            Id = "incomplete-paths",
            Baseline = new() { IncompletePaths = [@"C:\Users\Private User\unreadable", "token=path-secret"] },
            Final = new() { IncompletePaths = [".", "<script>unknown</script>"] }
        };
        var store = new SessionStore(root);
        await store.SaveAsync(receipt);
        var loaded = Assert.IsType<SessionReceipt>(await store.GetAsync(receipt.Id));
        Assert.Equal(@"~\unreadable", loaded.Baseline.IncompletePaths[0]);
        Assert.DoesNotContain("path-secret", loaded.Baseline.IncompletePaths[1]);
        Assert.Contains(".", loaded.Final!.IncompletePaths);
        var json = ReceiptExporter.ToJson(receipt);
        var markdown = ReceiptExporter.ToMarkdown(receipt);
        foreach (var secret in new[] { "Private User", "path-secret" })
        {
            Assert.DoesNotContain(secret, json);
            Assert.DoesNotContain(secret, markdown);
        }
        Assert.Contains("incompletePaths", json);
        Assert.Contains("Baseline incomplete path", markdown);
        Assert.Contains("Final incomplete path", markdown);
        Assert.Contains("all workspace coverage unknown", markdown);
        Assert.DoesNotContain("<script>", markdown);
        Assert.Equal(@"C:\Users\Private User\unreadable", receipt.Baseline.IncompletePaths[0]);
    }

    [Fact]
    public async Task StructuredGitStateIsDeeplyRedactedAndExportedWithStagedAndUnstagedCoverage()
    {
        var receipt = new SessionReceipt
        {
            Id = "git-state",
            Baseline = new()
            {
                GitStatus = "token=summary-secret",
                GitState = new(true,
                    [
                        new(@"C:\Users\Private User\file.txt", "token=index-secret", "password=worktree-secret"),
                        new("package.json", "modified", "modified"),
                        new("<script>new.txt", "untracked", "untracked")
                    ],
                    ["api_key=limitation-secret"])
            },
            Final = new()
            {
                GitState = new(false, [new("/home/private-user/file.txt", "unknown", "unknown")],
                    ["password=final-limit-secret"])
            }
        };
        var store = new SessionStore(root);
        await store.SaveAsync(receipt);
        var loaded = Assert.IsType<SessionReceipt>(await store.GetAsync(receipt.Id));
        Assert.True(loaded.Baseline.GitState!.Available);
        Assert.False(loaded.Final!.GitState!.Available);
        Assert.Equal(@"~\file.txt", loaded.Baseline.GitState.Paths[0].Path);
        Assert.Equal("~/file.txt", loaded.Final.GitState.Paths[0].Path);
        var json = ReceiptExporter.ToJson(receipt);
        var markdown = ReceiptExporter.ToMarkdown(receipt);
        foreach (var secret in new[] { "Private User", "private-user", "index-secret", "worktree-secret",
                     "limitation-secret", "final-limit-secret", "summary-secret" })
        {
            Assert.DoesNotContain(secret, json);
            Assert.DoesNotContain(secret, markdown);
        }
        Assert.Contains("gitState", json);
        Assert.Contains("staged", markdown);
        Assert.Contains("unstaged", markdown);
        Assert.Contains("untracked", markdown);
        Assert.Contains("package.json", markdown);
        Assert.Contains("Baseline Git limitation", markdown);
        Assert.Contains("Final Git limitation", markdown);
        Assert.Contains("Unavailable", markdown);
        Assert.DoesNotContain("<script>", markdown);
        Assert.Equal("token=index-secret", receipt.Baseline.GitState!.Paths[0].IndexStatus);
    }

    [Fact]
    public void MarkdownCannotInjectHtmlLinksOrTerminateDiffBlocksAndDisclosesCoverage()
    {
        var markdown = ReceiptExporter.ToMarkdown(new()
        {
            Summary = "<script>alert(1)</script>\n[click](javascript:alert(1))\n```",
            Changes = [Change("evidence-1", "```\n<script>bad()</script>\n# injected\n\u001b[31m")],
            Findings = [new("Suspicion", "Unverified observation", [], false)]
        });
        Assert.DoesNotContain("\n<script>", markdown);
        Assert.DoesNotContain("\u001b", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("\n```", markdown);
        Assert.DoesNotContain("[click](javascript:", markdown);
        Assert.Contains("\n    ```", markdown);
        Assert.Contains("Attribution", markdown);
        Assert.Contains("not proof", markdown);
        Assert.Contains("Unverified", markdown);
        Assert.Contains("package.json", markdown);
    }

    [Theory]
    [InlineData("https://example.com/v1")]
    [InlineData("http://127.0.0.1.evil.example/v1")]
    [InlineData("http://192.168.1.1/v1")]
    [InlineData("http://user:password@localhost/v1")]
    [InlineData("http://localhost/v1?redirect=cloud")]
    [InlineData("file:///C:/model")]
    public void AnalyzerRejectsNonLoopbackOrCredentialedEndpoints(string uri)
    {
        Assert.Throws<ArgumentException>(() => new FoundryLocalAnalyzer(new Uri(uri), "model"));
    }

    [Fact]
    public void MarkdownShowsUnenforcedPolicyAndProcessFieldsWithoutLeakingDeniedRoots()
    {
        var receipt = new SessionReceipt
        {
            Launch = new() { Policy = new()
            {
                Mode = ExecutionMode.ObservationOnly, AllowNetwork = true, AllowIsolatedGui = true,
                RequireDenialCapture = true, ReadOnlyPaths = ["<untrusted>"],
                WritablePaths = ["extra"], DeniedPaths = [@"C:\Users\private-person\sensitive"]
            } },
            Events = [new() { ProcessId = 123, ParentProcessId = 45, ExitCode = 0,
                Message = "S-1-12-1-111111-222222-333333-444444" }]
        };
        var markdown = ReceiptExporter.ToMarkdown(receipt);
        Assert.Contains("UNENFORCED", markdown);
        Assert.Contains("Network access", markdown);
        Assert.Contains("Isolated GUI initialization", markdown);
        Assert.Contains("Denial capture required", markdown);
        Assert.Contains("Read-only paths", markdown);
        Assert.Contains("Process ID", markdown);
        Assert.Contains("Parent process ID", markdown);
        Assert.DoesNotContain("private-person", ReceiptExporter.ToJson(receipt));
        Assert.DoesNotContain("<untrusted>", markdown);
        Assert.DoesNotContain("S-1-12-1-111111", markdown);
    }

    [Fact]
    public async Task AnalyzerSendsOnlyStructuredEvidenceAndMarksEvenReferencedOutputUnverified()
    {
        await using var server = new LoopbackServer("""
            {"choices":[{"message":{"content":"{\"findings\":[{\"id\":\"C1\",\"kind\":\"modified\",\"detail\":\"Inspect this observation\"},{\"id\":\"E2\",\"kind\":\"policy.denied\",\"detail\":\"Read was blocked\"}]}"}}]}
            """);
        var findings = await new FoundryLocalAnalyzer(server.Endpoint, "fixture-model").AnalyzeAsync(new()
        {
            Baseline = new() { Files = [new("file.txt", "hash", 1, "RAW-BASELINE-TEXT")] },
            Final = new() { Files = [new("file.txt", "hash", 1, "RAW-FINAL-TEXT")] },
            Summary = "PRIVATE-SUMMARY",
            Events = [new() { Id = "event-1", Kind = "launch", Message = "TERMINAL-FILE-TEXT" },
                new() { Id = "denial-1", Kind = "policy.denied", Message = "Blocked synthetic read." }],
            Changes = [Change("change-1", "RAW-DIFF-TEXT")]
        });
        var request = await server.Request;
        using var document = JsonDocument.Parse(request);
        var evidence = document.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("C1", evidence);
        Assert.DoesNotContain("change-1", evidence);
        foreach (var forbidden in new[] { "RAW-BASELINE-TEXT", "RAW-FINAL-TEXT", "RAW-DIFF-TEXT", "TERMINAL-FILE-TEXT", "PRIVATE-SUMMARY" })
            Assert.DoesNotContain(forbidden, request);
        Assert.Equal(2, findings.Count);
        Assert.Equal("change-1", Assert.Single(findings[0].EvidenceIds));
        Assert.All(findings, finding => Assert.False(finding.Verified));
        Assert.Equal("denial-1", Assert.Single(findings[1].EvidenceIds));
    }

    [Fact]
    public async Task AnalyzerRejectsUnknownReferencesInsteadOfAcceptingConsequentialClaims()
    {
        await using var server = new LoopbackServer("""
            {"findings":[{"id":"invented-id","kind":"modified","detail":"Model recommendation"}]}
            """);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FoundryLocalAnalyzer(server.Endpoint, "fixture-model").AnalyzeAsync(new()));
        Assert.Contains("unknown evidence", exception.Message);
        await server.Request;
    }

    [Fact]
    public async Task AnalyzerRejectsAnAliasPairedWithTheWrongEvidenceKind()
    {
        await using var server = new LoopbackServer("""
            {"findings":[{"id":"C1","kind":"deleted","detail":"Incorrect interpretation"}]}
            """);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new FoundryLocalAnalyzer(server.Endpoint, "fixture-model").AnalyzeAsync(new()
                { Changes = [Change("change-1", "")] }));
        Assert.Contains("changed the cited evidence kind", exception.Message);
        await server.Request;
    }

    [Fact]
    public async Task AnalyzerRejectsOversizedRequestsBeforeContactingService()
    {
        var analyzer = new FoundryLocalAnalyzer(new Uri("http://127.0.0.1:1/v1"), "fixture-model");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => analyzer.AnalyzeAsync(new()
        {
            Changes = [Change("change-1", "") with { Path = new string('x', 256 * 1024) }]
        }));
        Assert.Contains("request limit", exception.Message);
    }

    [Fact]
    public async Task AnalyzerRejectsOversizedResponsesAndFailsExplicitlyOnServiceErrors()
    {
        await using (var server = new LoopbackServer(new string('x', 256 * 1024 + 1)))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new FoundryLocalAnalyzer(server.Endpoint, "fixture-model").AnalyzeAsync(new()));
        }
        await using (var server = new LoopbackServer("unavailable", status: 503))
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new FoundryLocalAnalyzer(server.Endpoint, "fixture-model").AnalyzeAsync(new()));
            Assert.Contains("HTTP 503", exception.Message);
        }
    }

    private static FileChange Change(string id, string diff) =>
        new(id, "modified", "package.json", null, "before", "after", diff,
            "Observed workspace difference; cannot be attributed conclusively", true, false);

    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(15));
        public Uri Endpoint { get; }
        public Task<string> Request { get; }

        public LoopbackServer(string response, int status = 200)
        {
            listener.Start();
            Endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v1");
            Request = ServeAsync(response, status);
        }

        private async Task<string> ServeAsync(string response, int status)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellation.Token);
            await using var stream = client.GetStream();
            var headers = new List<byte>();
            var next = new byte[1];
            while (headers.Count < 16384)
            {
                await stream.ReadExactlyAsync(next, cancellation.Token);
                headers.Add(next[0]);
                if (headers.Count >= 4 && headers.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 }))
                    break;
            }
            var headerText = Encoding.ASCII.GetString(headers.ToArray());
            var contentLength = int.Parse(headerText.Split("\r\n")
                .Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                .Split(':', 2)[1].Trim());
            Assert.InRange(contentLength, 1, 256 * 1024);
            var body = new byte[contentLength];
            await stream.ReadExactlyAsync(body, cancellation.Token);
            var bytes = Encoding.UTF8.GetBytes(response);
            var responseHeaders = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Fixture\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(responseHeaders, cancellation.Token);
            try { await stream.WriteAsync(bytes, cancellation.Token); }
            catch (IOException) when (bytes.Length > 256 * 1024) { }
            return Encoding.UTF8.GetString(body);
        }

        public async ValueTask DisposeAsync()
        {
            cancellation.Cancel();
            listener.Stop();
            try { await Request; }
            catch (OperationCanceledException) { }
            finally { cancellation.Dispose(); }
        }
    }
}
