using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace SharpCoreDeepseekProxy;

public enum ReasoningFallbackMode
{
    Placeholder,
    Strip,
    Fail
}

public sealed record MissingReasoningTurn(int Index, string Fingerprint, bool HasToolUse);

public sealed record ReasoningBackfillOutcome(
    int PlaceholdersInjected,
    int MessagesStripped,
    bool Failed,
    string? Error,
    IReadOnlyList<MissingReasoningTurn> Injected,
    IReadOnlyList<MissingReasoningTurn> Stripped,
    IReadOnlyList<MissingReasoningTurn> StripSkippedByToolResults);

public static class ReasoningBackfill
{
    public const string PlaceholderText = "(reasoning omitted)";
    public const string MissingDetectedCategory = "REASONING_MISSING_DETECTED";
    public const string PlaceholderCategory = "REASONING_PLACEHOLDER_INJECTED";

    private static readonly ReasoningBackfillOutcome Empty = new(0, 0, false, null, [], [], []);

    public static ReasoningFallbackMode ParseFallbackMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return ReasoningFallbackMode.Placeholder;
        return value.Trim().ToLowerInvariant() switch
        {
            "placeholder" => ReasoningFallbackMode.Placeholder,
            "strip" => ReasoningFallbackMode.Strip,
            "fail" => ReasoningFallbackMode.Fail,
            _ => throw new InvalidOperationException(
                "REASONING_FALLBACK_MODE must be one of: placeholder, strip, fail.")
        };
    }

    public static bool IsDeepSeekThinkingModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var normalized = model.Trim().ToLowerInvariant();
        var slash = normalized.LastIndexOf('/');
        if (slash >= 0) normalized = normalized[(slash + 1)..];
        return normalized.Contains("reasoner", StringComparison.Ordinal) ||
               normalized.Contains("reasoning", StringComparison.Ordinal) ||
               normalized.Contains("thinking", StringComparison.Ordinal) ||
               normalized.StartsWith("deepseek-r1", StringComparison.Ordinal) ||
               normalized.StartsWith("deepseek-v4", StringComparison.Ordinal);
    }

    public static bool IsThinkingReplayRequired(JsonObject request, string? model)
    {
        if (IsThinkingDisabled(request)) return false;
        if (request["tools"] is JsonArray { Count: > 0 }) return true;
        if (request["thinking"] is JsonObject) return true;
        return IsDeepSeekThinkingModel(model);
    }

    public static IReadOnlyList<MissingReasoningTurn> DetectMissing(
        JsonObject request, bool anthropic, string? model)
    {
        if (!IsThinkingReplayRequired(request, model)) return [];
        if (request["messages"] is not JsonArray messages) return [];

        var detected = new List<MissingReasoningTurn>();
        for (var index = 0; index < messages.Count; index++)
        {
            if (messages[index] is not JsonObject message || !IsAssistant(message)) continue;
            if (!IsMissingReasoning(message, anthropic)) continue;
            detected.Add(new MissingReasoningTurn(
                index,
                Fingerprint(message, anthropic),
                HasToolUse(message, anthropic)));
        }
        return detected;
    }

    public static ReasoningBackfillOutcome ApplyFallback(
        JsonObject request,
        bool anthropic,
        IReadOnlyList<MissingReasoningTurn> detected,
        ReasoningFallbackMode mode)
    {
        if (detected.Count == 0 || request["messages"] is not JsonArray messages) return Empty;

        var stillMissing = new List<MissingReasoningTurn>();
        foreach (var turn in detected)
        {
            if (turn.Index < 0 || turn.Index >= messages.Count) continue;
            if (messages[turn.Index] is not JsonObject message || !IsAssistant(message)) continue;
            if (!IsMissingReasoning(message, anthropic)) continue;
            stillMissing.Add(turn with { Fingerprint = Fingerprint(message, anthropic) });
        }
        if (stillMissing.Count == 0) return Empty;

        if (mode == ReasoningFallbackMode.Fail)
        {
            var indices = string.Join(", ", stillMissing.Select(turn =>
                turn.Index.ToString(CultureInfo.InvariantCulture)));
            var error =
                $"{MissingDetectedCategory}: {stillMissing.Count} assistant message(s) in thinking mode are missing " +
                $"thinking/reasoning_content and the reasoning cache had no entry (message index: {indices}). " +
                "Set REASONING_FALLBACK_MODE=placeholder to inject a placeholder instead of failing.";
            return new ReasoningBackfillOutcome(0, 0, true, error, [], [], []);
        }

        if (mode == ReasoningFallbackMode.Strip)
            return ApplyStrip(messages, stillMissing, anthropic);

        var injected = new List<MissingReasoningTurn>();
        foreach (var turn in stillMissing)
        {
            if (messages[turn.Index] is not JsonObject message) continue;
            InjectPlaceholder(message, anthropic);
            injected.Add(turn);
        }
        return new ReasoningBackfillOutcome(injected.Count, 0, false, null, injected, [], []);
    }

    public static bool IsMissingReasoning(JsonObject message, bool anthropic)
    {
        if (!IsAssistant(message)) return false;
        if (anthropic)
        {
            if (message["content"] is not JsonArray content) return true;
            return !content.OfType<JsonObject>().Any(IsUsableThinkingBlock);
        }
        return string.IsNullOrWhiteSpace(GetString(message["reasoning_content"]));
    }

    public static void InjectPlaceholder(JsonObject message, bool anthropic)
    {
        if (anthropic)
        {
            if (message["content"] is JsonArray content)
            {
                content.Insert(0, NewThinkingBlock());
                return;
            }
            if (message["content"] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                var blocks = new JsonArray(NewThinkingBlock());
                if (!string.IsNullOrEmpty(text))
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                message["content"] = blocks;
                return;
            }
            message["content"] = new JsonArray(NewThinkingBlock());
            return;
        }
        message["reasoning_content"] = PlaceholderText;
    }

    private static ReasoningBackfillOutcome ApplyStrip(
        JsonArray messages, List<MissingReasoningTurn> stillMissing, bool anthropic)
    {
        var injected = new List<MissingReasoningTurn>();
        var stripped = new List<MissingReasoningTurn>();
        var skipped = new List<MissingReasoningTurn>();

        foreach (var turn in stillMissing.OrderByDescending(turn => turn.Index))
        {
            if (messages[turn.Index] is not JsonObject message) continue;
            if (HasDependentToolResults(messages, turn.Index, message, anthropic))
            {
                InjectPlaceholder(message, anthropic);
                injected.Add(turn);
                skipped.Add(turn);
                continue;
            }
            messages.RemoveAt(turn.Index);
            stripped.Add(turn);
        }

        return new ReasoningBackfillOutcome(
            injected.Count, stripped.Count, false, null, injected, stripped, skipped);
    }

    private static bool HasDependentToolResults(
        JsonArray messages, int index, JsonObject message, bool anthropic)
    {
        var toolIds = GetToolUseIds(message, anthropic);
        if (toolIds.Count == 0) return false;

        for (var i = index + 1; i < messages.Count; i++)
        {
            if (messages[i] is not JsonObject candidate) continue;
            if (anthropic)
            {
                if (candidate["content"] is not JsonArray blocks) continue;
                foreach (var block in blocks.OfType<JsonObject>())
                {
                    if (GetString(block["type"]) != "tool_result") continue;
                    var toolUseId = GetString(block["tool_use_id"]);
                    if (toolUseId is not null && toolIds.Contains(toolUseId)) return true;
                }
            }
            else
            {
                var role = GetString(candidate["role"]);
                if (!string.Equals(role, "tool", StringComparison.OrdinalIgnoreCase)) continue;
                var toolCallId = GetString(candidate["tool_call_id"]);
                if (toolCallId is not null && toolIds.Contains(toolCallId)) return true;
            }
        }
        return false;
    }

    private static HashSet<string> GetToolUseIds(JsonObject message, bool anthropic)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (anthropic)
        {
            if (message["content"] is not JsonArray content) return ids;
            foreach (var block in content.OfType<JsonObject>())
            {
                if (GetString(block["type"]) != "tool_use") continue;
                var id = GetString(block["id"]);
                if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
            }
            return ids;
        }
        if (message["tool_calls"] is not JsonArray calls) return ids;
        foreach (var call in calls.OfType<JsonObject>())
        {
            var id = GetString(call["id"]);
            if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
        }
        return ids;
    }

    private static bool HasToolUse(JsonObject message, bool anthropic)
    {
        if (anthropic)
            return message["content"] is JsonArray content &&
                   content.OfType<JsonObject>().Any(block => GetString(block["type"]) == "tool_use");
        return message["tool_calls"] is JsonArray { Count: > 0 };
    }

    internal static string Fingerprint(JsonObject message, bool anthropic) =>
        anthropic
            ? ReasoningFingerprint.ForAnthropic(message["content"])
            : ReasoningFingerprint.ForOpenAi(message);

    private static JsonObject NewThinkingBlock() => new()
    {
        ["type"] = "thinking",
        ["thinking"] = PlaceholderText
    };

    private static bool IsUsableThinkingBlock(JsonObject block) =>
        GetString(block["type"]) switch
        {
            "thinking" => !string.IsNullOrWhiteSpace(GetString(block["thinking"])),
            "redacted_thinking" => !string.IsNullOrWhiteSpace(GetString(block["data"])),
            _ => false
        };

    private static bool IsAssistant(JsonObject message) =>
        string.Equals(GetString(message["role"]), "assistant", StringComparison.OrdinalIgnoreCase);

    private static bool IsThinkingDisabled(JsonObject request) =>
        GetString(request["thinking"]?["type"]) == "disabled" ||
        GetString(request["reasoning_effort"]) == "none" ||
        GetString(request["reasoning"]?["effort"]) == "none";

    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

public static class ReasoningFingerprint
{
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    public static string Fnv1a64(string value)
    {
        var hash = FnvOffsetBasis;
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            hash ^= b;
            hash *= FnvPrime;
        }
        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    public static string ForAnthropic(JsonNode? content)
    {
        if (content is not JsonArray blocks)
        {
            var scalar = CanonicalJson.Serialize(content?.DeepClone());
            return Fnv1a64(scalar);
        }

        var nonThinking = blocks
            .Where(block => !IsThinkingBlock(block))
            .Select(CanonicalJson.Serialize)
            .OrderBy(text => text, StringComparer.Ordinal);
        var toolIds = blocks.OfType<JsonObject>()
            .Where(block => GetString(block["type"]) == "tool_use")
            .Select(block => GetString(block["id"]))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .OrderBy(id => id, StringComparer.Ordinal);
        return Fnv1a64(string.Join('\u001e', nonThinking) + "\u001f" + string.Join('\u001e', toolIds));
    }

    public static string ForOpenAi(JsonObject message)
    {
        var content = CanonicalJson.Serialize(message["content"]?.DeepClone());
        IEnumerable<string> ids = message["tool_calls"] is JsonArray calls
            ? calls.OfType<JsonObject>()
                .Select(call => GetString(call["id"]))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .OrderBy(id => id, StringComparer.Ordinal)
            : Enumerable.Empty<string>();
        return Fnv1a64(content + "\u001f" + string.Join('\u001e', ids));
    }

    private static bool IsThinkingBlock(JsonNode? block) =>
        block is JsonObject obj && GetString(obj["type"]) is "thinking" or "redacted_thinking";

    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
