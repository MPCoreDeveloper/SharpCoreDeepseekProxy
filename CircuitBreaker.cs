namespace SharpCoreDeepseekProxy;

public sealed class CircuitBreaker
{
    private readonly object _gate = new();
    private readonly int _failureThreshold;
    private readonly TimeSpan _openDuration;
    private int _failures;
    private DateTimeOffset _openUntil;

    public CircuitBreaker(IConfiguration configuration)
    {
        _failureThreshold = ParsePositive(configuration["CIRCUIT_BREAKER_FAILURE_THRESHOLD"], 5);
        _openDuration = TimeSpan.FromSeconds(ParsePositive(configuration["CIRCUIT_BREAKER_OPEN_SECONDS"], 30));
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
            _failures = 0;
            _openUntil = default;
        }
    }

    public void RecordFailure()
    {
        lock (_gate)
        {
            _failures++;
            if (_failures >= _failureThreshold)
                _openUntil = DateTimeOffset.UtcNow.Add(_openDuration);
        }
    }

    private static int ParsePositive(string? text, int defaultValue) =>
        int.TryParse(text, out var value) && value > 0 ? value : defaultValue;
}
