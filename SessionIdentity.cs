using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SharpCoreDeepseekProxy;

public static class SessionIdentity
{
    public const string HeaderName = "X-Conversation-Id";

    public static string Resolve(string? conversationHeader, JsonNode? requestBody)
    {
        var material = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(conversationHeader))
        {
            material.Append("h\u001f").Append(conversationHeader.Trim());
        }
        else if (requestBody is JsonObject root)
        {
            var userScope = GetString(root["metadata"]?["user_id"]) ?? GetString(root["user"]);
            material.Append("d\u001f").Append(userScope ?? "").Append('\u001f');
            var firstUserMessage = FirstUserMessage(root);
            if (firstUserMessage is not null) material.Append(CanonicalJson.Serialize(firstUserMessage));
            else material.Append(CanonicalJson.Serialize(root["system"]));
        }
        else
        {
            material.Append("empty");
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material.ToString())));
    }

    private static JsonNode? FirstUserMessage(JsonObject root)
    {
        if (root["messages"] is not JsonArray messages) return null;
        foreach (var node in messages)
        {
            if (node is JsonObject message && GetString(message["role"]) == "user")
                return message["content"];
        }
        return null;
    }

    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

internal static class CanonicalJson
{
    public static string Serialize(JsonNode? node)
    {
        if (node is JsonObject obj)
            return "{" + string.Join(",", obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{JsonSerializer.Serialize(pair.Key)}:{Serialize(pair.Value)}")) + "}";
        if (node is JsonArray array)
            return "[" + string.Join(",", array.Select(Serialize)) + "]";
        return node?.ToJsonString() ?? "null";
    }
}
