using System.Text.Json.Nodes;

namespace SharpCoreDeepseekProxy;

public sealed class ProtocolNormalizer
{
    private readonly int _maxTokensCeiling;

    public ProtocolNormalizer(IConfiguration configuration)
    {
        _maxTokensCeiling = ParsePositive(configuration["MAX_TOKENS_CEILING"], 8192);
    }

    public NormalizationResult Normalize(JsonNode? request, bool anthropic)
    {
        if (request is not JsonObject root)
            return new NormalizationResult(0, 0);

        var changes = 0;

        if (root["max_tokens"] is JsonValue maxTokens &&
            maxTokens.TryGetValue<int>(out var requested))
        {
            var clamped = Math.Clamp(requested, 1, _maxTokensCeiling);
            if (clamped != requested)
            {
                root["max_tokens"] = clamped;
                changes++;
            }
        }
        else if (root["max_completion_tokens"] is JsonValue completion &&
                 completion.TryGetValue<int>(out var completionTokens))
        {
            var clamped = Math.Clamp(completionTokens, 1, _maxTokensCeiling);
            if (clamped != completionTokens)
            {
                root["max_completion_tokens"] = clamped;
                changes++;
            }
        }

        if (root["messages"] is JsonArray messages)
            changes += NormalizeMessages(messages, anthropic, IsThinkingEnabled(root));

        if (root["thinking"] is JsonObject thinking &&
            string.Equals(thinking["type"]?.GetValue<string>(), "adaptive", StringComparison.OrdinalIgnoreCase))
        {
            thinking["type"] = "enabled";
            changes++;
        }

        return new NormalizationResult(changes, 0);
    }

    private static int NormalizeMessages(JsonArray messages, bool anthropic, bool thinkingEnabled)
    {
        var changes = 0;

        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is not JsonObject message) continue;

            if (anthropic && message["content"] is JsonArray content)
            {
                var ordered = content
                    .OfType<JsonObject>()
                    .Select(block =>
                    {
                        if (IsUnsupportedAdaptiveBlock(block))
                        {
                            var clone = (JsonObject)block.DeepClone();
                            clone["type"] = "thinking";
                            return clone;
                        }
                        return (JsonObject)block.DeepClone();
                    })
                    .OrderBy(block => BlockPriority(block))
                    .Select(block => block.DeepClone())
                    .ToArray();

                if (ordered.Length != content.Count)
                    changes++;
                if (ordered.Length == content.Count)
                {
                    for (var j = 0; j < ordered.Length; j++)
                        if (!JsonNode.DeepEquals(ordered[j], content[j]))
                        {
                            changes++;
                            break;
                        }
                }
                message["content"] = new JsonArray(ordered.Cast<JsonNode?>().ToArray());
                if (thinkingEnabled &&
                    string.Equals(message["role"]?.GetValue<string>(), "assistant", StringComparison.OrdinalIgnoreCase) &&
                    !content.Any(block => block is JsonObject obj &&
                        (obj["type"]?.GetValue<string>() == "thinking" ||
                         obj["type"]?.GetValue<string>() == "redacted_thinking")))
                {
                    var withThinking = new JsonArray(
                        new JsonObject
                        {
                            ["type"] = "thinking",
                            ["thinking"] = " ",
                            ["signature"] = ""
                        });
                    foreach (var block in ordered)
                        withThinking.Add(block.DeepClone());
                    message["content"] = withThinking;
                    changes++;
                }
            }
            else if (anthropic && message["role"]?.GetValue<string>() == "assistant")
            {
                if (message["content"] is JsonValue text && text.TryGetValue<string>(out var textValue))
                {
                    var stringContent = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = textValue });
                    if (thinkingEnabled)
                        stringContent.Insert(0,
                            new JsonObject
                            {
                                ["type"] = "thinking",
                                ["thinking"] = " ",
                                ["signature"] = ""
                            });
                    message["content"] = stringContent;
                    changes++;
                }
            }

            if (!anthropic && message["tool_calls"] is JsonArray toolCalls)
                changes += NormalizeOpenAiToolCalls(toolCalls);
        }

        changes += ReorderToolResults(messages);
        if (anthropic)
            changes += RepairAnthropicToolTurns(messages);
        return changes;
    }

    private static int RepairAnthropicToolTurns(JsonArray messages)
    {
        var changes = 0;
        var knownToolUseIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is not JsonObject assistant ||
                assistant["content"] is not JsonArray content ||
                !string.Equals(assistant["role"]?.GetValue<string>(), "assistant", StringComparison.OrdinalIgnoreCase))
                continue;

            var toolUseIds = content.OfType<JsonObject>()
                .Where(block => block["type"]?.GetValue<string>() == "tool_use")
                .Select(block => block["id"]?.GetValue<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .ToHashSet(StringComparer.Ordinal);
            knownToolUseIds.UnionWith(toolUseIds);
            if (toolUseIds.Count == 0)
                continue;

            var answeredIds = new HashSet<string>(StringComparer.Ordinal);
            if (i + 1 < messages.Count &&
                messages[i + 1] is JsonObject next &&
                string.Equals(next["role"]?.GetValue<string>(), "user", StringComparison.OrdinalIgnoreCase) &&
                next["content"] is JsonArray nextContent)
            {
                foreach (var block in nextContent.OfType<JsonObject>())
                    if (block["type"]?.GetValue<string>() == "tool_result")
                    {
                        var id = block["tool_use_id"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(id))
                            answeredIds.Add(id);
                    }
            }

            for (var j = content.Count - 1; j >= 0; j--)
                if (content[j] is JsonObject block &&
                    block["type"]?.GetValue<string>() == "tool_use")
                {
                    var id = block["id"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(id) || !answeredIds.Contains(id))
                    {
                        content.RemoveAt(j);
                        changes++;
                    }
                }
        }
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is not JsonObject message ||
                !string.Equals(message["role"]?.GetValue<string>(), "user", StringComparison.OrdinalIgnoreCase) ||
                message["content"] is not JsonArray content)
                continue;
            for (var j = content.Count - 1; j >= 0; j--)
                if (content[j] is JsonObject block &&
                    block["type"]?.GetValue<string>() == "tool_result")
                {
                    var id = block["tool_use_id"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(id) || !knownToolUseIds.Contains(id))
                    {
                        content.RemoveAt(j);
                        changes++;
                    }
                }
        }
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not JsonObject message ||
                message["content"] is not JsonArray content)
                continue;
            if (content.Count == 0)
            {
                messages.RemoveAt(i);
                changes++;
            }
        }
        return changes;
    }

    private static int NormalizeOpenAiToolCalls(JsonArray toolCalls)
    {
        var changes = 0;
        foreach (var call in toolCalls.OfType<JsonObject>())
        {
            if (call["type"] is null)
            {
                call["type"] = "function";
                changes++;
            }
            if (call["function"] is JsonObject function &&
                function["arguments"] is JsonValue arguments &&
                arguments.TryGetValue<string>(out var text))
            {
                try
                {
                    if (JsonNode.Parse(text) is null)
                    {
                        function["arguments"] = "{}";
                        changes++;
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                    function["arguments"] = "{}";
                    changes++;
                }
            }
        }
        return changes;
    }

    private static int ReorderToolResults(JsonArray messages)
    {
        var changes = 0;
        for (var i = 1; i < messages.Count; i++)
        {
            if (messages[i] is not JsonObject candidate ||
                !string.Equals(candidate["role"]?.GetValue<string>(), "tool", StringComparison.OrdinalIgnoreCase))
                continue;

            var toolCallId = candidate["tool_call_id"]?.GetValue<string>();
            if (toolCallId is null) continue;

            for (var j = i - 1; j >= 0; j--)
            {
                if (messages[j] is not JsonObject assistant ||
                    !string.Equals(assistant["role"]?.GetValue<string>(), "assistant", StringComparison.OrdinalIgnoreCase) ||
                    assistant["tool_calls"] is not JsonArray calls ||
                    !calls.OfType<JsonObject>().Any(call => call["id"]?.GetValue<string>() == toolCallId))
                    continue;

                if (j + 1 == i) break;
                var node = messages[i];
                messages.RemoveAt(i);
                messages.Insert(j + 1, node);
                changes++;
                break;
            }
        }
        return changes;
    }

    private static bool IsUnsupportedAdaptiveBlock(JsonObject block) =>
        block["type"]?.GetValue<string>() == "adaptive";

    private static bool IsThinkingEnabled(JsonObject request)
    {
        var mode = request["thinking"]?["type"]?.GetValue<string>();
        return string.Equals(mode, "enabled", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(mode, "adaptive", StringComparison.OrdinalIgnoreCase);
    }

    private static int BlockPriority(JsonObject block) =>
        block["type"]?.GetValue<string>() switch
        {
            "thinking" => 0,
            "redacted_thinking" => 1,
            "tool_use" => 2,
            "text" => 3,
            "tool_result" => 4,
            _ => 5
        };

    private static int ParsePositive(string? text, int defaultValue) =>
        int.TryParse(text, out var value) && value > 0 ? value : defaultValue;
}

public sealed record NormalizationResult(int Changes, int MissingReasoning);
