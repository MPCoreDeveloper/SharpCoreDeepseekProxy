using System.Text;

namespace SharpCoreDeepseekProxy;

public sealed class ProxyMetrics
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _errors = new(StringComparer.Ordinal);
    private long _cacheHits;
    private long _cacheMisses;
    private long _reasoningCacheHits;
    private long _reasoningCacheMisses;
    private long _reasoningPlaceholdersInjected;
    private long _totalLatencyTicks;
    private long _latencySamples;
    private long _truncatedStreams;

    public void RecordRequest(int status, TimeSpan latency)
    {
        lock (_gate)
        {
            var key = status.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _requests[key] = _requests.GetValueOrDefault(key) + 1;
            _totalLatencyTicks += latency.Ticks;
            _latencySamples++;
        }
    }

    public void RecordError(string category) => lockMethod(_gate, () =>
        _errors[category] = _errors.GetValueOrDefault(category) + 1);

    public void RecordCache(bool hit) => lockMethod(_gate, () =>
    {
        if (hit) _cacheHits++;
        else _cacheMisses++;
    });

    public void RecordReasoningCache(int hits, int misses) => lockMethod(_gate, () =>
    {
        _reasoningCacheHits += hits;
        _reasoningCacheMisses += misses;
    });

    public void RecordPlaceholderInjected() => lockMethod(_gate, () => _reasoningPlaceholdersInjected++);

    public void RecordStreamTruncated() => lockMethod(_gate, () => _truncatedStreams++);

    public string Render()
    {
        var builder = new StringBuilder();
        lock (_gate)
        {
            builder.AppendLine("# HELP proxy_requests_total Upstream requests by HTTP status.");
            builder.AppendLine("# TYPE proxy_requests_total counter");
            foreach (var pair in _requests)
                builder.AppendLine($"proxy_requests_total{{status=\"{pair.Key}\"}} {pair.Value}");

            builder.AppendLine("# HELP proxy_errors_total Proxy errors by category.");
            builder.AppendLine("# TYPE proxy_errors_total counter");
            foreach (var pair in _errors)
                builder.AppendLine($"proxy_errors_total{{category=\"{pair.Key}\"}} {pair.Value}");

            builder.AppendLine("# HELP proxy_reasoning_cache_hits_total Reasoning cache hits.");
            builder.AppendLine("# TYPE proxy_reasoning_cache_hits_total counter");
            builder.AppendLine($"proxy_reasoning_cache_hits_total {_cacheHits}");
            builder.AppendLine("# HELP proxy_reasoning_cache_misses_total Reasoning cache misses.");
            builder.AppendLine("# TYPE proxy_reasoning_cache_misses_total counter");
            builder.AppendLine($"proxy_reasoning_cache_misses_total {_cacheMisses}");
            builder.AppendLine("# HELP reasoning_cache_hits_total Reasoning cache hits per assistant turn.");
            builder.AppendLine("# TYPE reasoning_cache_hits_total counter");
            builder.AppendLine($"reasoning_cache_hits_total {_reasoningCacheHits}");
            builder.AppendLine("# HELP reasoning_cache_misses_total Reasoning cache misses per assistant turn.");
            builder.AppendLine("# TYPE reasoning_cache_misses_total counter");
            builder.AppendLine($"reasoning_cache_misses_total {_reasoningCacheMisses}");
            builder.AppendLine("# HELP reasoning_placeholders_injected_total Placeholder thinking blocks injected on cache miss.");
            builder.AppendLine("# TYPE reasoning_placeholders_injected_total counter");
            builder.AppendLine($"reasoning_placeholders_injected_total {_reasoningPlaceholdersInjected}");
            builder.AppendLine("# HELP proxy_upstream_latency_seconds_average Average upstream latency.");
            builder.AppendLine("# TYPE proxy_upstream_latency_seconds_average gauge");
            var average = _latencySamples == 0 ? 0 : (double)_totalLatencyTicks / _latencySamples / TimeSpan.TicksPerSecond;
            builder.AppendLine($"proxy_upstream_latency_seconds_average {average:R}");
            builder.AppendLine("# HELP proxy_stream_truncated_total Streams terminated by truncation.");
            builder.AppendLine("# TYPE proxy_stream_truncated_total counter");
            builder.AppendLine($"proxy_stream_truncated_total {_truncatedStreams}");
        }
        return builder.ToString();
    }

    private static void lockMethod(object gate, Action action) { lock (gate) action(); }
}
