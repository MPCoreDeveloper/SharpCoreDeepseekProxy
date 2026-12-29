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
if (!string.IsNullOrWhiteSpace(ttlHoursText) &&
    (!double.TryParse(ttlHoursText, NumberStyles.Float, CultureInfo.InvariantCulture, out ttlHours) || ttlHours <= 0))
    throw new InvalidOperationException("REASONING_SESSION_TTL_HOURS must be a positive number.");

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
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    ConnectTimeout = TimeSpan.FromSeconds(15),
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
});

builder.Services.AddSingleton<ProxyService>();

var app = builder.Build();
app.MapGet("/health", () => Results.Json(new { status = "ok" }));
app.MapGet("/stats", (ReasoningCache cache) => Results.Json(cache.GetStats()));
var methods = new[] { "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS" };
app.MapMethods("/{**path}", methods, (HttpContext context, ProxyService proxy) =>
    proxy.ForwardAsync(context));
app.Run();
