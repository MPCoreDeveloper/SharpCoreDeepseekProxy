using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SharpCoreDeepseekProxy;

public sealed class ReasoningCacheSweeper : BackgroundService
{
    private readonly ReasoningCache _cache;
    private readonly ILogger<ReasoningCacheSweeper> _logger;
    private readonly TimeSpan _interval;

    public ReasoningCacheSweeper(
        ReasoningCache cache,
        IConfiguration configuration,
        ILogger<ReasoningCacheSweeper> logger)
    {
        _cache = cache;
        _logger = logger;
        var seconds = 300;
        if (int.TryParse(configuration["REASONING_SWEEP_INTERVAL_SECONDS"], out var configured) && configured > 0)
            seconds = configured;
        _interval = TimeSpan.FromSeconds(seconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    _cache.Sweep();
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogWarning(exception, "Reasoning cache sweep failed; the next sweep will retry.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is shutting down.
        }
    }
}
