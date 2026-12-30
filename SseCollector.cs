using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpCoreDeepseekProxy;

public sealed class SseCollector(ReasoningCache cache, string sessionId)
{
    private const int MaxCaptureBytes = 16 * 1024 * 1024;
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _buffer = new();
    private readonly SortedDictionary<int, JsonObject> _anthropicBlocks = [];
    private readonly Dictionary<int, StringBuilder> _anthropicToolInputs = [];
    private readonly Dictionary<int, OpenAiChoice> _openAiChoices = [];
    private int _capturedBytes;
    private bool _active = true;

    public void Push(ReadOnlySpan<byte> bytes)
    {
        if (!_active) return;
        _capturedBytes += bytes.Length;
        if (_capturedBytes > MaxCaptureBytes)
        {
            _active = false;
            _buffer.Clear();
            _anthropicBlocks.Clear();
            _anthropicToolInputs.Clear();
            _openAiChoices.Clear();
            Console.Error.WriteLine("[proxy] Stream exceeded the capture limit; reasoning was not cached.");
            return;
        }
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var count = _decoder.GetChars(bytes, chars, flush: false);
        _buffer.Append(chars, 0, count);
        ParseAvailable();
    }

    public void Complete()
    {
        if (!_active) return;
        var chars = new char[4];
        var count = _decoder.GetChars(ReadOnlySpan<byte>.Empty, chars, flush: true);
        _buffer.Append(chars, 0, count);
        if (_buffer.Length > 0) ParseEvent(_buffer.ToString());
        _buffer.Clear();
        CaptureAnthropicBlocks();
        FinishOpenAi();
    }

    private void ParseAvailable()
    {
        while (FindBoundary(_buffer, out var start, out var length))
        {
            var raw = _buffer.ToString(0, start);
            _buffer.Remove(0, start + length);
            ParseEvent(raw);
        }
    }

    private static bool FindBoundary(StringBuilder buffer, out int start, out int length)
    {
        for (var i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] == '\n' && i + 1 < buffer.Length && buffer[i + 1] == '\n')
            {
                start = i; length = 2; return true;
            }
            if (buffer[i] == '\r' && i + 1 < buffer.Length && buffer[i + 1] == '\r')
            {
                start = i; length = 2; return true;
            }
            if (buffer[i] == '\r' && i + 3 < buffer.Length && buffer[i + 1] == '\n' &&
                buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                start = i; length = 4; return true;
            }
        }
        start = 0; length = 0; return false;
    }

    private void ParseEvent(string raw)
    {
        var data = string.Join("\n", raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n').Split('\n')
            .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
            .Select(line => line[5..].Trim()));
        if (data.Length == 0) return;
        if (data == "[DONE]") { FinishOpenAi(); return; }

        JsonNode? node;
        try { node = JsonNode.Parse(data); }
        catch (JsonException) { return; }
        if (node is not JsonObject evt) return;

        var type = GetString(evt["type"]);
        if (type == "content_block_start" && evt["content_block"] is JsonObject block)
        {
            _anthropicBlocks[GetInt(evt["index"])] = (JsonObject)block.DeepClone();
            return;
        }
        if (type == "content_block_delta" && evt["delta"] is JsonObject delta)
        {
            var index = GetInt(evt["index"]);
            if (GetString(delta["type"]) == "input_json_delta")
                AppendAnthropicToolInput(index, GetString(delta["partial_json"]));
            else
                AppendAnthropicDelta(index, delta);
            return;
        }
        if (type == "content_block_stop")
        {
            FinalizeAnthropicBlock(GetInt(evt["index"]));
            return;
        }
        if (type == "message_stop")
        {
            CaptureAnthropicBlocks();
            return;
        }

        if (evt["choices"] is not JsonArray choices) return;
        foreach (var item in choices.OfType<JsonObject>())
        {
            var index = GetInt(item["index"]);
            if (!_openAiChoices.TryGetValue(index, out var choice))
                _openAiChoices[index] = choice = new OpenAiChoice();
            if (item["delta"] is not JsonObject deltaObject) continue;
            choice.Content.Append(GetString(deltaObject["content"]));
            choice.Reasoning.Append(GetString(deltaObject["reasoning_content"]));
            AppendToolCalls(choice, deltaObject["tool_calls"] as JsonArray);
        }
    }

    private void AppendAnthropicDelta(int index, JsonObject delta)
    {
        if (!_anthropicBlocks.TryGetValue(index, out var block)) return;
        var property = GetString(delta["type"]) switch
        {
            "thinking_delta" => "thinking",
            "signature_delta" => "signature",
            "text_delta" => "text",
            _ => null
        };
        if (property is null) return;
        var value = GetString(delta["thinking"]) ?? GetString(delta["signature"]) ??
                    GetString(delta["text"]) ?? "";
        block[property] = (GetString(block[property]) ?? "") + value;
    }

    private void AppendAnthropicToolInput(int index, string? partialJson)
    {
        if (string.IsNullOrEmpty(partialJson) || !_anthropicBlocks.ContainsKey(index)) return;
        if (!_anthropicToolInputs.TryGetValue(index, out var builder))
            _anthropicToolInputs[index] = builder = new StringBuilder();
        builder.Append(partialJson);
    }

    private void FinalizeAnthropicBlock(int index)
    {
        if (!_anthropicBlocks.TryGetValue(index, out var block) ||
            !_anthropicToolInputs.Remove(index, out var builder)) return;
        try
        {
            if (JsonNode.Parse(builder.ToString()) is { } input) block["input"] = input;
        }
        catch (JsonException)
        {
            // Leave the partial input from content_block_start when the fragment is not valid JSON.
        }
    }

    private void FinalizeAnthropicBlocks()
    {
        foreach (var index in _anthropicToolInputs.Keys.ToList()) FinalizeAnthropicBlock(index);
        _anthropicToolInputs.Clear();
    }

    private void CaptureAnthropicBlocks()
    {
        FinalizeAnthropicBlocks();
        cache.CaptureAnthropicContent(new JsonArray(_anthropicBlocks.Values
            .Select(block => (JsonNode?)block.DeepClone()).ToArray()), sessionId);
        _anthropicBlocks.Clear();
        _anthropicToolInputs.Clear();
    }

    private static void AppendToolCalls(OpenAiChoice choice, JsonArray? calls)
    {
        if (calls is null) return;
        foreach (var call in calls.OfType<JsonObject>())
        {
            var index = GetInt(call["index"]);
            if (!choice.ToolCalls.TryGetValue(index, out var result))
                choice.ToolCalls[index] = result = new OpenAiToolCall();
            result.Id = GetString(call["id"]) ?? result.Id;
            result.Type = GetString(call["type"]) ?? result.Type;
            if (call["function"] is not JsonObject function) continue;
            result.Name.Append(GetString(function["name"]));
            result.Arguments.Append(GetString(function["arguments"]));
        }
    }

    private void FinishOpenAi()
    {
        foreach (var choice in _openAiChoices.Values)
        {
            if (choice.Reasoning.Length == 0) continue;
            var calls = new JsonArray(choice.ToolCalls.Values.Select(call =>
                (JsonNode?)new JsonObject
                {
                    ["id"] = call.Id,
                    ["type"] = call.Type,
                    ["function"] = new JsonObject
                    {
                        ["name"] = call.Name.ToString(),
                        ["arguments"] = call.Arguments.ToString()
                    }
                }).ToArray());
            cache.CaptureOpenAiMessage(new JsonObject
            {
                ["content"] = choice.Content.ToString(),
                ["reasoning_content"] = choice.Reasoning.ToString(),
                ["tool_calls"] = calls
            }, sessionId);
        }
        _openAiChoices.Clear();
    }

    private static int GetInt(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var result) ? result : 0;
    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var result) ? result : null;

    private sealed class OpenAiChoice
    {
        public StringBuilder Content { get; } = new();
        public StringBuilder Reasoning { get; } = new();
        public SortedDictionary<int, OpenAiToolCall> ToolCalls { get; } = [];
    }

    private sealed class OpenAiToolCall
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "function";
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }
}
