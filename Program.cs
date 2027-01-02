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

var ttlHours = 24d;
var ttlHoursText = builder.Configuration["REASONING_SESSION_TTL_HOURS"];
if (string.IsNullOrWhiteSpace(ttlHoursText))
    ttlHoursText = builder.Configuration["REASONING_CACHE_TTL"];
if (!string.IsNullOrWhiteSpace(ttlHoursText))
    ttlHours = ParseTtlHours(ttlHoursText);

var maxItems = 10_000;
var maxItemsText = builder.Configuration["REASONING_CACHE_MAX_ITEMS"];
if (!string.IsNullOrWhiteSpace(maxItemsText) &&
    (!int.TryParse(maxItemsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxItems) || maxItems <= 0))
    throw new InvalidOperationException("REASONING_CACHE_MAX_ITEMS must be a positive integer.");

ReasoningBackfill.ParseFallbackMode(builder.Configuration["REASONING_FALLBACK_MODE"]);

var timeoutSeconds = 120;
if (!string.IsNullOrWhiteSpace(builder.Configuration["UPSTREAM_TIMEOUT_SECONDS"]) &&
    (!int.TryParse(builder.Configuration["UPSTREAM_TIMEOUT_SECONDS"], out timeoutSeconds) || timeoutSeconds <= 0))
    throw new InvalidOperationException("UPSTREAM_TIMEOUT_SECONDS must be a positive integer.");

var baseUrl = builder.Configuration["DEEPSEEK_BASE_URL"];
if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://api.deepseek.com";

builder.Services.AddSingleton(sp => new ReasoningCache(new ReasoningCacheOptions
{
    DatabasePath = databasePath,
    Password = databasePassword,
    MaxTotalBytes = maxMiB * 1024 * 1024,
    MaxItems = maxItems,
    SessionTtl = TimeSpan.FromHours(ttlHours)
}, sp.GetRequiredService<ILogger<ReasoningCache>>()));
builder.Services.AddHostedService<ReasoningCacheSweeper>();

builder.Services.AddHttpClient(ProxyService.HttpClientName, client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    ConnectTimeout = TimeSpan.FromSeconds(15),
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
});

builder.Services.AddSingleton<ProxyService>();
builder.Services.AddSingleton<ProtocolNormalizer>();
builder.Services.AddSingleton<ModelMapper>();
builder.Services.AddSingleton<ProxyMetrics>();
builder.Services.AddSingleton<CircuitBreaker>();
builder.Services.AddSingleton<ReadyProbe>();

var app = builder.Build();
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

static double ParseTtlHours(string text)
{
    var trimmed = text.Trim();

    if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) && hours > 0)
        return hours;

    var suffix = char.ToLowerInvariant(trimmed[^1]);
    if (suffix is 'h' or 'd' or 'm' or 's')
    {
        if (!double.TryParse(trimmed[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) ||
            amount <= 0)
            throw InvalidTtl();
        return suffix switch
        {
            'h' => amount,
            'd' => amount * 24,
            'm' => amount / 60,
            's' => amount / 3600,
            _ => throw InvalidTtl()
        };
    }

    if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out var ttl))
    {
        if (ttl <= TimeSpan.Zero) throw InvalidTtl();
        return ttl.TotalHours;
    }

    throw InvalidTtl();

    static InvalidOperationException InvalidTtl() =>
        new("REASONING_SESSION_TTL_HOURS or REASONING_CACHE_TTL must be a positive duration (for example 24h) or hour count.");
}
