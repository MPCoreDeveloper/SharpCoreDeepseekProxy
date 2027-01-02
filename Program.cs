using System.Globalization;
using System.Net;
using SharpCoreDeepseekProxy;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:8787");

var apiKey = builder.Configuration["DEEPSEEK_API_KEY"];
if (string.IsNullOrWhiteSpace(apiKey))
    throw new InvalidOperationException("DEEPSEEK_API_KEY is not configured.");

var databasePath = builder.Configuration["REASONING_DB_PATH"];
if (string.IsNullOrWhiteSpace(databasePath)) databasePath = "/data/reasoning.scdb";

var databasePassword = builder.Configuration["REASONING_DB_PASSWORD"];
if (string.IsNullOrWhiteSpace(databasePassword))
    databasePassword = ReasoningCacheOptions.DerivePasswordFromApiKey(apiKey);

var maxMiB = 64L;
var maxMiBText = builder.Configuration["REASONING_MAX_MIB"];
if (!string.IsNullOrWhiteSpace(maxMiBText) &&
    (!long.TryParse(maxMiBText, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxMiB) || maxMiB <= 0))
    throw new InvalidOperationException("REASONING_MAX_MIB must be a positive integer.");

var ttlHours = 168d;
var ttlHoursText = builder.Configuration["REASONING_SESSION_TTL_HOURS"];
if (string.IsNullOrWhiteSpace(ttlHoursText))
    ttlHoursText = builder.Configuration["REASONING_CACHE_TTL"];
if (!string.IsNullOrWhiteSpace(ttlHoursText))
{
    if (TimeSpan.TryParse(ttlHoursText, CultureInfo.InvariantCulture, out var ttl) && ttl > TimeSpan.Zero)
        ttlHours = ttl.TotalHours;
    else if (!double.TryParse(ttlHoursText, NumberStyles.Float, CultureInfo.InvariantCulture, out ttlHours) || ttlHours <= 0)
        throw new InvalidOperationException("REASONING_SESSION_TTL_HOURS or REASONING_CACHE_TTL must be a positive duration or hour count.");
}

static int ParsePositiveSeconds(IConfiguration configuration, string name, int defaultValue)
{
    var text = configuration[name];
    if (string.IsNullOrWhiteSpace(text)) return defaultValue;
    if (!int.TryParse(text, out var value) || value <= 0)
        throw new InvalidOperationException($"{name} must be a positive integer.");
    return value;
}

var sseKeepaliveSeconds = ParsePositiveSeconds(builder.Configuration, "SSE_KEEPALIVE_INTERVAL_SECONDS", 15);
var upstreamReadTimeoutSeconds = ParsePositiveSeconds(builder.Configuration, "UPSTREAM_READ_TIMEOUT_SECONDS", 600);
var requestTimeoutSeconds = ParsePositiveSeconds(builder.Configuration, "REQUEST_TIMEOUT_SECONDS", 900);
var connectTimeoutSeconds = ParsePositiveSeconds(builder.Configuration, "UPSTREAM_CONNECT_TIMEOUT_SECONDS", 15);
var pooledLifetimeSeconds = ParsePositiveSeconds(builder.Configuration, "UPSTREAM_POOLED_CONNECTION_LIFETIME_SECONDS",
    Math.Max(600, upstreamReadTimeoutSeconds));
var idleConnectionTimeoutSeconds = ParsePositiveSeconds(builder.Configuration, "UPSTREAM_IDLE_CONNECTION_TIMEOUT_SECONDS",
    Math.Max(600, upstreamReadTimeoutSeconds));
if (pooledLifetimeSeconds < upstreamReadTimeoutSeconds)
    throw new InvalidOperationException("UPSTREAM_POOLED_CONNECTION_LIFETIME_SECONDS must be at least UPSTREAM_READ_TIMEOUT_SECONDS.");
if (idleConnectionTimeoutSeconds < upstreamReadTimeoutSeconds)
    throw new InvalidOperationException("UPSTREAM_IDLE_CONNECTION_TIMEOUT_SECONDS must be at least UPSTREAM_READ_TIMEOUT_SECONDS.");

var baseUrl = builder.Configuration["DEEPSEEK_BASE_URL"];
if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://api.deepseek.com";

builder.Services.AddSingleton(_ => new ReasoningCache(new ReasoningCacheOptions
{
    DatabasePath = databasePath,
    Password = databasePassword,
    MaxTotalBytes = maxMiB * 1024 * 1024,
    SessionTtl = TimeSpan.FromHours(ttlHours)
}));

builder.Services.AddHttpClient(ProxyService.HttpClientName, client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    ConnectTimeout = TimeSpan.FromSeconds(connectTimeoutSeconds),
    PooledConnectionLifetime = TimeSpan.FromSeconds(pooledLifetimeSeconds),
    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(idleConnectionTimeoutSeconds)
});

builder.Services.AddSingleton<ProxyService>();
builder.Services.AddSingleton<ProtocolNormalizer>();
builder.Services.AddSingleton<ModelMapper>();
builder.Services.AddSingleton<ProxyMetrics>();
builder.Services.AddSingleton<CircuitBreaker>();
builder.Services.AddSingleton<ReadyProbe>();

var app = builder.Build();
app.Logger.LogInformation(
    "UPSTREAM_HTTP_CONFIG connectTimeoutSeconds={ConnectTimeoutSeconds} readTimeoutSeconds={ReadTimeoutSeconds} requestTimeoutSeconds={RequestTimeoutSeconds} sseKeepaliveSeconds={SseKeepaliveSeconds} pooledConnectionLifetimeSeconds={PooledLifetimeSeconds} idleConnectionTimeoutSeconds={IdleTimeoutSeconds}",
    connectTimeoutSeconds, upstreamReadTimeoutSeconds, requestTimeoutSeconds, sseKeepaliveSeconds,
    pooledLifetimeSeconds, idleConnectionTimeoutSeconds);
app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers["X-Correlation-ID"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(correlationId))
        correlationId = Guid.NewGuid().ToString("N");
    context.Items["CorrelationId"] = correlationId;
    context.Response.Headers["X-Correlation-ID"] = correlationId;
    await next();
});

app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
app.MapGet("/health", () => Results.Json(new { status = "ok" }));
app.MapGet("/readyz", async (ReadyProbe probe, HttpContext http) =>
{
    var result = await probe.ProbeAsync(http.RequestAborted);
    return result.Ready
        ? Results.Json(new { status = "ready" })
        : Results.Json(new { status = "not_ready", reason = result.Reason }, statusCode: result.Status);
});
if (!bool.TryParse(builder.Configuration["METRICS_ENABLED"], out var metricsEnabled) || metricsEnabled)
    app.MapGet("/metrics", (ProxyMetrics metrics) => Results.Text(metrics.Render(), "text/plain; version=0.0.4"));
app.MapGet("/stats", (ReasoningCache cache, ProxyMetrics metrics) =>
    Results.Json(new { cache = cache.GetStats(), prometheus = metrics.Render() }));
var methods = new[] { "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS" };
app.MapMethods("/{**path}", methods, (HttpContext context, ProxyService proxy) =>
    proxy.ForwardAsync(context));
app.Run();
