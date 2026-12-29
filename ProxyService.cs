using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpCoreDeepseekProxy;

public sealed class ProxyService
{
    public const string HttpClientName = "DeepSeek";
    private const int MaxRequestBytes = 16 * 1024 * 1024;
    private const int MaxResponseCaptureBytes = 16 * 1024 * 1024;
    private static readonly Uri UpstreamBase = new("https://api.deepseek.com");
    private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Content-Length", "Host", "Keep-Alive", "Proxy-Authenticate",
        "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade"
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ReasoningCache _cache;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ProxyService> _logger;

    public ProxyService(
        IHttpClientFactory httpClientFactory,
        ReasoningCache cache,
        IConfiguration configuration,
        ILogger<ProxyService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task ForwardAsync(HttpContext context)
    {
        var apiKey = _configuration["DEEPSEEK_API_KEY"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            await WriteError(context, StatusCodes.Status500InternalServerError,
                "DEEPSEEK_API_KEY is not configured.");
            return;
        }

        byte[] body;
        try { body = await ReadBody(context.Request, context.RequestAborted); }
        catch (RequestTooLargeException)
        {
            await WriteError(context, StatusCodes.Status413PayloadTooLarge,
                "Request body exceeds the 16 MiB limit.");
            return;
        }

        var anthropic = IsAnthropicPath(context.Request.Path);
        var conversationHeader = context.Request.Headers[SessionIdentity.HeaderName].ToString();
        var sessionId = SessionIdentity.Resolve(conversationHeader, null);
        if (HttpMethods.IsPost(context.Request.Method) && body.Length > 0 &&
            (context.Request.ContentType ?? "").Contains(
                "application/json", StringComparison.OrdinalIgnoreCase))
        {
            JsonNode? json;
            try
            {
                json = JsonNode.Parse(body);
            }
            catch (JsonException)
            {
                await WriteError(context, StatusCodes.Status400BadRequest,
                    "Invalid JSON request body.");
                return;
            }

            sessionId = SessionIdentity.Resolve(conversationHeader, json);
            var protocol = anthropic ? ReasoningProtocol.Anthropic : ReasoningProtocol.OpenAI;
            var restoration = _cache.Restore(json, sessionId, protocol);
            if (restoration.CacheMisses > 0)
            {
                _logger.LogWarning(
                    "Reasoning cache missed {Count} assistant message(s) in session {Session} for a request with tools; leaving them unchanged so DeepSeek can attempt recovery.",
                    restoration.CacheMisses, ShortSession(sessionId));
            }
            if (restoration.Restored > 0)
                body = Encoding.UTF8.GetBytes(json?.ToJsonString() ?? "null");
        }

        var escapedPath = context.Request.Path.ToUriComponent();
        if (string.IsNullOrEmpty(escapedPath)) escapedPath = "/";
        escapedPath = "/" + escapedPath.TrimStart('/');
        var target = new Uri(UpstreamBase,
            escapedPath + context.Request.QueryString.ToString());
        using var outgoing = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
        if (context.Request.Method is not "GET" and not "HEAD")
            outgoing.Content = new ByteArrayContent(body);
        CopyRequestHeaders(context.Request, outgoing);

        outgoing.Headers.Remove("Authorization");
        outgoing.Headers.Remove("x-api-key");
        if (anthropic) outgoing.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        else outgoing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var client = _httpClientFactory.CreateClient(HttpClientName);
        try
        {
            using var upstream = await client.SendAsync(outgoing,
                HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            context.Response.StatusCode = (int)upstream.StatusCode;
            CopyResponseHeaders(upstream, context.Response);
            await using var stream = await upstream.Content.ReadAsStreamAsync(context.RequestAborted);

            var eventStream = upstream.Content.Headers.ContentType?.MediaType?
                .Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;
            var collector = eventStream ? new SseCollector(_cache, sessionId) : null;
            var captureJson = !eventStream &&
                upstream.Content.Headers.ContentType?.MediaType?
                    .Equals("application/json", StringComparison.OrdinalIgnoreCase) == true;
            using var capture = new MemoryStream();
            var capturedBytes = 0;
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                collector?.Push(buffer.AsSpan(0, read));
                if (captureJson)
                {
                    capturedBytes += read;
                    if (capturedBytes <= MaxResponseCaptureBytes)
                        capture.Write(buffer, 0, read);
                    else
                    {
                        captureJson = false;
                        capture.SetLength(0);
                        _logger.LogWarning("DeepSeek response exceeded the cache-capture limit; reasoning was not cached.");
                    }
                }
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read),
                    context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }

            collector?.Complete();
            if (captureJson && capture.Length > 0)
            {
                try { _cache.CaptureResponse(JsonNode.Parse(capture.ToArray()), sessionId); }
                catch (JsonException)
                {
                    _logger.LogWarning("Could not parse the DeepSeek JSON response for caching.");
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            _logger.LogDebug("Client disconnected while waiting for the DeepSeek API.");
        }
        catch (OperationCanceledException exception)
        {
            _logger.LogError(exception, "Timed out connecting to the DeepSeek API.");
            if (!context.Response.HasStarted)
                await WriteError(context, StatusCodes.Status504GatewayTimeout,
                    "Timed out connecting to the DeepSeek API.");
        }
        catch (HttpRequestException exception)
        {
            _logger.LogError(exception, "Could not reach the DeepSeek API.");
            if (!context.Response.HasStarted)
                await WriteError(context, StatusCodes.Status502BadGateway,
                    "Could not reach the DeepSeek API.");
        }
    }

    private static bool IsAnthropicPath(PathString path) =>
        path.Value?.Contains("/anthropic/", StringComparison.OrdinalIgnoreCase) == true;

    private static string ShortSession(string sessionId) =>
        sessionId.Length <= 8 ? sessionId : sessionId[..8];

    private static async Task<byte[]> ReadBody(HttpRequest request, CancellationToken token)
    {
        await using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + read > MaxRequestBytes) throw new RequestTooLargeException();
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        return output.ToArray();
    }

    private static void CopyRequestHeaders(HttpRequest source, HttpRequestMessage target)
    {
        var connectionHeaders = source.Headers["Connection"]
            .SelectMany(value => value?.Split(',', StringSplitOptions.TrimEntries) ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var header in source.Headers)
        {
            if (HopHeaders.Contains(header.Key) || connectionHeaders.Contains(header.Key) ||
                header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals(SessionIdentity.HeaderName, StringComparison.OrdinalIgnoreCase)) continue;

            if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                target.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            else
                target.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }
    }

    private static void CopyResponseHeaders(HttpResponseMessage source, HttpResponse target)
    {
        var connectionHeaders = source.Headers.Connection
            .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var header in source.Headers)
            if (!HopHeaders.Contains(header.Key) && !connectionHeaders.Contains(header.Key))
                target.Headers[header.Key] = header.Value.ToArray();
        foreach (var header in source.Content.Headers)
            if (!HopHeaders.Contains(header.Key) &&
                !header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) &&
                !connectionHeaders.Contains(header.Key))
                target.Headers[header.Key] = header.Value.ToArray();
        target.Headers.Remove("transfer-encoding");
        target.Headers.Remove("content-length");
    }

    private static async Task WriteError(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(context.Response.Body, new { error = message },
            cancellationToken: context.RequestAborted);
    }

    private sealed class RequestTooLargeException : Exception { }
}
