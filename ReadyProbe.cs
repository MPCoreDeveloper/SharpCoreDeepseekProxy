namespace SharpCoreDeepseekProxy;

public sealed class ReadyProbe
{
    private readonly IHttpClientFactory _factory;
    private readonly IConfiguration _configuration;
    private readonly TimeSpan _cacheDuration = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private DateTimeOffset _checkedAt;
    private bool _ready;
    private int _status;
    private string _reason = "unchecked";

    public ReadyProbe(IHttpClientFactory factory, IConfiguration configuration)
    {
        _factory = factory;
        _configuration = configuration;
    }

    public async Task<(bool Ready, int Status, string Reason)> ProbeAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_checkedAt != default && DateTimeOffset.UtcNow - _checkedAt < _cacheDuration)
                return (_ready, _status, _reason);
        }

        var apiKey = _configuration["DEEPSEEK_API_KEY"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            lock (_gate) { _checkedAt = DateTimeOffset.UtcNow; _ready = false; _status = 503; _reason = "api_key_missing"; }
            return (false, 503, "api_key_missing");
        }

        try
        {
            var client = _factory.CreateClient(ProxyService.HttpClientName);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, "models");
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var ready = response.IsSuccessStatusCode;
            lock (_gate)
            {
                _checkedAt = DateTimeOffset.UtcNow;
                _ready = ready;
                _status = ready ? 200 : 503;
                _reason = ready ? "ok" : $"upstream_status_{(int)response.StatusCode}";
            }
            return (_ready, _status, _reason);
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                _checkedAt = DateTimeOffset.UtcNow;
                _ready = false;
                _status = 503;
                _reason = exception.GetType().Name;
            }
            return (false, 503, _reason);
        }
    }
}
