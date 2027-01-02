using System.Text.Json;

namespace SharpCoreDeepseekProxy;

public sealed class ModelMapper
{
    private readonly ILogger<ModelMapper> _logger;
    private readonly Dictionary<string, string> _map;

    public ModelMapper(IConfiguration configuration, ILogger<ModelMapper> logger)
    {
        _logger = logger;
        _map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var json = configuration["MODEL_MAP_JSON"];
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                foreach (var pair in JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [])
                    if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                        _map[pair.Key] = pair.Value;
            }
            catch (JsonException exception)
            {
                _logger.LogError(exception, "MODEL_MAP_JSON is invalid; model passthrough is enabled.");
            }
        }
    }

    public string Map(string? model, string correlationId)
    {
        if (string.IsNullOrWhiteSpace(model)) return model ?? "";
        if (_map.TryGetValue(model, out var mapped))
        {
            _logger.LogInformation("Mapped model {SourceModel} to {TargetModel} correlationId={CorrelationId}",
                model, mapped, correlationId);
            return mapped;
        }
        _logger.LogWarning("MODEL_UNKNOWN unknown model {Model}; using passthrough correlationId={CorrelationId}",
            model, correlationId);
        return model;
    }
}
