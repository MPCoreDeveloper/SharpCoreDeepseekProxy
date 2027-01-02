using System.Security.Cryptography;
using System.Text;

namespace SharpCoreDeepseekProxy;

public enum ReasoningProtocol
{
    OpenAI,
    Anthropic
}

public sealed record ReasoningCacheOptions
{
    public required string DatabasePath { get; init; }
    public required string Password { get; init; }
    public long MaxTotalBytes { get; init; } = 64 * 1024 * 1024;
    public int MaxItems { get; init; } = 10_000;
    public TimeSpan SessionTtl { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan TouchInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public TimeSpan MaintenanceInterval { get; init; } = TimeSpan.FromMinutes(5);

    public static string DerivePasswordFromApiKey(string apiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var material = Encoding.UTF8.GetBytes("SharpCoreDeepseekProxy:reasoning-cache:v1\0" + apiKey);
        return Convert.ToHexString(SHA256.HashData(material));
    }
}

public sealed record ReasoningRestoreResult(int Restored, int CacheMisses);

public sealed record ReasoningCacheStats(
    int Sessions,
    long TotalBytes,
    long MaxBytes,
    long Entries,
    int MaxItems,
    long Restored,
    long CacheMisses,
    long EvictedSessions,
    long ExpiredSessions);
