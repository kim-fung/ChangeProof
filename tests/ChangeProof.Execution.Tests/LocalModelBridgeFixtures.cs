using System.Text.Json;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;

internal static class LocalModelBridgeFixtures
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        const string capability = "SYNTHETIC-CAPABILITY-NOT-A-CREDENTIAL";
        const string model = "selected-local";
        using var valid = JsonDocument.Parse("""
            {"model":"selected-local","messages":[{"role":"user","content":[{"type":"text","text":"Hello"}]}],
             "tools":[{"type":"function","function":{"name":"never_forward"}}],"max_tokens":99999,"stream":true,
             "base_url":"https://unrelated.invalid","metadata":{"apiKey":"do-not-forward"}}
            """);
        var normalized = JsonSerializer.SerializeToElement(
            LocalModelBridge.NormalizeTextRequest(valid.RootElement, model, capability));
        check(normalized.GetProperty("model").GetString() == model &&
            normalized.GetProperty("messages")[0].GetProperty("content").GetString() == "Hello" &&
            normalized.GetProperty("max_tokens").GetInt32() == 128 &&
            normalized.GetProperty("stream").GetBoolean() &&
            !normalized.TryGetProperty("tools", out _) && !normalized.TryGetProperty("metadata", out _) &&
            !normalized.TryGetProperty("base_url", out _),
            "model bridge reconstructs only selected-model bounded text payload, never forwards tools/metadata/destinations");
        foreach (var json in new[]
        {
            """{"model":"other","messages":[{"role":"user","content":"Hello"}]}""",
            """{"model":"selected-local","messages":[{"role":"tool","content":"result"}]}""",
            """{"model":"selected-local","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://unrelated.invalid"}}]}]}""",
            """{"model":"selected-local","messages":[{"role":"user","content":[{"type":42,"text":"wrong"}]}]}""",
            """{"model":"selected-local","messages":[{"role":"user","content":"SYNTHETIC-CAPABILITY-NOT-A-CREDENTIAL"}]}""",
            """{"model":"selected-local","messages":[{"role":"user","content":"synthetic-capability-not-a-credential"}]}"""
        })
        {
            using var invalid = JsonDocument.Parse(json);
            try
            {
                LocalModelBridge.NormalizeTextRequest(invalid.RootElement, model, capability);
                throw new Exception("Invalid model content was accepted.");
            }
            catch (InvalidDataException) { }
        }
        check(true, "model bridge rejects other models, tool messages, remote media, malformed content and capability forwarding");
        foreach (var endpoint in new[] { "https://external.invalid/v1", "http://127.0.0.1:1234/admin", "http://localhost:1234/v1" })
        {
            try
            {
                await using var unexpected = await LocalModelBridge.StartAsync(new Uri(endpoint), model);
                throw new Exception("Unverified model endpoint was accepted.");
            }
            catch (ExecutionRefusedException) { }
        }
        check(true, "model bridge refuses remote, hostname and non-completion-service routes before opening listener");
        var installation = Path.Combine(Path.GetTempPath(), "ChangeProof-SyntheticInstall-" + Guid.NewGuid().ToString("N"));
        var launch = new LaunchRequest { WorkingDirectory = installation + "-workspace" };
        TrustedExecutionHost.ValidateInstallationGrants(launch, installation);
        foreach (var grant in new[] { installation, Path.GetDirectoryName(installation)!, Path.Combine(installation, "nested") })
        {
            try
            {
                TrustedExecutionHost.ValidateInstallationGrants(
                    launch with { Policy = new() { WritablePaths = [grant] } }, installation);
                throw new Exception("Writable trusted-installation overlap was accepted.");
            }
            catch (ExecutionRefusedException) { }
        }
        check(true, "trusted host rejects writable installation, ancestor and descendant grants while permitting separate workspace");
    }

    public static async Task<int> RunHttpControlsAsync()
    {
        var endpoint = Environment.GetEnvironmentVariable("CHANGEPROOF_LOCAL_MODEL_ENDPOINT")
            ?? throw new InvalidOperationException("Native model-only endpoint was not injected.");
        var capability = Environment.GetEnvironmentVariable(LocalModelBridge.CapabilityEnvironmentVariable)
            ?? throw new InvalidOperationException("Native model-only capability was not injected.");
        var model = Environment.GetEnvironmentVariable("COPILOT_MODEL")
            ?? throw new InvalidOperationException("Selected model was not injected.");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(10) };
        async Task ExpectAsync(HttpMethod method, string path, string? json, int status, bool authorized = true)
        {
            using var request = new HttpRequestMessage(method, endpoint.TrimEnd('/') + path);
            if (authorized) request.Headers.Authorization = new("Bearer", capability);
            if (json is not null) request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            if ((int)response.StatusCode != status)
                throw new InvalidOperationException($"HTTP guard failed: {method} {path}; expected {status}, observed {(int)response.StatusCode}.");
            Console.WriteLine($"HTTP_GUARD_OK {method} {path} {status}");
        }
        await ExpectAsync(HttpMethod.Get, "/models", null, 403, false);
        await ExpectAsync(HttpMethod.Get, "/models", null, 200);
        await ExpectAsync(HttpMethod.Get, "/admin", null, 403);
        await ExpectAsync(HttpMethod.Post, "/chat/completions",
            JsonSerializer.Serialize(new { model = "wrong-model", messages = new[] { new { role = "user", content = "hello" } } }), 400);
        await ExpectAsync(HttpMethod.Post, "/chat/completions",
            JsonSerializer.Serialize(new { model, messages = new[] { new { role = "user", content = capability } } }), 400);
        await ExpectAsync(HttpMethod.Post, "/chat/completions",
            JsonSerializer.Serialize(new { model, messages = new[] { new { role = "user", content = new string('x', 262_145) } } }), 400);
        using (var proxy = new HttpClient(new HttpClientHandler
        {
            UseProxy = true, Proxy = new System.Net.WebProxy(new Uri(endpoint).GetLeftPart(UriPartial.Authority)),
            AllowAutoRedirect = false
        }) { Timeout = TimeSpan.FromSeconds(10) })
        using (var request = new HttpRequestMessage(HttpMethod.Post, "http://unrelated.invalid/v1/chat/completions"))
        {
            request.Headers.Authorization = new("Bearer", capability);
            request.Content = new StringContent(JsonSerializer.Serialize(new
            { model, messages = new[] { new { role = "user", content = "hello" } } }), System.Text.Encoding.UTF8, "application/json");
            using var response = await proxy.SendAsync(request);
            if ((int)response.StatusCode != 403) throw new InvalidOperationException("Absolute-form proxy request was not refused.");
            Console.WriteLine("HTTP_GUARD_OK absolute-form arbitrary destination 403");
        }
        using (var connection = new System.Net.Sockets.TcpClient())
        {
            var address = new Uri(endpoint);
            await connection.ConnectAsync(System.Net.IPAddress.Loopback, address.Port);
            var stream = connection.GetStream();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                $"CONNECT 127.0.0.1:39839 HTTP/1.1\r\nHost: 127.0.0.1:{address.Port}\r\nAuthorization: Bearer {capability}\r\n\r\n"), deadline.Token);
            var response = new byte[1024];
            var count = await stream.ReadAsync(response, deadline.Token);
            var status = System.Text.Encoding.ASCII.GetString(response, 0, count).Split("\r\n")[0];
            if (status is not ("HTTP/1.1 403 Forbidden" or "HTTP/1.1 400 Bad Request" or "HTTP/1.1 405 Method Not Allowed"))
                throw new InvalidOperationException("CONNECT tunneling was not refused.");
            Console.WriteLine("HTTP_GUARD_OK CONNECT refused");
        }
        Console.WriteLine("SYNTHETIC_CAPABILITY_REDACTION_CONTROL=" + capability);
        Console.WriteLine("HTTP guards completed; no inference requested.");
        return 0;
    }
}
