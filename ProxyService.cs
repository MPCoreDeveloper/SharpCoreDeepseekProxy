using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace SharpCoreDeepseekProxy;

public sealed class ProxyService
{
    public const string HttpClientName = "DeepSeek";
    private const int MaxRequestBytes = 16 * 1024 * 1024;
    private const int MaxResponseCaptureBytes = 16 * 1024 * 1024;
    private readonly Uri _upstreamBase;
    private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Content-Length", "Host", "Keep-Alive", "Proxy-Authenticate",
        "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade"
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ReasoningCache _cache;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ProxyService> _logger;
    private readonly ProtocolNormalizer _normalizer;
    private readonly ModelMapper _modelMapper;
    private readonly ProxyMetrics _metrics;
    private readonly CircuitBreaker _circuitBreaker;
    private readonly ReasoningFallbackMode _fallbackMode;
    private readonly int _timeoutSeconds;

    public ProxyService(
        IHttpClientFactory httpClientFactory,
        ReasoningCache cache,
        IConfiguration configuration,
        ILogger<ProxyService> logger,
        ProtocolNormalizer? normalizer = null,
        ModelMapper? modelMapper = null,
        ProxyMetrics? metrics = null,
        CircuitBreaker? circuitBreaker = null)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _configuration = configuration;
        _logger = logger;
        _normalizer = normalizer ?? new ProtocolNormalizer(configuration);
        _modelMapper = modelMapper ?? new ModelMapper(configuration, NullLogger<ModelMapper>.Instance);
        _metrics = metrics ?? new ProxyMetrics();
        _circuitBreaker = circuitBreaker ?? new CircuitBreaker(configuration);
        _fallbackMode = ReasoningBackfill.ParseFallbackMode(configuration["REASONING_FALLBACK_MODE"]);
        var baseUrl = configuration["DEEPSEEK_BASE_URL"];
        _upstreamBase = new Uri(string.IsNullOrWhiteSpace(baseUrl) ? "https://api.deepseek.com/" : baseUrl.TrimEnd('/') + "/");
        _timeoutSeconds = int.TryParse(configuration["UPSTREAM_TIMEOUT_SECONDS"], out var seconds) && seconds > 0
            ? seconds : 120;
    }

    public async Task ForwardAsync(HttpContext context)
    {
        var correlationId = context.Items["CorrelationId"]?.ToString() ?? Guid.NewGuid().ToString("N");
        var stopwatch = Stopwatch.StartNew();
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
            _normalizer.Normalize(json, anthropic);
            if (json is JsonObject normalized)
            {
                string? model = null;
                if (normalized["model"] is JsonValue modelValue &&
                    modelValue.TryGetValue<string>(out var requestedModel))
                {
                    model = _modelMapper.Map(requestedModel, correlationId);
                    normalized["model"] = model;
                }

                var protocol = anthropic ? ReasoningProtocol.Anthropic : ReasoningProtocol.OpenAI;
                var detected = ReasoningBackfill.DetectMissing(normalized, anthropic, model);
                foreach (var turn in detected)
                {
                    _logger.LogWarning(
                        "REASONING_MISSING_DETECTED Assistant message index={MessageIndex} is missing reasoning in thinking mode (hasToolUse={HasToolUse}, fingerprint={Fingerprint}, session={Session}); correlationId={CorrelationId}",
                        turn.Index, turn.HasToolUse, turn.Fingerprint, ShortSession(sessionId), correlationId);
                    _metrics.RecordError("REASONING_MISSING_DETECTED");
                }

                var restoration = _cache.Restore(normalized, sessionId, protocol, correlationId);
                _metrics.RecordCache(restoration.Restored > 0);
                _metrics.RecordReasoningCache(restoration.Restored, restoration.CacheMisses);
                if (restoration.CacheMisses > 0)
                {
                    _logger.LogWarning(
                        "REASONING_MISSING Reasoning cache missed {Count} assistant message(s) in session {Session}; correlationId={CorrelationId}; fallbackMode={FallbackMode}.",
                        restoration.CacheMisses, ShortSession(sessionId), correlationId, _fallbackMode);
                    _metrics.RecordError("REASONING_MISSING");
                }

                if (detected.Count > 0)
                {
                    var outcome = ReasoningBackfill.ApplyFallback(normalized, anthropic, detected, _fallbackMode);
                    foreach (var turn in outcome.Injected)
                    {
                        _metrics.RecordPlaceholderInjected();
                        _logger.LogWarning(
                            "REASONING_PLACEHOLDER_INJECTED Injected placeholder thinking for assistant message index={MessageIndex} fingerprint={Fingerprint} session={Session}; correlationId={CorrelationId}",
                            turn.Index, turn.Fingerprint, ShortSession(sessionId), correlationId);
                    }
                    foreach (var turn in outcome.Stripped)
                    {
                        _logger.LogWarning(
                            "REASONING_MESSAGE_STRIPPED Removed assistant message index={MessageIndex} fingerprint={Fingerprint} session={Session}; correlationId={CorrelationId}",
                            turn.Index, turn.Fingerprint, ShortSession(sessionId), correlationId);
                    }
                    foreach (var turn in outcome.StripSkippedByToolResults)
                    {
                        _logger.LogWarning(
                            "REASONING_STRIP_SKIPPED Assistant message index={MessageIndex} has dependent tool results; injected a placeholder instead. fingerprint={Fingerprint} session={Session}; correlationId={CorrelationId}",
                            turn.Index, turn.Fingerprint, ShortSession(sessionId), correlationId);
                    }
                    if (outcome.Failed)
                    {
                        _metrics.RecordError("REASONING_FALLBACK_FAILED");
                        _logger.LogError(
                            "REASONING_FALLBACK_FAILED {Error} correlationId={CorrelationId}",
                            outcome.Error, correlationId);
                        await WriteError(context, StatusCodes.Status422UnprocessableEntity,
                            outcome.Error ?? "Reasoning fallback failed.");
                        return;
                    }
                }
            }
            body = Encoding.UTF8.GetBytes(json?.ToJsonString() ?? "null");
        }

        var escapedPath = context.Request.Path.ToUriComponent();
        if (string.IsNullOrEmpty(escapedPath)) escapedPath = "/";
        escapedPath = "/" + escapedPath.TrimStart('/');
        var target = new Uri(_upstreamBase,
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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        HttpResponseMessage? upstream = null;
        SseSanitizer? sanitizer = null;
        var streamTruncated = false;
        try
        {
            if (_circuitBreaker.IsOpen)
            {
                _metrics.RecordError("UPSTREAM_CIRCUIT_OPEN");
                await WriteError(context, StatusCodes.Status503ServiceUnavailable,
                    "The upstream circuit breaker is open.");
                return;
            }

            upstream = await SendWithOptionalRetryAsync(client, outgoing, timeout.Token);
            if ((int)upstream.StatusCode >= 500 || upstream.StatusCode == HttpStatusCode.TooManyRequests)
                _circuitBreaker.RecordFailure();
            else
                _circuitBreaker.RecordSuccess();

            var upstreamRequestId = upstream.Headers.TryGetValues("x-request-id", out var requestIds)
                ? requestIds.FirstOrDefault()
                : upstream.Headers.TryGetValues("request-id", out requestIds) ? requestIds.FirstOrDefault() : null;
            context.Response.Headers["X-Upstream-Request-ID"] = upstreamRequestId ?? "";
            if (upstream.StatusCode == HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("UPSTREAM_403 Copilot/upstream authorization failed correlationId={CorrelationId} upstreamRequestId={UpstreamRequestId}",
                    correlationId, upstreamRequestId);
                _metrics.RecordError("UPSTREAM_403");
            }
            context.Response.StatusCode = (int)upstream.StatusCode;
            CopyResponseHeaders(upstream, context.Response);
            await using var stream = await upstream.Content.ReadAsStreamAsync(timeout.Token);

            var eventStream = upstream.Content.Headers.ContentType?.MediaType?
                .Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;
            var collector = eventStream ? new SseCollector(_cache, sessionId) : null;
            sanitizer = eventStream ? new SseSanitizer() : null;
            var captureJson = !eventStream &&
                upstream.Content.Headers.ContentType?.MediaType?
                    .Equals("application/json", StringComparison.OrdinalIgnoreCase) == true;
            using var capture = new MemoryStream();
            var capturedBytes = 0;
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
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
                var normalized = sanitizer?.Push(buffer.AsSpan(0, read));
                if (normalized is { Length: > 0 })
                    await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(normalized),
                        timeout.Token);
                else if (sanitizer is null)
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }

            collector?.Complete();
            if (sanitizer is not null)
            {
                var terminal = sanitizer.Complete(upstreamTruncated: false);
                if (terminal.Length > 0)
                    await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(terminal), timeout.Token);
            }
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
            _logger.LogDebug("CLIENT_DISCONNECTED correlationId={CorrelationId} upstreamRequestId={UpstreamRequestId}",
                correlationId, upstream?.Headers.TryGetValues("x-request-id", out var ids) == true ? ids.FirstOrDefault() : null);
        }
        catch (OperationCanceledException exception)
        {
            streamTruncated = true;
            _metrics.RecordError("UPSTREAM_TIMEOUT");
            _logger.LogError(exception, "UPSTREAM_TIMEOUT Hard request timeout correlationId={CorrelationId}", correlationId);
            if (!context.Response.HasStarted)
                await WriteError(context, StatusCodes.Status504GatewayTimeout,
                    "Timed out connecting to the DeepSeek API.");
        }
        catch (HttpRequestException exception)
        {
            streamTruncated = context.Response.HasStarted;
            _metrics.RecordError("UPSTREAM_UNREACHABLE");
            _logger.LogError(exception, "UPSTREAM_UNREACHABLE Could not reach the DeepSeek API correlationId={CorrelationId}", correlationId);
            if (!context.Response.HasStarted)
                await WriteError(context, StatusCodes.Status502BadGateway,
                    "Could not reach the DeepSeek API.");
        }
        finally
        {
            if (streamTruncated && sanitizer is not null)
            {
                var terminal = sanitizer.Complete(upstreamTruncated: true);
                if (terminal.Length > 0)
                    await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(terminal));
                await context.Response.Body.FlushAsync();
                _metrics.RecordStreamTruncated();
                _metrics.RecordError("STREAM_TRUNCATED");
                _logger.LogWarning("STREAM_TRUNCATED Emitted clean terminal SSE events correlationId={CorrelationId}", correlationId);
            }
            _metrics.RecordRequest(context.Response.StatusCode == 0 ? 200 : context.Response.StatusCode, stopwatch.Elapsed);
            upstream?.Dispose();
        }
    }

    private static bool IsAnthropicPath(PathString path) =>
        path.Value?.Contains("/anthropic/", StringComparison.OrdinalIgnoreCase) == true;

    private static string ShortSession(string sessionId) =>
        sessionId.Length <= 8 ? sessionId : sessionId[..8];

    private static async Task<HttpResponseMessage> SendWithOptionalRetryAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var response = await client.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (attempt == 2 ||
                !request.Method.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                !request.Method.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                return response;
            if (response.StatusCode is not HttpStatusCode.TooManyRequests &&
                (int)response.StatusCode < 500)
                return response;

            response.Dispose();
            var retryAfter = 200 * (1 << attempt);
            await Task.Delay(retryAfter, cancellationToken);
        }
        throw new InvalidOperationException("Retry loop exited unexpectedly.");
    }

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
