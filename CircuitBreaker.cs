namespace SharpCoreDeepseekProxy;

public sealed class CircuitBreaker
{
    private readonly object _gate = new();
    private readonly int _failureThreshold;
    private readonly TimeSpan _openDuration;
    private readonly TimeSpan _failureWindow = TimeSpan.FromSeconds(60);
    private readonly Queue<DateTimeOffset> _failures = new();
    private DateTimeOffset _openUntil;

    public CircuitBreaker(IConfiguration configuration)
    {
        _failureThreshold = ParsePositive(
            configuration["UPSTREAM_CIRCUIT_BREAKER_FAILURE_THRESHOLD"]
            ?? configuration["CIRCUIT_BREAKER_FAILURE_THRESHOLD"], 5);
        _openDuration = TimeSpan.FromSeconds(ParsePositive(
            configuration["UPSTREAM_CIRCUIT_BREAKER_COOLDOWN_SECONDS"]
            ?? configuration["CIRCUIT_BREAKER_OPEN_SECONDS"], 30));
    }

    public bool IsOpen
    {
        get
        {
            lock (_gate)
                return _openUntil > DateTimeOffset.UtcNow;
        }
    }

    public void RecordSuccess()
    {
        lock (_gate)
        {
            _failures.Clear();
            _openUntil = default;
        }
    }

    public void RecordFailure()
    {
        lock (_gate)
        {
            RecordFailureLocked(DateTimeOffset.UtcNow);
        }
    }

    public void RecordTruncation()
    {
        lock (_gate)
        {
            RecordFailureLocked(DateTimeOffset.UtcNow);
        }
    }

    private void RecordFailureLocked(DateTimeOffset now)
    {
        while (_failures.Count > 0 && now - _failures.Peek() > _failureWindow)
            _failures.Dequeue();
        _failures.Enqueue(now);
        if (_failures.Count >= _failureThreshold)
            _openUntil = now.Add(_openDuration);
    }

    private static int ParsePositive(string? text, int defaultValue) =>
        int.TryParse(text, out var value) && value > 0 ? value : defaultValue;
}
