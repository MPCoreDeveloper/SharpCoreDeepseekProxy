using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpCoreDeepseekProxy;

public sealed class SseSanitizer
{
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _buffer = new();
    private bool _messageStartSeen;
    private bool _messageStopSeen;
    private bool _terminalEmitted;

    public bool MessageStopSeen => _messageStopSeen;

    public string Push(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var count = _decoder.GetChars(bytes, chars, flush: false);
        _buffer.Append(chars, 0, count);
        return ParseAvailable();
    }

    public string Complete(bool upstreamTruncated, string? truncationMessage = null)
    {
        var chars = new char[4];
        var count = _decoder.GetChars(ReadOnlySpan<byte>.Empty, chars, flush: true);
        _buffer.Append(chars, 0, count);
        var output = ParseAvailable();
        if (!_terminalEmitted)
        {
            if (!_messageStartSeen)
                output += "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"proxy-truncated\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[],\"model\":\"unknown\",\"stop_reason\":null,\"stop_sequence\":null,\"usage\":{\"input_tokens\":0,\"output_tokens\":0}}}\n\n";
            if (upstreamTruncated)
            {
                var message = truncationMessage ?? "Upstream stream truncated before message_stop";
                var escaped = JsonSerializer.Serialize(message);
                output += $"event: error\ndata: {{\"type\":\"error\",\"error\":{{\"type\":\"api_error\",\"message\":{escaped}}}}}\n\n";
            }
            output += "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
            _terminalEmitted = true;
            _messageStopSeen = true;
        }
        return output;
    }

    private string ParseAvailable()
    {
        var output = new StringBuilder();
        while (FindBoundary(out var length))
        {
            var raw = _buffer.ToString(0, length);
            _buffer.Remove(0, length);
            var normalized = NormalizeEvent(raw);
            if (normalized.Length > 0) output.Append(normalized);
        }
        return output.ToString();
    }

    private bool FindBoundary(out int length)
    {
        var text = _buffer.ToString();
        var index = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (index >= 0) { length = index + 2; return true; }
        index = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (index >= 0) { length = index + 4; return true; }
        length = 0;
        return false;
    }

    private string NormalizeEvent(string raw)
    {
        var lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n').Split('\n');
        var eventName = lines.FirstOrDefault(line => line.StartsWith("event:", StringComparison.Ordinal))?[6..].Trim();
        var data = string.Join("\n", lines.Where(line => line.StartsWith("data:", StringComparison.Ordinal))
            .Select(line => line[5..].Trim()));
        if (data == "[DONE]")
        {
            if (!_messageStopSeen)
            {
                _messageStopSeen = true;
                _terminalEmitted = true;
                return "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
            }
            return "";
        }
        if (string.IsNullOrWhiteSpace(data)) return raw;

        try
        {
            var node = JsonNode.Parse(data);
            if (node is JsonObject evt)
            {
                var type = evt["type"]?.GetValue<string>();
                if (type == "message_start") _messageStartSeen = true;
                if (type == "message_stop")
                {
                    _messageStopSeen = true;
                    _terminalEmitted = true;
                }
                if (evt["thinking"] is JsonObject thinking &&
                    thinking["type"]?.GetValue<string>() == "adaptive")
                    thinking["type"] = "enabled";
            }
        }
        catch (JsonException) { }

        if (!string.IsNullOrWhiteSpace(eventName))
            return $"event: {eventName}\ndata: {data}\n\n";
        return $"data: {data}\n\n";
    }
}
