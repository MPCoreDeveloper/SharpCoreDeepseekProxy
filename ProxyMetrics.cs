using System.Text;

namespace SharpCoreDeepseekProxy;

public sealed class ProxyMetrics
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _errors = new(StringComparer.Ordinal);
    private long _cacheHits;
    private long _cacheMisses;
    private long _totalLatencyTicks;
    private long _latencySamples;
    private long _truncatedStreams;
    private long _streamChunks;
    private long _keepalivesSent;
    private readonly SortedDictionary<double, long> _firstByteBuckets = new();
    private readonly SortedDictionary<double, long> _streamDurationBuckets = new();
    private double _firstByteSum;
    private long _firstByteCount;
    private double _streamDurationSum;
    private long _streamDurationCount;

    public ProxyMetrics()
    {
        foreach (var bucket in new[] { 1d, 5d, 15d, 30d, 60d, 120d, 300d, 600d, 900d })
            _firstByteBuckets[bucket] = 0;
        foreach (var bucket in new[] { 1d, 5d, 15d, 30d, 60d, 120d, 300d, 600d, 900d, 1800d })
            _streamDurationBuckets[bucket] = 0;
    }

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

    public void RecordStreamTruncated() => lockMethod(_gate, () => _truncatedStreams++);

    public void RecordFirstByte(TimeSpan latency)
    {
        lock (_gate)
        {
            var seconds = latency.TotalSeconds;
            _firstByteSum += seconds;
            _firstByteCount++;
            foreach (var bucket in _firstByteBuckets.Keys.ToArray())
                if (seconds <= bucket) _firstByteBuckets[bucket]++;
        }
    }

    public void RecordStream(TimeSpan duration, long chunkCount)
    {
        lock (_gate)
        {
            var seconds = duration.TotalSeconds;
            _streamDurationSum += seconds;
            _streamDurationCount++;
            _streamChunks += chunkCount;
            foreach (var bucket in _streamDurationBuckets.Keys.ToArray())
                if (seconds <= bucket) _streamDurationBuckets[bucket]++;
        }
    }

    public void RecordKeepalive() => lockMethod(_gate, () => _keepalivesSent++);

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
            builder.AppendLine("# HELP proxy_upstream_latency_seconds_average Average upstream latency.");
            builder.AppendLine("# TYPE proxy_upstream_latency_seconds_average gauge");
            var average = _latencySamples == 0 ? 0 : (double)_totalLatencyTicks / _latencySamples / TimeSpan.TicksPerSecond;
            builder.AppendLine($"proxy_upstream_latency_seconds_average {average:R}");
            builder.AppendLine("# HELP proxy_stream_truncated_total Streams terminated by truncation.");
            builder.AppendLine("# TYPE proxy_stream_truncated_total counter");
            builder.AppendLine($"proxy_stream_truncated_total {_truncatedStreams}");
            AppendHistogram(builder, "proxy_first_byte_latency_seconds",
                "Time from upstream request send to first upstream byte.", _firstByteBuckets,
                _firstByteSum, _firstByteCount);
            AppendHistogram(builder, "proxy_stream_duration_seconds",
                "Total upstream-to-proxy stream duration.", _streamDurationBuckets,
                _streamDurationSum, _streamDurationCount);
            builder.AppendLine("# HELP proxy_stream_chunks_total Upstream stream chunks received.");
            builder.AppendLine("# TYPE proxy_stream_chunks_total counter");
            builder.AppendLine($"proxy_stream_chunks_total {_streamChunks}");
            builder.AppendLine("# HELP proxy_keepalives_sent_total SSE keepalive comments sent.");
            builder.AppendLine("# TYPE proxy_keepalives_sent_total counter");
            builder.AppendLine($"proxy_keepalives_sent_total {_keepalivesSent}");
        }
        return builder.ToString();
    }

    private static void AppendHistogram(StringBuilder builder, string name, string help,
        SortedDictionary<double, long> buckets, double sum, long count)
    {
        builder.AppendLine($"# HELP {name} {help}");
        builder.AppendLine($"# TYPE {name} histogram");
        long cumulative = 0;
        foreach (var bucket in buckets)
        {
            cumulative += bucket.Value;
            builder.AppendLine($"{name}_bucket{{le=\"{bucket.Key:R}\"}} {cumulative}");
        }
        builder.AppendLine($"{name}_bucket{{le=\"+Inf\"}} {count}");
        builder.AppendLine($"{name}_sum {sum:R}");
        builder.AppendLine($"{name}_count {count}");
    }

    private static void lockMethod(object gate, Action action) { lock (gate) action(); }
}
