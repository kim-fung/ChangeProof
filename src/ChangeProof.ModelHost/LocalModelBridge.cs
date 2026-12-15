using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChangeProof.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ChangeProof.Execution.Windows;

public sealed class LocalModelBridge : ILocalModelBridge, IAsyncDisposable
{
    public const string CapabilityEnvironmentVariable = TrustedModelPeer.CapabilityEnvironmentVariable;
    private const int MaximumRequestBytes = 262_144;
    private const int MaximumResponseBytes = 1_048_576;
    private readonly string capability = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly HttpClient upstream;
    private readonly Uri completionEndpoint;
    private readonly SemaphoreSlim completion = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private WebApplication? application;
    private int stopped;
    private int failures;
    private int completions;
    private int rejections;
    private int admitted;
    private bool prepared;
    private CopilotEditScope? editScope;
    private CopilotEditDataBoundary? editData;

    private LocalModelBridge(HttpClient upstream, Uri endpoint, string model, string packageFamily,
        string profileParentDirectory)
    {
        this.upstream = upstream;
        completionEndpoint = new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/chat/completions");
        Model = model;
        PackageFamilyName = packageFamily;
        ProfileRoot = Path.Combine(profileParentDirectory, "ChangeProof-agent-" + Guid.NewGuid().ToString("N"));
    }

    public Uri Endpoint { get; private set; } = null!;
    public string Model { get; }
    public string PackageFamilyName { get; }
    public string ProfileRoot { get; }
    public int CompletedCompletions => Volatile.Read(ref completions);
    public int FailedRequests => Volatile.Read(ref failures);
    public int RejectedRequests => Volatile.Read(ref rejections);
    internal bool IsActive => Volatile.Read(ref stopped) == 0 && application is not null;
    bool ILocalModelBridge.IsActive => IsActive;

    public static async Task<LocalModelBridge> StartAsync(Uri upstreamV1Endpoint, string selectedModel,
        CancellationToken cancellationToken = default, string? profileParentDirectory = null)
    {
        if (!upstreamV1Endpoint.IsAbsoluteUri || upstreamV1Endpoint.Scheme != "http" ||
            !IPAddress.TryParse(upstreamV1Endpoint.Host, out var address) || !IPAddress.IsLoopback(address) ||
            upstreamV1Endpoint.AbsolutePath.TrimEnd('/') != "/v1" ||
            upstreamV1Endpoint.Query.Length != 0 || upstreamV1Endpoint.Fragment.Length != 0 ||
            upstreamV1Endpoint.UserInfo.Length != 0)
            throw new ExecutionRefusedException("The selected model service must be an explicit numeric HTTP loopback /v1 endpoint.");
        if (string.IsNullOrWhiteSpace(selectedModel) || selectedModel.Length > 256 || selectedModel.Any(char.IsControl))
            throw new ArgumentException("Select a valid local model identifier.", nameof(selectedModel));
        var profileParent = profileParentDirectory ?? Path.GetTempPath();
        if (!Path.IsPathFullyQualified(profileParent))
            throw new ExecutionRefusedException("The temporary profile parent must be an explicit absolute path.");
        profileParent = Path.GetFullPath(profileParent);
        if (!Directory.Exists(profileParent)) throw new DirectoryNotFoundException("The selected temporary profile parent does not exist.");
        var family = TrustedModelPeer.ReadCurrentPackageFamily();
        var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
        }) { Timeout = Timeout.InfiniteTimeSpan };
        LocalModelBridge? bridge = null;
        try
        {
            using var metadataDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            metadataDeadline.CancelAfter(TimeSpan.FromSeconds(10));
            using var metadata = await client.GetAsync(
                new Uri(upstreamV1Endpoint.AbsoluteUri.TrimEnd('/') + "/models"),
                HttpCompletionOption.ResponseHeadersRead, metadataDeadline.Token);
            if (metadata.StatusCode != HttpStatusCode.OK)
                throw new ExecutionRefusedException("The selected local model service did not return model metadata.");
            await using var metadataStream = await metadata.Content.ReadAsStreamAsync(metadataDeadline.Token);
            using var models = JsonDocument.Parse(await ReadBoundedAsync(metadataStream, MaximumRequestBytes, metadataDeadline.Token));
            if (!models.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
                !data.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) &&
                    id.ValueKind == JsonValueKind.String && id.GetString() == selectedModel))
                throw new ExecutionRefusedException("The selected model is not advertised by that loopback service.");
            bridge = new LocalModelBridge(client, upstreamV1Endpoint, selectedModel, family, profileParent);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [], ApplicationName = typeof(LocalModelBridge).Assembly.FullName,
                ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Production"
            });
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection();
            builder.Logging.ClearProviders();
            builder.WebHost.UseSetting(WebHostDefaults.PreventHostingStartupKey, "true");
            builder.WebHost.ConfigureKestrel(server =>
            {
                server.Listen(IPAddress.Loopback, 0);
                server.Limits.MaxRequestBodySize = MaximumRequestBytes;
                server.Limits.MaxRequestHeadersTotalSize = 8192;
                server.Limits.MaxConcurrentConnections = 8;
                server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
                server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(5);
            });
            bridge.application = builder.Build();
            bridge.application.Run(bridge.HandleAsync);
            await bridge.application.StartAsync(cancellationToken);
            var addresses = bridge.application.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses;
            bridge.Endpoint = new Uri((addresses?.Single() ??
                throw new IOException("The model bridge did not publish its bound endpoint.")).TrimEnd('/') + "/v1");
            return bridge;
        }
        catch
        {
            if (bridge is not null) await bridge.DisposeAsync();
            else client.Dispose();
            throw;
        }
    }

    public LaunchRequest PrepareCopilotRequest(LaunchRequest request)
    {
        if (!IsActive || prepared || request.Policy.Mode != ExecutionMode.Enforced ||
            !request.Policy.AllowLocalModel || !request.Policy.AllowIsolatedGui || request.Policy.AllowNetwork)
            throw new ExecutionRefusedException("Copilot model-only preparation requires a fresh bridge and explicitly selected enforced local-model/isolated-GUI policy without broad networking.");
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.WorkingDirectory)) + Path.DirectorySeparatorChar;
        if ((ProfileRoot + Path.DirectorySeparatorChar).StartsWith(workspace, StringComparison.OrdinalIgnoreCase))
            throw new ExecutionRefusedException("The disposable agent profile must be outside the workspace.");
        prepared = true;
        foreach (var suffix in new[] { ".copilot", "Local", "Roaming", "tmp" })
            Directory.CreateDirectory(Path.Combine(ProfileRoot, suffix));
        return request with
        {
            Arguments =
            [
                "--acp", "--stdio", "--model", Model, "--disable-builtin-mcps", "--disable-client-telemetry", "--no-auto-update",
                "--no-custom-instructions", "--no-eager-powershell-resolution",
                "--available-tools", "view", "--deny-tool", "view", "--deny-tool", "read"
            ],
            Environment = new Dictionary<string, string>
            {
                ["SYSTEMROOT"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                ["COPILOT_HOME"] = Path.Combine(ProfileRoot, ".copilot"),
                ["USERPROFILE"] = ProfileRoot, ["HOME"] = ProfileRoot,
                ["LOCALAPPDATA"] = Path.Combine(ProfileRoot, "Local"),
                ["APPDATA"] = Path.Combine(ProfileRoot, "Roaming"),
                ["TEMP"] = Path.Combine(ProfileRoot, "tmp"), ["TMP"] = Path.Combine(ProfileRoot, "tmp"),
                ["COPILOT_OFFLINE"] = "true"
            },
            Policy = request.Policy with
            {
                WritablePaths = request.Policy.WritablePaths.Append(ProfileRoot).ToArray()
            }
        };
    }

    public LaunchRequest PrepareCopilotEditRequest(LaunchRequest request, string selectedRelativeFile,
        bool confirmSessionScopedWrite = false, SessionStore? receiptStore = null)
    {
        var scope = CopilotEditScope.Create(request, selectedRelativeFile, confirmSessionScopedWrite);
        try
        {
            var launch = scope.Apply(PrepareCopilotRequest(request), receiptStore);
            editData = new CopilotEditDataBoundary(scope.AbsoluteFile, capability);
            editScope = scope;
            return launch;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    internal TrustedModelPeer ClaimExecution()
    {
        if (!IsActive) throw new ExecutionRefusedException("The selected local-model bridge is no longer active.");
        if (Interlocked.CompareExchange(ref admitted, 1, 0) != 0)
            throw new ExecutionRefusedException("A model bridge is restricted to one execution session.");
        return new TrustedModelPeer
        { Endpoint = Endpoint, Model = Model, PackageFamilyName = PackageFamilyName, Capability = capability };
    }

    async Task<ExecutionResult> ILocalModelBridge.ExecuteAsync(LaunchRequest request, string? denialOutputDirectory,
        Func<EvidenceEvent, Task> onEvent, TextReader? input, CancellationToken cancellationToken)
    {
        if (request.Policy.Mode != ExecutionMode.Enforced || !request.Policy.AllowLocalModel || request.Policy.AllowNetwork)
            throw new ExecutionRefusedException("The selected model-only bridge requires explicitly enforced execution without broad networking.");
        editScope?.ValidateExecution(request);
        if (editScope is not null)
            await onEvent(ExecutionSupport.Event("agent.permissionScope", "ChangeProof scoped Copilot profile",
                $"Explicit session-scoped native write permission for {editScope.RelativeFile}; not a one-call approval. " +
                "Workspace parent denied; only the selected existing file and disposable profile are writable. " +
                "ACP permissions and host filesystem/terminal callbacks remain denied. This records consent scope, not an observed file edit."));
        var peer = ClaimExecution();
        try
        {
            var captures = denialOutputDirectory ??
                Path.Combine(Path.GetDirectoryName(ProfileRoot)!, "ChangeProof-captures");
            return await TrustedExecutionHost.ExecuteAsync(request, peer, captures,
                evidence => onEvent(peer.Redact(evidence)), input, cancellationToken);
        }
        finally
        {
            await StopAsync();
            await onEvent(ExecutionSupport.Event("localmodel.usage", "ChangeProof.LocalModelBridge",
                $"Selected local text completion requests completed: {CompletedCompletions}; rejected: {RejectedRequests}; failed: {FailedRequests}. Session listener stopped; request content and session capability were not logged."));
            if (editData is not null)
            {
                var evidence = editData.ProtocolEvidence;
                await onEvent(ExecutionSupport.Event("localmodel.edit", "ChangeProof.LocalModelBridge",
                    $"Selected-file proposal validated: {evidence.ProposalValidated}; matching agent-reported tool result received: {evidence.ResultReported}. " +
                    "Neither establishes execution or a file change. Check the workspace and native evidence."));
            }
            if (FailedRequests > 0 || (editScope is not null && RejectedRequests > 0))
                await onEvent(ExecutionSupport.Event("agent.error", "ChangeProof.LocalModelBridge",
                    "Selected local inference failed or was rejected; root exit and end_turn do not establish model/task success."));
        }
    }

    internal EvidenceEvent Redact(EvidenceEvent evidence) => evidence with
    {
        Message = evidence.Message.Replace(capability, "[REDACTED local-model capability]", StringComparison.OrdinalIgnoreCase)
    };

    private async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.Headers.ContainsKey("Origin") || context.Request.QueryString.HasValue ||
            context.Request.Host.Host != "127.0.0.1" || context.Request.Host.Port != Endpoint.Port ||
            context.Features.Get<IHttpRequestFeature>()?.RawTarget is not ("/v1/models" or "/v1/chat/completions") ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()),
                Encoding.UTF8.GetBytes("Bearer " + capability)))
        {
            Interlocked.Increment(ref rejections);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/v1/models")
        {
            await context.Response.WriteAsJsonAsync(new
            {
                @object = "list", data = new[] { new { id = Model, @object = "model", owned_by = "selected-local-only" } }
            }, context.RequestAborted);
            return;
        }
        if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != "/v1/chat/completions" ||
            context.Request.ContentType?.Split(';', 2)[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
        {
            Interlocked.Increment(ref rejections);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!await completion.WaitAsync(0, context.RequestAborted))
        {
            Interlocked.Increment(ref rejections);
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        try
        {
            var bytes = await ReadBoundedAsync(context.Request.Body, MaximumRequestBytes, deadline.Token);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            var payload = editData is null
                ? JsonSerializer.SerializeToElement(NormalizeTextRequest(document.RootElement, Model, capability))
                : editData.NormalizeRequest(document.RootElement, Model, capability);
            using var request = new HttpRequestMessage(HttpMethod.Post, completionEndpoint)
            { Content = JsonContent.Create(payload) };
            using var response = await upstream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (editData is not null)
            {
                var streaming = document.RootElement.TryGetProperty("stream", out var selectedStream) &&
                    selectedStream.ValueKind == JsonValueKind.True;
                await WriteEditorResponseAsync(context.Response, response, editData, streaming, deadline.Token);
                Interlocked.Increment(ref completions);
                return;
            }
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (response.StatusCode != HttpStatusCode.OK || mediaType is not ("application/json" or "text/event-stream"))
                throw new HttpRequestException("The fixed local completion service rejected the request.");
            context.Response.ContentType = mediaType;
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[4096];
            var total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, deadline.Token)) > 0)
            {
                total += read;
                if (total > MaximumResponseBytes) throw new HttpRequestException("Local completion response exceeded its bound.");
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
                await context.Response.Body.FlushAsync(deadline.Token);
            }
            Interlocked.Increment(ref completions);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or BadHttpRequestException)
        {
            Interlocked.Increment(ref rejections);
            if (context.Response.HasStarted) context.Abort();
            else context.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            Interlocked.Increment(ref failures);
            if (context.Response.HasStarted) context.Abort();
            else context.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
        finally { completion.Release(); }
    }

    internal static async Task WriteEditorResponseAsync(HttpResponse downstream, HttpResponseMessage upstreamResponse,
        CopilotEditDataBoundary boundary, bool streaming, CancellationToken cancellationToken)
    {
        if (upstreamResponse.StatusCode != HttpStatusCode.OK ||
            upstreamResponse.Content.Headers.ContentType?.MediaType != "application/json")
            throw new HttpRequestException("The selected editor DATA path requires a successful buffered JSON completion.");
        JsonElement normalized;
        try
        {
            await using var modelBody = await upstreamResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var modelResponse = JsonDocument.Parse(
                await ReadBoundedAsync(modelBody, 131_072, cancellationToken));
            normalized = boundary.NormalizeResponse(modelResponse.RootElement);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            throw new HttpRequestException("The selected model returned disallowed native editor DATA.", error);
        }
        downstream.ContentType = streaming ? "text/event-stream" : "application/json";
        // Validate the entire response before releasing any tool-call bytes.
        await downstream.WriteAsync(streaming ? EncodeEditorEvents(normalized) : normalized.GetRawText(), cancellationToken);
    }

    internal static string EncodeEditorEvents(JsonElement validated)
    {
        var choice = validated.GetProperty("choices")[0];
        var message = choice.GetProperty("message");
        var delta = new Dictionary<string, object?> { ["role"] = "assistant" };
        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            delta["content"] = content.GetString();
        if (message.TryGetProperty("tool_calls", out var calls))
            delta["tool_calls"] = new[]
            {
                new
                {
                    index = 0, id = calls[0].GetProperty("id").GetString(), type = "function",
                    function = calls[0].GetProperty("function")
                }
            };
        string Chunk(object body, string? finish) => "data: " + JsonSerializer.Serialize(new
        {
            id = validated.GetProperty("id").GetString(), @object = "chat.completion.chunk", created = 0,
            model = validated.GetProperty("model").GetString(),
            choices = new[] { new { index = 0, delta = body, finish_reason = finish } }
        }) + "\n\n";
        return Chunk(delta, null) + Chunk(new { }, choice.GetProperty("finish_reason").GetString()) + "data: [DONE]\n\n";
    }

    internal static object NormalizeTextRequest(JsonElement root, string model, string capability)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("model", out var requestedModel) ||
            requestedModel.ValueKind != JsonValueKind.String || requestedModel.GetString() != model ||
            !root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array ||
            messages.GetArrayLength() is < 1 or > 128)
            throw new InvalidDataException("Only bounded text messages for the selected local model are accepted.");
        var text = new List<object>();
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("role", out var role) ||
                role.ValueKind != JsonValueKind.String || role.GetString() is not ("system" or "user" or "assistant") ||
                message.TryGetProperty("tool_calls", out _) || !message.TryGetProperty("content", out var content))
                throw new InvalidDataException("Tool or non-text messages are not accepted.");
            string value;
            if (content.ValueKind == JsonValueKind.String) value = content.GetString()!;
            else if (content.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("type", out var type) ||
                        type.ValueKind != JsonValueKind.String || type.GetString() != "text" || !part.TryGetProperty("text", out var segment) ||
                        segment.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("Remote media and non-text content are not accepted.");
                    parts.Add(segment.GetString()!);
                }
                value = string.Join("\n", parts);
            }
            else throw new InvalidDataException("Message content must be text.");
            if (value.Contains(capability, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The session capability cannot be forwarded to inference.");
            text.Add(new { role = role.GetString(), content = value });
        }
        var stream = root.TryGetProperty("stream", out var streaming) && streaming.ValueKind == JsonValueKind.True;
        return new { model, messages = text, stream, max_tokens = 128, temperature = 0 };
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > maximum) throw new InvalidDataException("Model data exceeded its bound.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    internal async Task StopAsync()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        lifetime.Cancel();
        if (application is not null)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await application.StopAsync(deadline.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            try { await StopAsync(); }
            finally { if (application is not null) await application.DisposeAsync(); }
        }
        finally
        {
            upstream.Dispose();
            editScope?.Dispose();
            if (Directory.Exists(ProfileRoot)) Directory.Delete(ProfileRoot, recursive: true);
        }
    }
}
