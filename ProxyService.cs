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
    private readonly int _upstreamReadTimeoutSeconds;
    private readonly int _requestTimeoutSeconds;
    private readonly int _sseKeepaliveSeconds;
    private readonly bool _internalRetryEnabled;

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
        var baseUrl = configuration["DEEPSEEK_BASE_URL"];
        _upstreamBase = new Uri(string.IsNullOrWhiteSpace(baseUrl) ? "https://api.deepseek.com/" : baseUrl.TrimEnd('/') + "/");
        _upstreamReadTimeoutSeconds = ParsePositiveSeconds(configuration["UPSTREAM_READ_TIMEOUT_SECONDS"],
            ParsePositiveSeconds(configuration["UPSTREAM_TIMEOUT_SECONDS"], 600));
        _requestTimeoutSeconds = ParsePositiveSeconds(configuration["REQUEST_TIMEOUT_SECONDS"], 900);
        _sseKeepaliveSeconds = ParsePositiveSeconds(configuration["SSE_KEEPALIVE_INTERVAL_SECONDS"], 15);
        bool.TryParse(configuration["PROXY_INTERNAL_RETRY_ENABLED"], out var internalRetryEnabled);
        _internalRetryEnabled = internalRetryEnabled;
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
            if (json is JsonObject normalized && normalized["model"] is JsonValue modelValue &&
                modelValue.TryGetValue<string>(out var model))
                normalized["model"] = _modelMapper.Map(model, correlationId);
            var protocol = anthropic ? ReasoningProtocol.Anthropic : ReasoningProtocol.OpenAI;
            var restoration = _cache.Restore(json, sessionId, protocol);
            _metrics.RecordCache(restoration.Restored > 0);
            if (restoration.CacheMisses > 0)
            {
                _logger.LogWarning(
                    "REASONING_MISSING Reasoning cache missed {Count} assistant message(s) in session {Session}; correlationId={CorrelationId}; leaving them unchanged.",
                    restoration.CacheMisses, ShortSession(sessionId), correlationId);
                _metrics.RecordError("REASONING_MISSING");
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
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        requestTimeout.CancelAfter(TimeSpan.FromSeconds(_requestTimeoutSeconds));
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(requestTimeout.Token);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(_upstreamReadTimeoutSeconds));
        var stage = "connecting";
        var requestSent = Stopwatch.StartNew();
        var bytesReceived = 0L;
        var chunkCount = 0L;
        var keepaliveCount = 0L;
        var lastChunk = Stopwatch.StartNew();
        TimeSpan? timeToFirstByte = null;
        var outputGate = new SemaphoreSlim(1, 1);
        HttpResponseMessage? upstream = null;
        SseSanitizer? sanitizer = null;
        var streamTruncated = false;
        Task? keepaliveTask = null;
        using var keepaliveStop = new CancellationTokenSource();
        try
        {
            if (_circuitBreaker.IsOpen)
            {
                _metrics.RecordError("UPSTREAM_CIRCUIT_OPEN");
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.ContentType = "application/json; charset=utf-8";
                await JsonSerializer.SerializeAsync(context.Response.Body,
                    new { error = "The upstream circuit breaker is open; DeepSeek was unstable and retries are cooling down." },
                    cancellationToken: context.RequestAborted);
                return;
            }

            stage = "connecting";
            upstream = await SendWithOptionalRetryAsync(client, outgoing, requestTimeout.Token,
                _internalRetryEnabled);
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
            await using var stream = await upstream.Content.ReadAsStreamAsync(requestTimeout.Token);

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
            keepaliveTask = eventStream
                ? Task.Run(async () =>
                {
                    while (!keepaliveStop.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(_sseKeepaliveSeconds), keepaliveStop.Token);
                        await outputGate.WaitAsync(keepaliveStop.Token);
                        try
                        {
                            var idleSeconds = lastChunk.Elapsed.TotalSeconds;
                            if (idleSeconds >= _sseKeepaliveSeconds)
                            {
                                await context.Response.Body.WriteAsync(
                                    Encoding.UTF8.GetBytes(": keepalive\n\n"),
                                    keepaliveStop.Token);
                                await context.Response.Body.FlushAsync(keepaliveStop.Token);
                                keepaliveCount++;
                                _metrics.RecordKeepalive();
                                _logger.LogInformation(
                                    "SSE_KEEPALIVE_SENT correlationId={CorrelationId} keepaliveCount={KeepaliveCount}",
                                    correlationId, keepaliveCount);
                            }
                        }
                        finally { outputGate.Release(); }
                    }
                })
                : null;

            while ((read = await stream.ReadAsync(buffer, readTimeout.Token)) > 0)
            {
                bytesReceived += read;
                chunkCount++;
                lastChunk.Restart();
                readTimeout.CancelAfter(TimeSpan.FromSeconds(_upstreamReadTimeoutSeconds));
                if (timeToFirstByte is null)
                {
                    timeToFirstByte = requestSent.Elapsed;
                    stage = "streaming";
                    _metrics.RecordFirstByte(timeToFirstByte.Value);
                }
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
                var output = sanitizer?.Push(buffer.AsSpan(0, read));
                await outputGate.WaitAsync(requestTimeout.Token);
                try
                {
                    if (output is { Length: > 0 })
                        await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(output),
                            requestTimeout.Token);
                    else if (sanitizer is null)
                        await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), requestTimeout.Token);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                }
                finally { outputGate.Release(); }
            }

            collector?.Complete();
            if (sanitizer is not null)
            {
                if (!sanitizer.MessageStopSeen)
                {
                    streamTruncated = true;
                    _circuitBreaker.RecordTruncation();
                }
                var terminal = sanitizer.Complete(upstreamTruncated: streamTruncated);
                if (terminal.Length > 0)
                {
                    await outputGate.WaitAsync(requestTimeout.Token);
                    try
                    {
                        await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(terminal),
                            requestTimeout.Token);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                    }
                    finally { outputGate.Release(); }
                }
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
            var elapsed = stopwatch.Elapsed;
            if (requestTimeout.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
            {
                stage = readTimeout.IsCancellationRequested && timeToFirstByte is not null
                    ? "streaming" : timeToFirstByte is null ? "waiting-first-byte" : "streaming";
                _metrics.RecordError("REQUEST_TIMEOUT_EXCEEDED");
                _logger.LogError(exception,
                    "REQUEST_TIMEOUT_EXCEEDED correlationId={CorrelationId} elapsedMs={ElapsedMs} stage={Stage}",
                    correlationId, elapsed.TotalMilliseconds, stage);
                if (!context.Response.HasStarted)
                    await WriteError(context, StatusCodes.Status504GatewayTimeout,
                        "The upstream request exceeded the proxy wall-clock timeout.");
            }
            else
            {
                _metrics.RecordError("UPSTREAM_READ_TIMEOUT");
                _logger.LogError(exception,
                    "UPSTREAM_READ_TIMEOUT correlationId={CorrelationId} elapsedMs={ElapsedMs} stage={Stage}",
                    correlationId, elapsed.TotalMilliseconds, stage);
            }
            _circuitBreaker.RecordTruncation();
        }
        catch (HttpRequestException exception)
        {
            streamTruncated = context.Response.HasStarted;
            if (streamTruncated)
            {
                _circuitBreaker.RecordTruncation();
                _metrics.RecordError("STREAM_TRUNCATED_UPSTREAM");
            }
            else
            {
                _metrics.RecordError("UPSTREAM_UNREACHABLE");
                _logger.LogError(exception, "UPSTREAM_UNREACHABLE Could not reach the DeepSeek API correlationId={CorrelationId}", correlationId);
            }
            if (!context.Response.HasStarted)
                await WriteError(context, StatusCodes.Status502BadGateway,
                    "Could not reach the DeepSeek API.");
        }
        finally
        {
            keepaliveStop.Cancel();
            if (keepaliveTask is not null)
            {
                try { await keepaliveTask.WaitAsync(TimeSpan.FromSeconds(1)); }
                catch (OperationCanceledException) { }
                catch (TimeoutException) { }
            }
            if (streamTruncated && sanitizer is not null)
            {
                var terminal = sanitizer.Complete(upstreamTruncated: true,
                    "Upstream stream was cut off before message_stop");
                if (terminal.Length > 0)
                {
                    await outputGate.WaitAsync();
                    try
                    {
                        await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(terminal),
                            context.RequestAborted);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                    }
                    finally { outputGate.Release(); }
                }
                _metrics.RecordStreamTruncated();
                _metrics.RecordError("STREAM_TRUNCATED_UPSTREAM");
                _logger.LogWarning(
                    "STREAM_TRUNCATED_UPSTREAM correlationId={CorrelationId} bytesReceived={BytesReceived} chunkCount={ChunkCount} timeSinceLastChunkMs={TimeSinceLastChunkMs}",
                    correlationId, bytesReceived, chunkCount, lastChunk.Elapsed.TotalMilliseconds);
            }
            var totalStreamDuration = stopwatch.Elapsed;
            _metrics.RecordStream(totalStreamDuration, chunkCount);
            _logger.LogInformation(
                "STREAM_METRICS correlationId={CorrelationId} timeToFirstByteMs={TimeToFirstByteMs} totalStreamDurationMs={TotalStreamDurationMs} chunkCount={ChunkCount} keepaliveCount={KeepaliveCount}",
                correlationId, timeToFirstByte?.TotalMilliseconds ?? -1,
                totalStreamDuration.TotalMilliseconds, chunkCount, keepaliveCount);
            _metrics.RecordRequest(context.Response.StatusCode == 0 ? 200 : context.Response.StatusCode, stopwatch.Elapsed);
            upstream?.Dispose();
        }
    }

    private static bool IsAnthropicPath(PathString path) =>
        path.Value?.Contains("/anthropic/", StringComparison.OrdinalIgnoreCase) == true;

    private static string ShortSession(string sessionId) =>
        sessionId.Length <= 8 ? sessionId : sessionId[..8];

    private static async Task<HttpResponseMessage> SendWithOptionalRetryAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken,
        bool internalRetryEnabled)
    {
        if (!internalRetryEnabled)
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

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

    private static int ParsePositiveSeconds(string? text, int defaultValue) =>
        int.TryParse(text, out var value) && value > 0 ? value : defaultValue;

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
