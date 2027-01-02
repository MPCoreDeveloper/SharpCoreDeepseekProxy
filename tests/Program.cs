using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCoreDB;
using SharpCoreDeepseekProxy;

var tempRoot = Path.Combine(Path.GetTempPath(), "sharpcore-deepseek-proxy-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);
var cacheNumber = 0;

string NextDbPath() => Path.Combine(tempRoot, $"cache-{Interlocked.Increment(ref cacheNumber)}.scdb");

const string FailingAnthropicRequestJson = """
{
  "model": "deepseek-v4-pro",
  "max_tokens": 4096,
  "thinking": { "type": "enabled", "budget_tokens": 2048 },
  "tools": [{
    "name": "run_shell",
    "description": "Run a shell command",
    "input_schema": {
      "type": "object",
      "properties": { "command": { "type": "string" } },
      "required": ["command"]
    }
  }],
  "messages": [
    { "role": "user", "content": "Run git status and summarize." },
    {
      "role": "assistant",
      "content": [
        { "type": "tool_use", "id": "toolu_01ABC", "name": "run_shell", "input": { "command": "git status" } }
      ]
    },
    {
      "role": "user",
      "content": [
        { "type": "tool_result", "tool_use_id": "toolu_01ABC", "content": "On branch main\nnothing to commit" }
      ]
    },
    {
      "role": "assistant",
      "content": [{ "type": "text", "text": "The working tree is clean." }]
    },
    { "role": "user", "content": "Thanks, now list the files." }
  ]
}
""";

ReasoningCache CreateCache(
    long maxBytes = 64L * 1024 * 1024,
    TimeSpan? sessionTtl = null,
    TimeProvider? timeProvider = null,
    string? databasePath = null,
    string password = "test-password",
    int maxItems = 10_000) =>
    new(new ReasoningCacheOptions
    {
        DatabasePath = databasePath ?? NextDbPath(),
        Password = password,
        MaxTotalBytes = maxBytes,
        MaxItems = maxItems,
        SessionTtl = sessionTtl ?? TimeSpan.FromDays(7),
        TimeProvider = timeProvider ?? TimeProvider.System
    });

try
{
    await TestOpenAiRestoreAndIsolation();
    TestProtocolNormalizer();
    TestSseSanitizer();
    TestAnthropicRestoreAndNoForgedThinking();
    TestAnthropicRecoveryAfterCompaction();
    TestStreamingCaptures();
    TestPersistenceAcrossReopen();
    TestWholeSessionEvictionPreservesActiveConversation();
    TestIdleSessionExpiry();
    TestWrongPasswordQuarantine();
    TestSessionIdentity();
    TestReasoningBackfillDetectionAndFingerprint();
    TestPlaceholderInjectionAndModes();
    TestPersistentCacheLimitsAndSweeper();
    TestSchemaUpgradeFromOldSessionsTable();
    await TestProxyEndToEndAsync();
    await TestAnthropicProxyEndToEndAsync();
    await TestReproOldProxyReturns400NewProxyReturns200Async();
    await TestProxyFallbackModesEndToEndAsync();
    Console.WriteLine("All reasoning proxy tests passed.");
}

finally
{
    try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
}

void TestProtocolNormalizer()
{
    var configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MAX_TOKENS_CEILING"] = "4096"
        })
        .Build();
    var normalizer = new ProtocolNormalizer(configuration);
    var request = JsonNode.Parse("""
    {
      "model": "gpt-5.4-mini",
      "max_tokens": 20000,
      "thinking": {"type":"adaptive","budget_tokens":1000},
      "messages": [
        {"role":"assistant","content":[
          {"type":"text","text":"after"},
          {"type":"tool_use","id":"tool-1","name":"lookup","input":{}},
          {"type":"thinking","thinking":"reason"}
        ]}
      ]
    }
    """)!;
    var result = normalizer.Normalize(request, anthropic: true);
    Assert(result.Changes > 0, "The normalizer should report repaired fields.");
    Assert(request["max_tokens"]!.GetValue<int>() == 4096,
        "max_tokens should be clamped to the configured ceiling.");
    Assert(request["thinking"]!["type"]!.GetValue<string>() == "enabled",
        "Adaptive thinking should be downgraded instead of forwarded unchanged.");
    var content = request["messages"]![0]!["content"]!.AsArray();
    Assert(content[0]!["type"]!.GetValue<string>() == "thinking",
        "Thinking/tool blocks should be reordered before text.");
}

void TestSseSanitizer()
{
    var sanitizer = new SseSanitizer();
    var fragment = Encoding.UTF8.GetBytes(
        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"partial\"}}\n\n");
    var normalized = sanitizer.Push(fragment);
    Assert(normalized.Contains("thinking_delta", StringComparison.Ordinal),
        "SSE sanitizer should preserve valid delta events.");
    var terminal = sanitizer.Complete(upstreamTruncated: false);
    Assert(terminal.Contains("message_stop", StringComparison.Ordinal),
        "SSE sanitizer should synthesize a terminal message_stop event.");
    Assert(!sanitizer.Complete(upstreamTruncated: false).Contains("message_stop", StringComparison.Ordinal),
        "A second completion should not emit duplicate terminal events.");
}

async Task TestOpenAiRestoreAndIsolation()
{
    using var cache = CreateCache();
    cache.CaptureResponse(JsonNode.Parse("""
    {
      "choices": [{
        "message": {
          "content": "Searching.",
          "reasoning_content": "Need to search.",
          "tool_calls": [{ "id": "call-1", "type": "function", "function": { "name": "lookup", "arguments": "{}" } }]
        }
      }]
    }
    """)!, "session-a");

    var openAiRequest = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [{
        "role": "assistant",
        "content": "Searching.",
        "tool_calls": [{ "id": "call-1", "type": "function", "function": { "name": "lookup", "arguments": "{}" } }]
      }]
    }
    """)!;
    var restored = cache.Restore(openAiRequest, "session-a", ReasoningProtocol.OpenAI);
    Assert(restored.Restored == 1 && restored.CacheMisses == 0,
        "OpenAI reasoning should be restored by tool-call ID.");
    Assert(openAiRequest["messages"]![0]!["reasoning_content"]!.GetValue<string>() == "Need to search.",
        "OpenAI reasoning_content should match the captured value.");

    var otherSession = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [{
        "role": "assistant",
        "content": "Searching.",
        "tool_calls": [{ "id": "call-1", "type": "function", "function": { "name": "lookup", "arguments": "{}" } }]
      }]
    }
    """)!;
    var isolated = cache.Restore(otherSession, "session-b", ReasoningProtocol.OpenAI);
    Assert(isolated.Restored == 0 && isolated.CacheMisses == 1 &&
           otherSession["messages"]![0]!["reasoning_content"] is null,
        "Reasoning from one conversation must never be injected into another conversation.");

    var alreadyPresent = JsonNode.Parse("""
    {
      "messages": [{
        "role": "assistant",
        "content": "Searching.",
        "reasoning_content": "client-provided reasoning",
        "tool_calls": [{ "id": "call-1" }]
      }]
    }
    """)!;
    var presentResult = cache.Restore(alreadyPresent, "session-a", ReasoningProtocol.OpenAI);
    Assert(presentResult.Restored == 0 &&
           alreadyPresent["messages"]![0]!["reasoning_content"]!.GetValue<string>() == "client-provided reasoning",
        "Client-provided reasoning_content must be left untouched.");

    var emptyReasoning = JsonNode.Parse("""
    {
      "messages": [{
        "role": "assistant",
        "content": "Searching.",
        "reasoning_content": "",
        "tool_calls": [{ "id": "call-1" }]
      }]
    }
    """)!;
    var emptyResult = cache.Restore(emptyReasoning, "session-a", ReasoningProtocol.OpenAI);
    Assert(emptyResult.Restored == 1 &&
           emptyReasoning["messages"]![0]!["reasoning_content"]!.GetValue<string>() == "Need to search.",
        "An empty reasoning_content should be restored from the cache.");

    cache.CaptureResponse(JsonNode.Parse("""
    { "choices": [{ "message": { "role": "assistant", "content": "The result is ready.", "reasoning_content": "I have the result." } }] }
    """)!, "session-a");
    var finalTurn = JsonNode.Parse("""
    { "tools": [{ "type": "function" }], "messages": [{ "role": "assistant", "content": "The result is ready." }] }
    """)!;
    var finalResult = cache.Restore(finalTurn, "session-a", ReasoningProtocol.OpenAI);
    Assert(finalResult.Restored == 1 &&
           finalTurn["messages"]![0]!["reasoning_content"]!.GetValue<string>() == "I have the result.",
        "A final assistant turn without tool calls should restore reasoning by fingerprint.");
}

void TestAnthropicRestoreAndNoForgedThinking()
{
    using var cache = CreateCache();
    var thinking = JsonNode.Parse("""
    { "type": "thinking", "thinking": "Look this up.", "signature": "signed" }
    """)!;
    var toolUse = JsonNode.Parse("""
    { "type": "tool_use", "id": "toolu-1", "name": "lookup", "input": {} }
    """)!;
    cache.CaptureResponse(new JsonObject
    {
        ["content"] = new JsonArray(thinking.DeepClone(), toolUse.DeepClone())
    }, "session-anthropic");

    var anthropicRequest = new JsonObject
    {
        ["tools"] = new JsonArray(new JsonObject { ["name"] = "lookup" }),
        ["messages"] = new JsonArray(new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = new JsonArray(toolUse.DeepClone())
        })
    };
    var result = cache.Restore(anthropicRequest, "session-anthropic", ReasoningProtocol.Anthropic);
    Assert(result.Restored == 1 && result.CacheMisses == 0,
        "Anthropic thinking should be restored by tool-use ID.");
    Assert(anthropicRequest["messages"]![0]!["content"]![0]!["signature"]!.GetValue<string>() == "signed",
        "Anthropic thinking and its signature should be restored.");

    var incompleteThinkingRequest = JsonNode.Parse("""
    {
      "tools": [{ "name": "lookup" }],
      "messages": [{
        "role": "assistant",
        "content": [
          { "type": "thinking", "thinking": "", "signature": "" },
          { "type": "tool_use", "id": "toolu-1", "name": "lookup", "input": {} }
        ]
      }]
    }
    """)!;
    var incompleteResult = cache.Restore(incompleteThinkingRequest, "session-anthropic", ReasoningProtocol.Anthropic);
    var repairedContent = incompleteThinkingRequest["messages"]![0]!["content"]!.AsArray();
    Assert(incompleteResult.Restored == 1 && repairedContent.Count == 2 &&
           repairedContent[0]!["thinking"]!.GetValue<string>() == "Look this up." &&
           repairedContent[0]!["signature"]!.GetValue<string>() == "signed",
        "An incomplete Anthropic thinking block should be replaced with its cached signed block.");

    var changedThinkingRequest = JsonNode.Parse("""
    {
      "tools": [{ "name": "lookup" }],
      "messages": [{
        "role": "assistant",
        "content": [
          { "type": "thinking", "thinking": "modified by client", "signature": "not-the-original-signature" },
          { "type": "tool_use", "id": "toolu-1", "name": "lookup", "input": {} }
        ]
      }]
    }
    """)!;
    var changedResult = cache.Restore(changedThinkingRequest, "session-anthropic", ReasoningProtocol.Anthropic);
    Assert(changedResult.Restored == 1 &&
           changedThinkingRequest["messages"]![0]!["content"]![0]!["thinking"]!.GetValue<string>() == "Look this up." &&
           changedThinkingRequest["messages"]![0]!["content"]![0]!["signature"]!.GetValue<string>() == "signed",
        "A complete-looking but changed thinking block should be replaced by its cached signed block.");

    var missingThinkingRequest = JsonNode.Parse("""
    {
      "tools": [{ "name": "lookup" }],
      "messages": [{
        "role": "assistant",
        "content": [{ "type": "text", "text": "This turn was not cached." }]
      }]
    }
    """)!;
    var missingRestore = cache.Restore(missingThinkingRequest, "session-anthropic", ReasoningProtocol.Anthropic);
    Assert(missingRestore.Restored == 0 && missingRestore.CacheMisses == 1,
        "An Anthropic cache miss with tools should be reported.");
    Assert(missingThinkingRequest["messages"]![0]!["content"]!.AsArray().Count == 1 &&
           missingThinkingRequest["messages"]![0]!["content"]![0]!["type"]!.GetValue<string>() == "text",
        "A cache miss must not inject a forged empty thinking block; DeepSeek may recover it by tool-call ID.");

    var disabledThinkingRequest = JsonNode.Parse("""
    {
      "thinking": { "type": "disabled" },
      "tools": [{ "name": "lookup" }],
      "messages": [{
        "role": "assistant",
        "content": [{ "type": "text", "text": "Thinking is disabled." }]
      }]
    }
    """)!;
    var disabledRestore = cache.Restore(disabledThinkingRequest, "session-anthropic", ReasoningProtocol.Anthropic);
    Assert(disabledRestore.Restored == 0 && disabledRestore.CacheMisses == 0,
        "Thinking-disabled requests must not be reported as cache misses.");

    using var partialCache = CreateCache();
    partialCache.CaptureAnthropicContent(new JsonArray(
        JsonNode.Parse("""{"type":"thinking","thinking":"reason","signature":"sig-partial"}"""),
        JsonNode.Parse("""{"type":"text","text":"stable text block"}"""),
        JsonNode.Parse("""{"type":"text","text":"original trailing text"}""")), "partial-session");
    var partiallyChangedRequest = JsonNode.Parse("""
    {
      "tools": [{ "name": "lookup" }],
      "messages": [{
        "role": "assistant",
        "content": [
          { "type": "text", "text": "stable text block" },
          { "type": "text", "text": "summarized trailing text" }
        ]
      }]
    }
    """)!;
    var partialRestore = partialCache.Restore(partiallyChangedRequest, "partial-session", ReasoningProtocol.Anthropic);
    Assert(partialRestore.Restored == 1 && partialRestore.CacheMisses == 0 &&
           partiallyChangedRequest["messages"]![0]!["content"]![0]!["signature"]!.GetValue<string>() == "sig-partial",
        "An unchanged text block should restore thinking when another block has changed.");

    using var incompleteCache = CreateCache();
    incompleteCache.CaptureAnthropicContent(new JsonArray(
        JsonNode.Parse("""{"type":"thinking","thinking":"Partial reasoning.","signature":""}"""),
        JsonNode.Parse("""{"type":"tool_use","id":"toolu-incomplete","name":"lookup","input":{}}""")),
        "incomplete-session");
    var incompleteCacheRequest = JsonNode.Parse("""
    {
      "tools": [{ "name": "lookup" }],
      "messages": [{
        "role": "assistant",
        "content": [
          { "type": "thinking", "thinking": "", "signature": "" },
          { "type": "tool_use", "id": "toolu-incomplete", "name": "lookup", "input": {} }
        ]
      }]
    }
    """)!;
    var incompleteCacheResult = incompleteCache.Restore(
        incompleteCacheRequest, "incomplete-session", ReasoningProtocol.Anthropic);
    Assert(incompleteCacheResult.Restored == 0 && incompleteCacheResult.CacheMisses == 1,
        "Incomplete Anthropic thinking blocks must not be cached or replayed.");
}

void TestAnthropicRecoveryAfterCompaction()
{
    using var cache = CreateCache();
    cache.CaptureAnthropicContent(new JsonArray(
        JsonNode.Parse("""{"type":"thinking","thinking":"Saved reasoning.","signature":"saved-signature"}"""),
        JsonNode.Parse("""{"type":"tool_use","id":"toolu-before-compaction","name":"lookup","input":{}}""")),
        "before-compaction");

    var compactedRequest = JsonNode.Parse("""
    {
      "tools": [{ "name": "lookup" }],
      "messages": [{
        "role": "assistant",
        "content": [
          { "type": "thinking", "thinking": "", "signature": "" },
          { "type": "tool_use", "id": "toolu-before-compaction", "name": "lookup", "input": {} }
        ]
      }]
    }
    """)!;
    var result = cache.Restore(compactedRequest, "after-compaction", ReasoningProtocol.Anthropic);
    Assert(result.Restored == 1 &&
           compactedRequest["messages"]![0]!["content"]![0]!["thinking"]!.GetValue<string>() == "Saved reasoning." &&
           compactedRequest["messages"]![0]!["content"]![0]!["signature"]!.GetValue<string>() == "saved-signature",
        "A unique tool-use ID should recover Anthropic thinking after the derived conversation identity changes.");

    var repeatRequest = compactedRequest.DeepClone();
    var repeatResult = cache.Restore(repeatRequest, "after-compaction", ReasoningProtocol.Anthropic);
    Assert(repeatResult.Restored == 0,
        "Recovered Anthropic reasoning should be imported into the new session for later requests.");

    using var ambiguousCache = CreateCache();
    ambiguousCache.CaptureAnthropicContent(new JsonArray(
        JsonNode.Parse("""{"type":"thinking","thinking":"Reasoning A.","signature":"signature-a"}"""),
        JsonNode.Parse("""{"type":"tool_use","id":"reused-tool-id","name":"lookup","input":{}}""")),
        "conversation-a");
    ambiguousCache.CaptureAnthropicContent(new JsonArray(
        JsonNode.Parse("""{"type":"thinking","thinking":"Reasoning B.","signature":"signature-b"}"""),
        JsonNode.Parse("""{"type":"tool_use","id":"reused-tool-id","name":"lookup","input":{}}""")),
        "conversation-b");
    var ambiguousRequest = JsonNode.Parse("""
    {
      "tools": [{ "name": "lookup" }],
      "messages": [{
        "role": "assistant",
        "content": [{ "type": "tool_use", "id": "reused-tool-id", "name": "lookup", "input": {} }]
      }]
    }
    """)!;
    var ambiguousResult = ambiguousCache.Restore(ambiguousRequest, "conversation-c", ReasoningProtocol.Anthropic);
    Assert(ambiguousResult.Restored == 0 && ambiguousResult.CacheMisses == 1 &&
           ambiguousRequest["messages"]![0]!["content"]!.AsArray().Count == 1,
        "A tool-use ID present in multiple sessions must not be used for cross-session recovery.");
}

void TestStreamingCaptures()
{
    using var streamCache = CreateCache();
    var collector = new SseCollector(streamCache, "stream-session");
    var stream = """
    data: {"choices":[{"index":0,"delta":{"reasoning_content":"café","tool_calls":[{"index":0,"id":"call-sse","type":"function","function":{"name":"lookup","arguments":"{}"}}]}}]}

    data: [DONE]

    """;
    var bytes = Encoding.UTF8.GetBytes(stream);
    for (var offset = 0; offset < bytes.Length; offset += 7)
        collector.Push(bytes.AsSpan(offset, Math.Min(7, bytes.Length - offset)));
    collector.Complete();

    var streamRequest = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [{
        "role": "assistant",
        "content": "",
        "tool_calls": [{ "id": "call-sse", "type": "function", "function": { "name": "lookup", "arguments": "{}" } }]
      }]
    }
    """)!;
    streamCache.Restore(streamRequest, "stream-session", ReasoningProtocol.OpenAI);
    Assert(streamRequest["messages"]![0]!["reasoning_content"]!.GetValue<string>() == "café",
        "SSE capture should preserve reasoning across split UTF-8 characters.");

    using var anthropicCache = CreateCache();
    var anthropicCollector = new SseCollector(anthropicCache, "anthropic-stream");
    var anthropicStream = """
    data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

    data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"check"}}

    data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-2"}}

    data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","name":"lookup","input":{}}}

    data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"city\":\"Par"}}

    data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"is\"}"}}

    data: {"type":"content_block_stop","index":1}

    data: {"type":"message_stop"}

    """;
    var anthropicBytes = Encoding.UTF8.GetBytes(anthropicStream);
    for (var offset = 0; offset < anthropicBytes.Length; offset += 13)
        anthropicCollector.Push(anthropicBytes.AsSpan(offset, Math.Min(13, anthropicBytes.Length - offset)));
    anthropicCollector.Complete();

    var anthropicStreamRequest = new JsonObject
    {
        ["tools"] = new JsonArray(new JsonObject { ["name"] = "lookup" }),
        ["messages"] = new JsonArray(new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = new JsonArray(JsonNode.Parse("""
            {"type":"tool_use","name":"lookup","input":{"city":"Paris"}}
            """))
        })
    };
    anthropicCache.Restore(anthropicStreamRequest, "anthropic-stream", ReasoningProtocol.Anthropic);
    Assert(anthropicStreamRequest["messages"]![0]!["content"]![0]!["signature"]!.GetValue<string>() == "sig-2",
        "Anthropic SSE capture should restore signed thinking blocks.");

    var fingerprintOnlyRequest = new JsonObject
    {
        ["messages"] = new JsonArray(new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = new JsonArray(JsonNode.Parse("""
            {"type":"tool_use","name":"lookup","input":{"city":"Paris"}}
            """))
        })
    };
    var fingerprintRestore = anthropicCache.Restore(fingerprintOnlyRequest, "anthropic-stream", ReasoningProtocol.Anthropic);
    Assert(fingerprintRestore.Restored == 1 &&
           fingerprintOnlyRequest["messages"]![0]!["content"]![0]!["signature"]!.GetValue<string>() == "sig-2",
        "Anthropic SSE input_json_delta fragments should rebuild tool_use input for fingerprint matching.");

    using var unfinishedStreamCache = CreateCache();
    var unfinishedCollector = new SseCollector(unfinishedStreamCache, "anthropic-stream-without-stop");
    var unfinishedStream = """
    data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

    data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"captured before EOF"}}

    data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-before-eof"}}

    data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu-before-eof","name":"lookup","input":{}}}
    """;
    var unfinishedBytes = Encoding.UTF8.GetBytes(unfinishedStream);
    for (var offset = 0; offset < unfinishedBytes.Length; offset += 11)
        unfinishedCollector.Push(unfinishedBytes.AsSpan(offset, Math.Min(11, unfinishedBytes.Length - offset)));
    unfinishedCollector.Complete();

    var unfinishedRequest = JsonNode.Parse("""
    {
      "tools": [{ "name": "lookup" }],
      "messages": [{
        "role": "assistant",
        "content": [{ "type": "tool_use", "id": "toolu-before-eof", "name": "lookup", "input": {} }]
      }]
    }
    """)!;
    var unfinishedRestore = unfinishedStreamCache.Restore(
        unfinishedRequest, "anthropic-stream-without-stop", ReasoningProtocol.Anthropic);
    Assert(unfinishedRestore.Restored == 1 &&
           unfinishedRequest["messages"]![0]!["content"]![0]!["thinking"]!.GetValue<string>() ==
               "captured before EOF" &&
           unfinishedRequest["messages"]![0]!["content"]![0]!["signature"]!.GetValue<string>() ==
               "sig-before-eof",
        "Complete Anthropic thinking should be cached when the SSE stream ends without message_stop.");
}

void TestPersistenceAcrossReopen()
{
    var databasePath = NextDbPath();
    using (var cache = CreateCache(databasePath: databasePath))
    {
        cache.CaptureAnthropicContent(new JsonArray(
            JsonNode.Parse("""{"type":"thinking","thinking":"persisted reason","signature":"sig-disk"}"""),
            JsonNode.Parse("""{"type":"tool_use","id":"toolu-disk","name":"lookup","input":{}}""")), "persisted-session");
        cache.CaptureResponse(JsonNode.Parse("""
        { "choices": [{ "message": { "role": "assistant", "content": "stored", "reasoning_content": "stored reason" } }] }
        """)!, "persisted-session");
    }

    using (var restarted = CreateCache(databasePath: databasePath))
    {
        var stats = restarted.GetStats();
        Assert(stats.Sessions == 1 && stats.TotalBytes > 0, "Persisted session metadata should be reloaded.");
        var afterRestartRequest = JsonNode.Parse("""
        {
          "tools": [{ "name": "lookup" }],
          "messages": [{ "role": "assistant", "content": [{ "type": "tool_use", "id": "toolu-disk", "name": "lookup", "input": {} }] }]
        }
        """)!;
        var restartRestore = restarted.Restore(afterRestartRequest, "persisted-session", ReasoningProtocol.Anthropic);
        Assert(restartRestore.Restored == 1 &&
               afterRestartRequest["messages"]![0]!["content"]![0]!["signature"]!.GetValue<string>() == "sig-disk",
            "Signed thinking should survive closing and reopening the SharpCoreDB file.");

        var openAiRequest = JsonNode.Parse("""
        { "messages": [{ "role": "assistant", "content": "stored" }] }
        """)!;
        restarted.Restore(openAiRequest, "persisted-session", ReasoningProtocol.OpenAI);
        Assert(openAiRequest["messages"]![0]!["reasoning_content"]!.GetValue<string>() == "stored reason",
            "OpenAI reasoning should survive closing and reopening the SharpCoreDB file.");
    }
}

void TestWholeSessionEvictionPreservesActiveConversation()
{
    var databasePath = NextDbPath();
    using var cache = CreateCache(maxBytes: 4000, databasePath: databasePath);
    var reasoningA1 = new string('a', 1500);
    var reasoningA2 = new string('b', 1500);
    var reasoningB1 = new string('c', 1500);
    var reasoningB2 = new string('d', 1500);

    cache.CaptureOpenAiMessage(new JsonObject
    {
        ["content"] = "A turn 1",
        ["reasoning_content"] = reasoningA1,
        ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "call-a1" })
    }, "session-A");
    cache.CaptureOpenAiMessage(new JsonObject
    {
        ["content"] = "A turn 2",
        ["reasoning_content"] = reasoningA2,
        ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "call-a2" })
    }, "session-A");

    var afterA = cache.GetStats();
    Assert(afterA.TotalBytes > 4000 && afterA.EvictedSessions == 0,
        "A single active session larger than the budget should be retained as a whole.");

    var activeRequest = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [
        { "role": "assistant", "content": "A turn 1", "tool_calls": [{ "id": "call-a1" }] },
        { "role": "assistant", "content": "A turn 2", "tool_calls": [{ "id": "call-a2" }] }
      ]
    }
    """)!;
    var activeResult = cache.Restore(activeRequest, "session-A", ReasoningProtocol.OpenAI);
    Assert(activeResult.Restored == 2 && activeResult.CacheMisses == 0,
        "The active conversation must keep all reasoning even above the budget.");

    cache.CaptureOpenAiMessage(new JsonObject
    {
        ["content"] = "B turn 1",
        ["reasoning_content"] = reasoningB1,
        ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "call-b1" })
    }, "session-B");

    var afterB = cache.GetStats();
    Assert(afterB.EvictedSessions == 1 && afterB.Sessions == 1 && afterB.TotalBytes <= 4000,
        "Budget pressure should evict the oldest conversation session as a whole.");

    cache.CaptureOpenAiMessage(new JsonObject
    {
        ["content"] = "B turn 2",
        ["reasoning_content"] = reasoningB2,
        ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "call-b2" })
    }, "session-B");
    var afterBSecondTurn = cache.GetStats();
    Assert(afterBSecondTurn.Sessions == 1 && afterBSecondTurn.EvictedSessions == 1,
        "Growing the active session past the budget must not evict the active session.");

    var evictedARequest = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [
        { "role": "assistant", "content": "A turn 1", "tool_calls": [{ "id": "call-a1" }] },
        { "role": "assistant", "content": "A turn 2", "tool_calls": [{ "id": "call-a2" }] }
      ]
    }
    """)!;
    var evictedResult = cache.Restore(evictedARequest, "session-A", ReasoningProtocol.OpenAI);
    Assert(evictedResult.Restored == 0 && evictedResult.CacheMisses == 2,
        "Evicted sessions should no longer be restorable.");

    var sessionBRequest = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [
        { "role": "assistant", "content": "B turn 1", "tool_calls": [{ "id": "call-b1" }] },
        { "role": "assistant", "content": "B turn 2", "tool_calls": [{ "id": "call-b2" }] }
      ]
    }
    """)!;
    var sessionBResult = cache.Restore(sessionBRequest, "session-B", ReasoningProtocol.OpenAI);
    Assert(sessionBResult.Restored == 2 && sessionBResult.CacheMisses == 0,
        "The newest conversation must retain all of its reasoning after evicting older sessions.");
}

void TestIdleSessionExpiry()
{
    var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    using var cache = CreateCache(sessionTtl: TimeSpan.FromHours(1), timeProvider: clock);
    cache.CaptureOpenAiMessage(new JsonObject
    {
        ["content"] = "old turn",
        ["reasoning_content"] = "old reasoning"
    }, "old-session");

    clock.Now = clock.Now.AddHours(2);
    cache.CaptureOpenAiMessage(new JsonObject
    {
        ["content"] = "fresh turn",
        ["reasoning_content"] = "fresh reasoning"
    }, "fresh-session");

    var stats = cache.GetStats();
    Assert(stats.ExpiredSessions == 1 && stats.Sessions == 1,
        "Sessions idle longer than the retention TTL should be removed.");

    var oldRequest = JsonNode.Parse("""{ "messages": [{ "role": "assistant", "content": "old turn" }] }""")!;
    Assert(cache.Restore(oldRequest, "old-session", ReasoningProtocol.OpenAI).CacheMisses == 0 &&
           oldRequest["messages"]![0]!["reasoning_content"] is null,
        "Expired session reasoning must no longer be restored.");

    var freshRequest = JsonNode.Parse("""{ "messages": [{ "role": "assistant", "content": "fresh turn" }] }""")!;
    cache.Restore(freshRequest, "fresh-session", ReasoningProtocol.OpenAI);
    Assert(freshRequest["messages"]![0]!["reasoning_content"]!.GetValue<string>() == "fresh reasoning",
        "The active session should still restore after an idle session is expired.");
}

void TestWrongPasswordQuarantine()
{
    var databasePath = NextDbPath();
    using (var cache = CreateCache(databasePath: databasePath, password: "first-password"))
    {
        cache.CaptureOpenAiMessage(new JsonObject
        {
            ["content"] = "secret content",
            ["reasoning_content"] = "secret reasoning"
        }, "secure-session");
    }

    using (var reopened = CreateCache(databasePath: databasePath, password: "second-password"))
    {
        Assert(reopened.GetStats().Sessions == 0,
            "An unreadable cache database should be replaced with an empty encrypted cache.");
        reopened.CaptureOpenAiMessage(new JsonObject
        {
            ["content"] = "new content",
            ["reasoning_content"] = "new reasoning"
        }, "new-session");
        Assert(reopened.GetStats().Sessions == 1, "The replacement cache should be writable.");
    }

    var backups = Directory.GetFiles(tempRoot, Path.GetFileName(databasePath) + ".unreadable-*")
        .Where(file => !file.EndsWith(".old", StringComparison.Ordinal))
        .ToArray();
    Assert(backups.Length == 1, "The unreadable database should be quarantined instead of deleted.");
}

void TestReasoningBackfillDetectionAndFingerprint()
{
    Assert(ReasoningFingerprint.Fnv1a64("hello") == "a430d84680aabd0b",
        "The reasoning fingerprint should use FNV-1a 64-bit.");
    Assert(ReasoningBackfill.ParseFallbackMode(null) == ReasoningFallbackMode.Placeholder &&
           ReasoningBackfill.ParseFallbackMode("STRIP") == ReasoningFallbackMode.Strip &&
           ReasoningBackfill.ParseFallbackMode("fail") == ReasoningFallbackMode.Fail,
        "REASONING_FALLBACK_MODE should parse placeholder, strip and fail.");

    var payload = JsonNode.Parse(FailingAnthropicRequestJson)!;
    var detected = ReasoningBackfill.DetectMissing(payload.AsObject(), anthropic: true, "deepseek-v4-pro");
    Assert(detected.Count == 2 &&
           detected[0].Index == 1 && detected[0].HasToolUse &&
           detected[1].Index == 3 && !detected[1].HasToolUse &&
           detected.All(turn => turn.Fingerprint.Length == 16),
        "Detection should find every assistant turn missing thinking in a tools request.");

    var disabled = JsonNode.Parse(FailingAnthropicRequestJson)!;
    disabled["thinking"] = new JsonObject { ["type"] = "disabled" };
    Assert(ReasoningBackfill.DetectMissing(disabled.AsObject(), true, "deepseek-v4-pro").Count == 0,
        "Thinking-disabled requests must not trigger reasoning backfill.");

    var modelOnly = JsonNode.Parse("""
    {
      "model": "deepseek-reasoner",
      "messages": [{ "role": "assistant", "content": [{ "type": "text", "text": "answer" }] }]
    }
    """)!.AsObject();
    Assert(ReasoningBackfill.DetectMissing(modelOnly, true, "deepseek-reasoner").Count == 1,
        "A DeepSeek thinking model should enable detection even without tools.");

    var nonThinkingModel = JsonNode.Parse("""
    {
      "model": "deepseek-chat",
      "messages": [{ "role": "assistant", "content": [{ "type": "text", "text": "answer" }] }]
    }
    """)!.AsObject();
    Assert(ReasoningBackfill.DetectMissing(nonThinkingModel, true, "deepseek-chat").Count == 0,
        "A non-thinking model without tools or thinking mode should not trigger detection.");

    var withThinking = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [{ "role": "assistant", "content": [
        { "type": "thinking", "thinking": "already present" },
        { "type": "text", "text": "answer" }
      ] }]
    }
    """)!.AsObject();
    Assert(ReasoningBackfill.DetectMissing(withThinking, true, "deepseek-v4-pro").Count == 0,
        "Assistant turns that already contain a thinking block must be skipped.");

    var openAiPayload = JsonNode.Parse("""
    {
      "model": "deepseek-v4-pro",
      "tools": [{ "type": "function", "function": { "name": "lookup" } }],
      "messages": [
        { "role": "user", "content": "check" },
        { "role": "assistant", "content": "Checking.", "tool_calls": [{ "id": "call-1", "type": "function", "function": { "name": "lookup", "arguments": "{}" } }] },
        { "role": "tool", "tool_call_id": "call-1", "content": "done" }
      ]
    }
    """)!.AsObject();
    var openAiDetected = ReasoningBackfill.DetectMissing(openAiPayload, anthropic: false, "deepseek-v4-pro");
    Assert(openAiDetected.Count == 1 && openAiDetected[0].Index == 1 && openAiDetected[0].HasToolUse,
        "OpenAI-format assistant turns without reasoning_content should be detected.");
    openAiPayload["messages"]![1]!["reasoning_content"] = "present";
    Assert(ReasoningBackfill.DetectMissing(openAiPayload, false, "deepseek-v4-pro").Count == 0,
        "OpenAI-format reasoning_content must satisfy detection.");
}

void TestPlaceholderInjectionAndModes()
{
    var payload = JsonNode.Parse(FailingAnthropicRequestJson)!;
    var detected = ReasoningBackfill.DetectMissing(payload.AsObject(), true, "deepseek-v4-pro");
    var outcome = ReasoningBackfill.ApplyFallback(payload.AsObject(), true, detected, ReasoningFallbackMode.Placeholder);
    Assert(outcome.PlaceholdersInjected == 2 && !outcome.Failed,
        "Placeholder mode should inject one block per missing assistant turn.");
    var messages = payload["messages"]!.AsArray();
    var firstContent = messages[1]!["content"]!.AsArray();
    Assert(firstContent[0]!["type"]!.GetValue<string>() == "thinking" &&
           firstContent[0]!["thinking"]!.GetValue<string>() == "(reasoning omitted)" &&
           firstContent[0]!["signature"] is null &&
           firstContent[1]!["type"]!.GetValue<string>() == "tool_use" &&
           firstContent[1]!["id"]!.GetValue<string>() == "toolu_01ABC" &&
           messages[3]!["content"]![0]!["type"]!.GetValue<string>() == "thinking",
        "The injected Anthropic placeholder must precede tool_use/text blocks and preserve them.");
    Assert(ReasoningBackfill.DetectMissing(payload.AsObject(), true, "deepseek-v4-pro").Count == 0 &&
           ReasoningBackfill.ApplyFallback(payload.AsObject(), true, detected,
               ReasoningFallbackMode.Placeholder).PlaceholdersInjected == 0,
        "Placeholder injection must be idempotent on a second pass.");

    var openAiPayload = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [{ "role": "assistant", "content": "Checking.", "tool_calls": [{ "id": "call-1" }] }]
    }
    """)!.AsObject();
    var openAiDetected = ReasoningBackfill.DetectMissing(openAiPayload, false, "deepseek-v4-pro");
    ReasoningBackfill.ApplyFallback(openAiPayload, false, openAiDetected, ReasoningFallbackMode.Placeholder);
    Assert(openAiPayload["messages"]![0]!["reasoning_content"]!.GetValue<string>() == "(reasoning omitted)" &&
           ReasoningBackfill.DetectMissing(openAiPayload, false, "deepseek-v4-pro").Count == 0,
        "OpenAI placeholder mode should inject reasoning_content and be idempotent.");

    var stringContent = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [{ "role": "assistant", "content": "plain text answer" }]
    }
    """)!.AsObject();
    var stringDetected = ReasoningBackfill.DetectMissing(stringContent, true, "deepseek-v4-pro");
    ReasoningBackfill.ApplyFallback(stringContent, true, stringDetected, ReasoningFallbackMode.Placeholder);
    Assert(stringContent["messages"]![0]!["content"] is JsonArray converted &&
           converted.Count == 2 &&
           converted[0]!["type"]!.GetValue<string>() == "thinking" &&
           converted[1]!["type"]!.GetValue<string>() == "text" &&
           converted[1]!["text"]!.GetValue<string>() == "plain text answer",
        "An Anthropic assistant message with string content should be converted to blocks when injecting.");

    var stripPayload = JsonNode.Parse("""
    {
      "tools": [{ "type": "function" }],
      "messages": [
        { "role": "user", "content": "hello" },
        { "role": "assistant", "content": [{ "type": "text", "text": "synthetic turn" }] },
        { "role": "user", "content": "next" }
      ]
    }
    """)!.AsObject();
    var stripDetected = ReasoningBackfill.DetectMissing(stripPayload, true, "deepseek-v4-pro");
    var stripOutcome = ReasoningBackfill.ApplyFallback(
        stripPayload, true, stripDetected, ReasoningFallbackMode.Strip);
    Assert(stripOutcome.MessagesStripped == 1 && stripOutcome.PlaceholdersInjected == 0 &&
           stripPayload["messages"]!.AsArray().Count == 2,
        "Strip mode should remove an offending assistant turn with no dependent tool results.");

    var dependentPayload = JsonNode.Parse(FailingAnthropicRequestJson)!;
    var dependentDetected = ReasoningBackfill.DetectMissing(dependentPayload.AsObject(), true, "deepseek-v4-pro");
    var dependentOutcome = ReasoningBackfill.ApplyFallback(
        dependentPayload.AsObject(), true, dependentDetected, ReasoningFallbackMode.Strip);
    Assert(dependentOutcome.MessagesStripped == 1 && dependentOutcome.PlaceholdersInjected == 1 &&
           dependentOutcome.StripSkippedByToolResults.Count == 1 &&
           dependentOutcome.StripSkippedByToolResults[0].Index == 1,
        "Strip mode must not remove a tool_use turn that has dependent tool results; it injects a placeholder.");

    var failPayload = JsonNode.Parse(FailingAnthropicRequestJson)!;
    var failDetected = ReasoningBackfill.DetectMissing(failPayload.AsObject(), true, "deepseek-v4-pro");
    var beforeFail = failPayload.ToJsonString();
    var failOutcome = ReasoningBackfill.ApplyFallback(
        failPayload.AsObject(), true, failDetected, ReasoningFallbackMode.Fail);
    Assert(failOutcome.Failed && failOutcome.Error!.Contains("REASONING_MISSING_DETECTED") &&
           failPayload.ToJsonString() == beforeFail,
        "Fail mode should return a clear error without mutating the request.");

    using var cache = CreateCache();
    cache.CaptureAnthropicContent(new JsonArray(
        JsonNode.Parse("""{"type":"thinking","thinking":"cached reasoning","signature":"sig-cache"}"""),
        JsonNode.Parse("""{"type":"tool_use","id":"toolu_01ABC","name":"run_shell","input":{"command":"git status"}}""")),
        "backfill-session");
    cache.CaptureAnthropicContent(new JsonArray(
        JsonNode.Parse("""{"type":"thinking","thinking":"cached text reasoning","signature":"sig-text"}"""),
        JsonNode.Parse("""{"type":"text","text":"The working tree is clean."}""")),
        "backfill-session");
    var cachePayload = JsonNode.Parse(FailingAnthropicRequestJson)!;
    var cacheDetected = ReasoningBackfill.DetectMissing(cachePayload.AsObject(), true, "deepseek-v4-pro");
    cache.Restore(cachePayload, "backfill-session", ReasoningProtocol.Anthropic, "corr-cache");
    var afterRestore = ReasoningBackfill.ApplyFallback(
        cachePayload.AsObject(), true, cacheDetected, ReasoningFallbackMode.Placeholder);
    Assert(afterRestore.PlaceholdersInjected == 0 &&
           cachePayload["messages"]![1]!["content"]![0]!["thinking"]!.GetValue<string>() == "cached reasoning" &&
           cachePayload["messages"]![1]!["content"]![0]!["signature"]!.GetValue<string>() == "sig-cache",
        "A cache hit should rehydrate the original thinking instead of injecting a placeholder.");

    using var fnvCache = CreateCache();
    fnvCache.CaptureAnthropicContent(new JsonArray(
        JsonNode.Parse("""{"type":"thinking","thinking":"fnv reasoning","signature":"sig-fnv"}"""),
        JsonNode.Parse("""{"type":"text","text":"alpha"}"""),
        JsonNode.Parse("""{"type":"text","text":"beta"}""")), "fnv-session");
    var reordered = JsonNode.Parse("""
    {
      "tools": [{ "name": "lookup" }],
      "messages": [{ "role": "assistant", "content": [
        { "type": "text", "text": "beta" },
        { "type": "text", "text": "alpha" }
      ] }]
    }
    """)!;
    var fnvResult = fnvCache.Restore(reordered, "fnv-session", ReasoningProtocol.Anthropic);
    Assert(fnvResult.Restored == 1 &&
           reordered["messages"]![0]!["content"]![0]!["thinking"]!.GetValue<string>() == "fnv reasoning",
        "FNV-1a fingerprint lookup should survive reordered content blocks.");
}

void TestPersistentCacheLimitsAndSweeper()
{
    var defaults = new ReasoningCacheOptions { DatabasePath = "x", Password = "y" };
    Assert(defaults.SessionTtl == TimeSpan.FromHours(24) && defaults.MaxItems == 10_000,
        "Default cache TTL should be 24 hours with a 10,000 entry capacity.");

    var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    using (var cache = CreateCache(maxItems: 2, timeProvider: clock, sessionTtl: TimeSpan.FromHours(24)))
    {
        for (var i = 1; i <= 3; i++)
        {
            cache.CaptureOpenAiMessage(new JsonObject
            {
                ["content"] = $"turn {i}",
                ["reasoning_content"] = $"reasoning {i}"
            }, $"item-session-{i}");
            clock.Now = clock.Now.AddMinutes(1);
        }
        var stats = cache.GetStats();
        Assert(stats.Entries == 2 && stats.Sessions == 2 && stats.EvictedSessions == 1,
            "The item capacity should evict the least-recently-used session as a whole.");

        var evicted = JsonNode.Parse("""
        { "tools": [{ "type": "function" }], "messages": [{ "role": "assistant", "content": "turn 1" }] }
        """)!;
        Assert(cache.Restore(evicted, "item-session-1", ReasoningProtocol.OpenAI).Restored == 0,
            "The session evicted by the item cap should no longer restore reasoning.");

        clock.Now = clock.Now.AddHours(25);
        cache.Sweep();
        var swept = cache.GetStats();
        Assert(swept.Sessions == 0 && swept.Entries == 0 && swept.ExpiredSessions == 2,
            "The background sweeper entry point should expire idle sessions and release entries.");
    }

    var databasePath = NextDbPath();
    using (var first = CreateCache(databasePath: databasePath, maxItems: 5))
    {
        first.CaptureOpenAiMessage(new JsonObject
        {
            ["content"] = "persisted entry",
            ["reasoning_content"] = "persisted reasoning"
        }, "metadata-session");
    }
    using (var reopened = CreateCache(databasePath: databasePath, maxItems: 5))
    {
        var stats = reopened.GetStats();
        Assert(stats.Sessions == 1 && stats.Entries == 1,
            "The persisted entry count should be reloaded from the database.");
    }
}

void TestSchemaUpgradeFromOldSessionsTable()
{
    var databasePath = NextDbPath();
    var services = new ServiceCollection();
    services.AddSharpCoreDB();
    using (var provider = services.BuildServiceProvider())
    {
        var factory = provider.GetRequiredService<DatabaseFactory>();
        var db = factory.Create(databasePath, "old-password");
        db.ExecuteSQL("""
            CREATE TABLE reasoning_sessions (
                session_id TEXT PRIMARY KEY,
                bytes INTEGER NOT NULL,
                created_at INTEGER NOT NULL,
                last_used INTEGER NOT NULL
            )
            """);
        db.ExecuteSQL("CREATE TABLE reasoning_blobs (session_id TEXT PRIMARY KEY, payload TEXT NOT NULL)");
        (db as IDisposable)?.Dispose();
    }

    using var cache = CreateCache(databasePath: databasePath, password: "old-password");
    cache.CaptureOpenAiMessage(new JsonObject
    {
        ["content"] = "new turn",
        ["reasoning_content"] = "new reason"
    }, "upgraded-session");
    var stats = cache.GetStats();
    Assert(stats.Sessions == 1 && stats.Entries == 1 && stats.EvictedSessions == 0,
        "Old cache files without the entries column should be upgraded in place via ALTER TABLE.");
}

async Task TestReproOldProxyReturns400NewProxyReturns200Async()
{
    var legacyHandler = new StrictDeepSeekHandler();
    var legacyFactory = new StubHttpClientFactory(legacyHandler);
    using var legacyCache = CreateCache();
    var legacyConfiguration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["DEEPSEEK_API_KEY"] = "test-key" })
        .Build();

    var legacyRequest = JsonNode.Parse(FailingAnthropicRequestJson)!;
    var legacyNormalizer = new ProtocolNormalizer(legacyConfiguration);
    legacyNormalizer.Normalize(legacyRequest, anthropic: true);
    var legacyRestore = legacyCache.Restore(legacyRequest, "repro-session", ReasoningProtocol.Anthropic);
    Assert(legacyRestore.CacheMisses == 2, "The reproduced payload should miss the empty legacy cache.");
    using (var legacyClient = legacyFactory.CreateClient(ProxyService.HttpClientName))
    {
        using var legacyMessage = new HttpRequestMessage(
            HttpMethod.Post, new Uri("https://api.deepseek.com/anthropic/v1/messages"))
        {
            Content = new StringContent(legacyRequest.ToJsonString(), Encoding.UTF8, "application/json")
        };
        using var legacyResponse = await legacyClient.SendAsync(legacyMessage);
        var legacyBody = await legacyResponse.Content.ReadAsStringAsync();
        Assert((int)legacyResponse.StatusCode == 400 &&
               legacyBody.Contains("content[].thinking", StringComparison.Ordinal),
            "The old proxy behavior (cache miss leaves the turn unchanged) must reproduce DeepSeek's 400.");
    }

    var handler = new StrictDeepSeekHandler();
    var factory = new StubHttpClientFactory(handler);
    using var cache = CreateCache();
    var configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DEEPSEEK_API_KEY"] = "test-key",
            ["REASONING_FALLBACK_MODE"] = "placeholder"
        })
        .Build();
    var metrics = new ProxyMetrics();
    var proxy = new ProxyService(factory, cache, configuration, NullLogger<ProxyService>.Instance,
        metrics: metrics);

    var result = await SendAsync(proxy, "/anthropic/v1/messages", FailingAnthropicRequestJson);
    Assert(result.Status == 200,
        "The new proxy must repair the same failing payload with placeholders and return 200.");
    var forwarded = JsonNode.Parse(handler.Requests[^1].Body)!;
    var assistantTurns = forwarded["messages"]!.AsArray()
        .OfType<JsonObject>()
        .Where(message => message["role"]?.GetValue<string>() == "assistant")
        .ToArray();
    Assert(assistantTurns.Length == 2 &&
           assistantTurns.All(message => message["content"] is JsonArray content &&
               content.OfType<JsonObject>().Any(block =>
                   block["type"]?.GetValue<string>() == "thinking" &&
                   block["thinking"]?.GetValue<string>() == "(reasoning omitted)")),
        "Every assistant turn in the repaired request should carry a placeholder thinking block.");
    var rendered = metrics.Render();
    Assert(rendered.Contains("reasoning_placeholders_injected_total 2", StringComparison.Ordinal) &&
           rendered.Contains("reasoning_cache_misses_total 2", StringComparison.Ordinal),
        "The /metrics output should expose placeholder and cache-miss counters.");
}

async Task TestProxyFallbackModesEndToEndAsync()
{
    var failHandler = new StrictDeepSeekHandler();
    var failFactory = new StubHttpClientFactory(failHandler);
    using (var failCache = CreateCache())
    {
        var failConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DEEPSEEK_API_KEY"] = "test-key",
                ["REASONING_FALLBACK_MODE"] = "fail"
            })
            .Build();
        var failProxy = new ProxyService(failFactory, failCache, failConfiguration,
            NullLogger<ProxyService>.Instance);
        var failed = await SendAsync(failProxy, "/anthropic/v1/messages", FailingAnthropicRequestJson);
        Assert(failed.Status == 422 && failed.Body.Contains("REASONING_MISSING_DETECTED", StringComparison.Ordinal) &&
               failHandler.Requests.Count == 0,
            "Fail mode should return a proxy-side 422 error without forwarding the request.");
    }

    var stripHandler = new StrictDeepSeekHandler();
    var stripFactory = new StubHttpClientFactory(stripHandler);
    using (var stripCache = CreateCache())
    {
        var stripConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DEEPSEEK_API_KEY"] = "test-key",
                ["REASONING_FALLBACK_MODE"] = "strip"
            })
            .Build();
        var stripProxy = new ProxyService(stripFactory, stripCache, stripConfiguration,
            NullLogger<ProxyService>.Instance);
        var stripBody = """
        {
          "model": "deepseek-v4-pro",
          "max_tokens": 1000,
          "tools": [{ "name": "run_shell", "input_schema": { "type": "object" } }],
          "messages": [
            { "role": "user", "content": "hello" },
            { "role": "assistant", "content": [{ "type": "text", "text": "synthetic completion notice" }] },
            { "role": "user", "content": "continue" }
          ]
        }
        """;
        var stripped = await SendAsync(stripProxy, "/anthropic/v1/messages", stripBody);
        Assert(stripped.Status == 200, "Strip mode should remove an unneeded assistant turn and succeed.");
        var forwarded = JsonNode.Parse(stripHandler.Requests[^1].Body)!;
        Assert(forwarded["messages"]!.AsArray().Count == 2 &&
               forwarded["messages"]!.AsArray().All(message =>
                   message!["role"]!.GetValue<string>() != "assistant"),
            "Strip mode should remove the offending assistant message from the forwarded history.");
    }
}

void TestSessionIdentity()
{
    var turnOne = JsonNode.Parse("""
    { "messages": [
        { "role": "system", "content": "system v1" },
        { "role": "user", "content": "hello" }
    ] }
    """)!;
    var turnTwo = JsonNode.Parse("""
    { "messages": [
        { "role": "system", "content": "system v2 with changing details" },
        { "role": "user", "content": "hello" },
        { "role": "assistant", "content": "hi" },
        { "role": "user", "content": "next question" }
    ] }
    """)!;
    var otherConversation = JsonNode.Parse("""
    { "messages": [{ "role": "user", "content": "different" }] }
    """)!;

    Assert(SessionIdentity.Resolve(null, turnOne) == SessionIdentity.Resolve(null, turnTwo),
        "Fallback session identity should stay stable while a conversation grows or the system prompt changes.");
    Assert(SessionIdentity.Resolve(null, turnOne) != SessionIdentity.Resolve(null, otherConversation),
        "Different first user messages should produce different fallback session identities.");

    var headerIdentity = SessionIdentity.Resolve("client-conversation-123", turnOne);
    Assert(headerIdentity == SessionIdentity.Resolve("client-conversation-123", turnTwo) &&
           headerIdentity != SessionIdentity.Resolve(null, turnOne),
        "The X-Conversation-Id header should override fallback identity derivation.");

    var derived = ReasoningCacheOptions.DerivePasswordFromApiKey("api-key-one");
    Assert(derived.Length == 64 && derived != "api-key-one" &&
           derived == ReasoningCacheOptions.DerivePasswordFromApiKey("api-key-one") &&
           derived != ReasoningCacheOptions.DerivePasswordFromApiKey("api-key-two"),
        "The default database key should be a deterministic, domain-separated derivation of the API key.");
}

async Task TestProxyEndToEndAsync()
{
    using var cache = CreateCache();
    var responses = new Queue<string>([
        """
        {"choices":[{"message":{"content":"Searching.","reasoning_content":"Need to search.","tool_calls":[{"id":"call-e2e","type":"function","function":{"name":"lookup","arguments":"{}"}}]}}]}
        """,
        """
        {"choices":[{"message":{"content":"Done.","reasoning_content":"Finished."}}]}
        """
    ]);
    var handler = new RecordingHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(responses.Dequeue(), Encoding.UTF8, "application/json")
    });
    var factory = new StubHttpClientFactory(handler);
    var configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["DEEPSEEK_API_KEY"] = "test-key" })
        .Build();
    var proxy = new ProxyService(factory, cache, configuration, NullLogger<ProxyService>.Instance);

    var firstBody = """
    {"model":"deepseek-flash","tools":[{"type":"function","function":{"name":"lookup"}}],"messages":[{"role":"user","content":"What is the weather?"}]}
    """;
    var first = await SendAsync(proxy, "/v1/chat/completions", firstBody);
    Assert(first.Status == 200 && first.Body.Contains("Need to search."),
        "The proxy should forward the upstream response unchanged.");

    var secondBody = """
    {"model":"deepseek-flash","tools":[{"type":"function","function":{"name":"lookup"}}],"messages":[{"role":"user","content":"What is the weather?"},{"role":"assistant","content":"Searching.","tool_calls":[{"id":"call-e2e","type":"function","function":{"name":"lookup","arguments":"{}"}}]},{"role":"tool","tool_call_id":"call-e2e","content":"sunny"}]}
    """;
    var second = await SendAsync(proxy, "/v1/chat/completions", secondBody);
    Assert(second.Status == 200, "The second proxy request should succeed.");

    Assert(factory.RequestedNames.Count == 2 && factory.RequestedNames.All(name => name == ProxyService.HttpClientName),
        "ProxyService should resolve its HTTP client through IHttpClientFactory by name.");
    Assert(handler.Requests[0].Uri == new Uri("https://api.deepseek.com/v1/chat/completions"),
        "Requests should be forwarded to the DeepSeek chat completions endpoint.");
    Assert(handler.Requests[0].Authorization == "Bearer test-key",
        "The proxy should replace client credentials with DEEPSEEK_API_KEY.");
    var forwardedSecond = JsonNode.Parse(handler.Requests[1].Body)!;
    Assert(forwardedSecond["messages"]![1]!["reasoning_content"]!.GetValue<string>() == "Need to search.",
        "The proxy should restore captured reasoning into the follow-up request sent upstream.");
}

async Task TestAnthropicProxyEndToEndAsync()
{
    using var cache = CreateCache();
    var responses = new Queue<string>([
        """
        {"id":"msg-1","content":[{"type":"thinking","thinking":"Original reasoning.","signature":"valid-signature"},{"type":"tool_use","id":"toolu-proxy","name":"lookup","input":{}}]}
        """,
        """
        {"id":"msg-2","content":[{"type":"text","text":"Done."}]}
        """
    ]);
    var handler = new RecordingHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(responses.Dequeue(), Encoding.UTF8, "application/json")
    });
    var factory = new StubHttpClientFactory(handler);
    var configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["DEEPSEEK_API_KEY"] = "test-key" })
        .Build();
    var proxy = new ProxyService(factory, cache, configuration, NullLogger<ProxyService>.Instance);

    var firstBody = """
    {"model":"deepseek-v4-pro","max_tokens":1000,"thinking":{"type":"enabled","budget_tokens":1024},"tools":[{"name":"lookup","input_schema":{"type":"object"}}],"messages":[{"role":"user","content":"Find the answer."}]}
    """;
    await SendAsync(proxy, "/anthropic/v1/messages", firstBody);

    var followUpBody = """
    {"model":"deepseek-v4-pro","max_tokens":1000,"thinking":{"type":"enabled","budget_tokens":1024},"tools":[{"name":"lookup","input_schema":{"type":"object"}}],"messages":[{"role":"user","content":"Summary after context compaction: Find the answer."},{"role":"assistant","content":[{"type":"thinking","thinking":"modified by client","signature":"invalid-signature"},{"type":"tool_use","id":"toolu-proxy","name":"lookup","input":{}}]},{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu-proxy","content":"Found it."}]}]}
    """;
    var followUp = await SendAsync(proxy, "/anthropic/v1/messages", followUpBody);
    Assert(followUp.Status == 200,
        "Anthropic follow-up requests should remain successful after the proxy restores cached thinking.");
    var forwarded = JsonNode.Parse(handler.Requests[1].Body)!;
    Assert(forwarded["messages"]![1]!["content"]![0]!["thinking"]!.GetValue<string>() == "Original reasoning." &&
           forwarded["messages"]![1]!["content"]![0]!["signature"]!.GetValue<string>() == "valid-signature",
        "The Anthropic endpoint should forward the original cached thinking and signature.");
    Assert(handler.Requests[1].Uri == new Uri("https://api.deepseek.com/anthropic/v1/messages") &&
           handler.Requests[1].ApiKey == "test-key",
        "Anthropic requests should use the Anthropic endpoint and the configured API key.");
}

async Task<(int Status, string Body)> SendAsync(ProxyService proxy, string path, string json)
{
    var bytes = Encoding.UTF8.GetBytes(json);
    var context = new DefaultHttpContext();
    context.Request.Method = "POST";
    context.Request.Path = path;
    context.Request.ContentType = "application/json";
    context.Request.ContentLength = bytes.Length;
    context.Request.Body = new MemoryStream(bytes);
    context.Response.Body = new MemoryStream();
    await proxy.ForwardAsync(context);
    context.Response.Body.Position = 0;
    using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
    return (context.Response.StatusCode, await reader.ReadToEndAsync());
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed record RecordedRequest(string Method, Uri? Uri, string? Authorization, string? ApiKey, string Body);

sealed class StrictDeepSeekHandler : HttpMessageHandler
{
    public List<RecordedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? ""
            : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new RecordedRequest(
            request.Method.Method,
            request.RequestUri,
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("x-api-key", out var apiKeys) ? string.Join(",", apiKeys) : null,
            body));

        var anthropic = request.RequestUri?.AbsolutePath.Contains("/anthropic/", StringComparison.OrdinalIgnoreCase) == true;
        JsonObject? root = null;
        try { root = JsonNode.Parse(body) as JsonObject; } catch (System.Text.Json.JsonException) { }
        var toolsActive = root?["tools"] is JsonArray { Count: > 0 };
        var thinkingDisabled = root?["thinking"]?["type"]?.GetValue<string>() == "disabled";
        if (toolsActive && !thinkingDisabled && root?["messages"] is JsonArray messages)
        {
            foreach (var node in messages)
            {
                if (node is not JsonObject message ||
                    message["role"]?.GetValue<string>() != "assistant") continue;
                var missing = anthropic
                    ? !(message["content"] is JsonArray content &&
                        content.OfType<JsonObject>().Any(block =>
                            block["type"]?.GetValue<string>() == "thinking" &&
                            !string.IsNullOrWhiteSpace(block["thinking"]?.GetValue<string>())))
                    : string.IsNullOrWhiteSpace(message["reasoning_content"]?.GetValue<string>());
                if (!missing) continue;
                var error = anthropic
                    ? "The `content[].thinking` in the thinking mode must be passed back to the API."
                    : "The `reasoning_content` in the thinking mode must be passed back to the API.";
                var errorPayload = new JsonObject
                {
                    ["type"] = "error",
                    ["error"] = new JsonObject
                    {
                        ["type"] = "invalid_request_error",
                        ["message"] = error
                    }
                };
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(errorPayload.ToJsonString(), Encoding.UTF8, "application/json")
                };
            }
        }

        var okBody = anthropic
            ? """{"id":"msg-ok","content":[{"type":"text","text":"ok"}]}"""
            : """{"choices":[{"message":{"content":"ok"}}]}""";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(okBody, Encoding.UTF8, "application/json")
        };
    }
}

sealed class RecordingHandler(Func<HttpResponseMessage> responder) : HttpMessageHandler
{
    public List<RecordedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? ""
            : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new RecordedRequest(
            request.Method.Method,
            request.RequestUri,
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("x-api-key", out var apiKeys) ? string.Join(",", apiKeys) : null,
            body));
        return responder();
    }
}

sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public List<string> RequestedNames { get; } = [];

    public HttpClient CreateClient(string name)
    {
        RequestedNames.Add(name);
        return new HttpClient(handler, disposeHandler: false);
    }
}
