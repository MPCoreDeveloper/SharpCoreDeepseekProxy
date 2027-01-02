using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharpCoreDB;
using SharpCoreDB.Interfaces;

namespace SharpCoreDeepseekProxy;

public sealed class ReasoningCache : IDisposable
{
    private const string AmbiguousEntryId = "\u001eambiguous\u001e";
    private const string SelectBlobSql = "SELECT payload FROM reasoning_blobs WHERE session_id = @session_id";
    private const string SelectAnthropicRecoverySql =
        "SELECT b.session_id, b.payload FROM reasoning_blobs b " +
        "JOIN reasoning_sessions s ON s.session_id = b.session_id " +
        "WHERE b.session_id <> @current_session_id AND s.last_used >= @cutoff";
    private const string UpsertBlobSql =
        "INSERT INTO reasoning_blobs (session_id, payload) VALUES (@session_id, @payload) " +
        "ON CONFLICT(session_id) DO UPDATE SET payload = excluded.payload";
    private const string UpsertSessionSql =
        "INSERT INTO reasoning_sessions (session_id, bytes, entries, created_at, last_used) " +
        "VALUES (@session_id, @bytes, @entries, @created_at, @last_used) " +
        "ON CONFLICT(session_id) DO UPDATE SET bytes = excluded.bytes, entries = excluded.entries, last_used = excluded.last_used";
    private const string UpdateSessionEntriesSql =
        "UPDATE reasoning_sessions SET entries = @entries WHERE session_id = @session_id";
    private const string TouchSessionSql =
        "UPDATE reasoning_sessions SET last_used = @last_used WHERE session_id = @session_id";
    private const string SelectExpiredSql =
        "SELECT session_id FROM reasoning_sessions WHERE last_used < @cutoff AND session_id <> @current_session_id";
    private const string SelectEvictionCandidatesSql =
        "SELECT session_id, bytes, entries FROM reasoning_sessions WHERE session_id <> @current_session_id ORDER BY last_used ASC";
    private const string DeleteBlobSql = "DELETE FROM reasoning_blobs WHERE session_id = @session_id";
    private const string DeleteSessionSql = "DELETE FROM reasoning_sessions WHERE session_id = @session_id";

    private readonly ReasoningCacheOptions _options;
    private readonly ILogger<ReasoningCache>? _logger;
    private readonly ServiceProvider _provider;
    private readonly IDatabase _db;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _sessionBytes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sessionEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastTouchedMilliseconds = new(StringComparer.Ordinal);
    private long _totalBytes;
    private long _totalEntries;
    private long _nextMaintenanceAtUnix;
    private long _nextBudgetWarningAtUnix;
    private long _restored;
    private long _cacheMisses;
    private long _evictedSessions;
    private long _expiredSessions;
    private bool _disposed;

    public ReasoningCache(ReasoningCacheOptions options, ILogger<ReasoningCache>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DatabasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Password);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxTotalBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxItems);
        if (options.SessionTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "SessionTtl must be positive.");
        if (options.MaintenanceInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MaintenanceInterval must be positive.");
        if (options.TouchInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "TouchInterval must not be negative.");

        _options = options;
        _logger = logger;
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        var factory = _provider.GetRequiredService<DatabaseFactory>();
        _db = OpenDatabase(factory, options.DatabasePath, options.Password);
        EnsureSchema();
        LoadSessionMetadata();
        RunMaintenance(currentSessionId: null, force: true);
    }

    public ReasoningRestoreResult Restore(
        JsonNode? request,
        string sessionId,
        ReasoningProtocol protocol,
        string? correlationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (request is not JsonObject root || root["messages"] is not JsonArray messages)
            return new ReasoningRestoreResult(0, 0);

        lock (_gate)
        {
            ThrowIfDisposed();
            var model = GetString(root["model"]);
            var requiresReasoningReplay =
                ReasoningBackfill.IsThinkingReplayRequired(root, model) ||
                (root["tools"] is JsonArray { Count: > 0 } && !IsThinkingDisabled(root));
            var state = LoadSession(sessionId);
            var restored = 0;
            var misses = 0;
            var imported = false;
            Dictionary<string, AnthropicRecoveryCandidate?>? recoveryIndex = null;
            foreach (var node in messages)
            {
                if (node is not JsonObject message || GetString(message["role"]) != "assistant") continue;
                bool restoredThisMessage;
                if (protocol == ReasoningProtocol.Anthropic)
                {
                    if (message["content"] is not JsonArray content) restoredThisMessage = false;
                    else
                    {
                        var serialized = FindAnthropic(state, content);
                        restoredThisMessage = RestoreAnthropic(message, content, serialized);
                        if (serialized is null && !IsThinkingDisabled(root) &&
                            AnthropicToolIds(content).Any())
                        {
                            recoveryIndex ??= LoadAnthropicRecoveryIndex(sessionId);
                            var candidate = FindAnthropicRecovery(content, recoveryIndex);
                            if (candidate is not null)
                            {
                                restoredThisMessage = RestoreAnthropic(message, content, candidate.Payload);
                                if (message["content"] is JsonArray recoveredContent)
                                    imported |= CaptureAnthropicContentCore(state, recoveredContent);
                                _logger?.LogInformation(
                                    "Recovered Anthropic reasoning for session {Session} from cached session {SourceSession} using an unambiguous tool-use ID.",
                                    ShortId(sessionId), ShortId(candidate.SessionId));
                            }
                        }
                    }
                }
                else
                {
                    if (GetString(message["reasoning_content"]) is { Length: > 0 }) continue;
                    restoredThisMessage = RestoreOpenAi(state, message);
                }

                if (restoredThisMessage)
                {
                    restored++;
                    _logger?.LogInformation(
                        "REASONING_CACHE_HIT Restored cached reasoning for session {Session} protocol={Protocol} correlationId={CorrelationId}",
                        ShortId(sessionId), protocol, correlationId ?? "");
                }
                else if (requiresReasoningReplay &&
                         (protocol != ReasoningProtocol.Anthropic ||
                          message["content"] is not JsonArray content ||
                          !HasCompleteThinkingContent(content)))
                    misses++;
            }

            if (imported)
            {
                SaveSession(sessionId, state);
                RunMaintenance(sessionId);
            }
            else if (restored > 0 || misses > 0)
            {
                TouchSession(sessionId);
            }
            _restored += restored;
            _cacheMisses += misses;
            return new ReasoningRestoreResult(restored, misses);
        }
    }

    public void CaptureResponse(JsonNode? response, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (response is not JsonObject root) return;
        lock (_gate)
        {
            ThrowIfDisposed();
            var state = LoadSession(sessionId);
            var changed = false;
            if (root["choices"] is JsonArray choices)
            {
                foreach (var choice in choices)
                {
                    if (choice?["message"] is JsonObject message && CaptureOpenAiMessageCore(state, message))
                        changed = true;
                }
            }
            if (root["content"] is JsonArray content && CaptureAnthropicContentCore(state, content))
                changed = true;
            if (!changed) return;
            SaveSession(sessionId, state);
            RunMaintenance(sessionId);
        }
    }

    public void CaptureOpenAiMessage(JsonObject message, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            ThrowIfDisposed();
            var state = LoadSession(sessionId);
            if (!CaptureOpenAiMessageCore(state, message)) return;
            SaveSession(sessionId, state);
            RunMaintenance(sessionId);
        }
    }

    public void CaptureAnthropicContent(JsonArray content, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            ThrowIfDisposed();
            var state = LoadSession(sessionId);
            if (!CaptureAnthropicContentCore(state, content)) return;
            SaveSession(sessionId, state);
            RunMaintenance(sessionId);
        }
    }

    public ReasoningCacheStats GetStats()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return new ReasoningCacheStats(
                _sessionBytes.Count,
                _totalBytes,
                _options.MaxTotalBytes,
                _totalEntries,
                _options.MaxItems,
                _restored,
                _cacheMisses,
                _evictedSessions,
                _expiredSessions);
        }
    }

    public void Sweep()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            RunMaintenance(currentSessionId: null, force: true);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                (_db as IDisposable)?.Dispose();
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Could not close the reasoning database cleanly.");
            }
            _provider.Dispose();
        }
    }

    private IDatabase OpenDatabase(DatabaseFactory factory, string path, string password)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        try
        {
            return factory.Create(path, password);
        }
        catch (Exception exception) when (exception is CryptographicException or InvalidDataException)
        {
            var backupPath = QuarantineDatabase(path);
            _logger?.LogWarning(exception,
                "Reasoning database at {Path} could not be decrypted or parsed; it was moved to {BackupPath} and a fresh cache is created.",
                path, backupPath);
            return factory.Create(path, password);
        }
    }

    private static string QuarantineDatabase(string path)
    {
        var backupPath = $"{path}.unreadable-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        if (File.Exists(path))
        {
            try
            {
                File.Move(path, backupPath, overwrite: true);
            }
            catch (IOException)
            {
                File.Delete(path);
            }
        }
        foreach (var sidecar in new[] { path + ".txn.bak", path + ".lock" })
        {
            try
            {
                if (File.Exists(sidecar)) File.Move(sidecar, backupPath + Path.GetExtension(sidecar) + ".old", overwrite: true);
            }
            catch (IOException)
            {
                // A stale lock file does not stop SharpCoreDB from opening the new database.
            }
        }
        return backupPath;
    }

    private void EnsureSchema()
    {
        _db.ExecuteSQL("""
            CREATE TABLE IF NOT EXISTS reasoning_sessions (
                session_id TEXT PRIMARY KEY,
                bytes INTEGER NOT NULL,
                entries INTEGER NOT NULL DEFAULT 0,
                created_at INTEGER NOT NULL,
                last_used INTEGER NOT NULL
            )
            """);
        EnsureEntriesColumn();
        _db.ExecuteSQL("CREATE INDEX IF NOT EXISTS ix_reasoning_sessions_last_used ON reasoning_sessions (last_used)");
        _db.ExecuteSQL("""
            CREATE TABLE IF NOT EXISTS reasoning_blobs (
                session_id TEXT PRIMARY KEY,
                payload TEXT NOT NULL
            )
            """);
    }

    private void EnsureEntriesColumn()
    {
        try
        {
            _db.ExecuteQuery("SELECT entries FROM reasoning_sessions");
            return;
        }
        catch (Exception)
        {
            // Older cache files predate the entries column; add it in place.
        }

        try
        {
            _db.ExecuteSQL("ALTER TABLE reasoning_sessions ADD COLUMN entries INTEGER NOT NULL DEFAULT 0");
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Could not add the entries column to the reasoning session table.");
        }
    }

    private void LoadSessionMetadata()
    {
        List<Dictionary<string, object>> rows;
        var hasEntriesColumn = true;
        try
        {
            rows = _db.ExecuteQuery("SELECT session_id, bytes, entries FROM reasoning_sessions");
        }
        catch (Exception)
        {
            hasEntriesColumn = false;
            rows = _db.ExecuteQuery("SELECT session_id, bytes FROM reasoning_sessions");
        }

        foreach (var row in rows)
        {
            if (row.TryGetValue("session_id", out var idValue) && idValue is string sessionId &&
                row.TryGetValue("bytes", out var bytesValue))
            {
                var bytes = Convert.ToInt64(bytesValue);
                var entries = hasEntriesColumn && row.TryGetValue("entries", out var entriesValue)
                    ? Convert.ToInt64(entriesValue)
                    : 0;
                if (entries == 0 && hasEntriesColumn)
                {
                    entries = LoadSession(sessionId).Entries.Count;
                    if (entries > 0)
                    {
                        try
                        {
                            _db.ExecuteSQL(UpdateSessionEntriesSql,
                                Parameters(("@entries", entries), ("@session_id", sessionId)));
                        }
                        catch (Exception exception)
                        {
                            _logger?.LogWarning(exception,
                                "Could not backfill the entry count for cached session {Session}.", ShortId(sessionId));
                        }
                    }
                }
                _sessionBytes[sessionId] = bytes;
                _sessionEntries[sessionId] = entries;
                _totalBytes += bytes;
                _totalEntries += entries;
            }
        }
        _logger?.LogInformation(
            "Opened reasoning database {Path} with {Sessions} session(s), {Entries} cached entries and {Bytes} cached byte(s).",
            _options.DatabasePath, _sessionBytes.Count, _totalEntries, _totalBytes);
    }

    private SessionState LoadSession(string sessionId)
    {
        var rows = _db.ExecuteQuery(SelectBlobSql, Parameters(("@session_id", sessionId)));
        if (rows.Count == 0 || !rows[0].TryGetValue("payload", out var payloadValue) || payloadValue is not string json)
            return new SessionState();
        try
        {
            var state = JsonSerializer.Deserialize<SessionState>(json);
            if (state is { Version: 1 })
            {
                state.Normalize();
                return state;
            }
            _logger?.LogWarning("Reasoning session {Session} has an unsupported format and was ignored.", ShortId(sessionId));
        }
        catch (JsonException exception)
        {
            _logger?.LogWarning(exception, "Reasoning session {Session} could not be parsed and was ignored.", ShortId(sessionId));
        }
        return new SessionState();
    }

    private void SaveSession(string sessionId, SessionState state)
    {
        var json = JsonSerializer.Serialize(state);
        var bytes = Encoding.UTF8.GetByteCount(json);
        var entries = state.Entries.Count;
        var now = NowUnixSeconds();
        _db.BeginStorageTransactionOnly();
        try
        {
            _db.ExecuteSQL(UpsertBlobSql, Parameters(("@session_id", sessionId), ("@payload", json)));
            _db.ExecuteSQL(UpsertSessionSql, Parameters(
                ("@session_id", sessionId), ("@bytes", bytes), ("@entries", entries),
                ("@created_at", now), ("@last_used", now)));
            _db.CommitStorageTransaction();
        }
        catch
        {
            _db.RollbackStorageTransaction();
            throw;
        }

        if (_sessionBytes.TryGetValue(sessionId, out var previousBytes)) _totalBytes -= previousBytes;
        if (_sessionEntries.TryGetValue(sessionId, out var previousEntries)) _totalEntries -= previousEntries;
        _sessionBytes[sessionId] = bytes;
        _sessionEntries[sessionId] = entries;
        _totalBytes += bytes;
        _totalEntries += entries;
        _lastTouchedMilliseconds[sessionId] = _options.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds();
    }

    private void TouchSession(string sessionId)
    {
        if (!_sessionBytes.ContainsKey(sessionId)) return;
        var nowMilliseconds = _options.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        if (_lastTouchedMilliseconds.TryGetValue(sessionId, out var lastTouched) &&
            nowMilliseconds >= lastTouched &&
            nowMilliseconds - lastTouched < _options.TouchInterval.TotalMilliseconds)
            return;
        _db.ExecuteSQL(TouchSessionSql, Parameters(("@last_used", NowUnixSeconds()), ("@session_id", sessionId)));
        _lastTouchedMilliseconds[sessionId] = nowMilliseconds;
    }

    private void RunMaintenance(string? currentSessionId, bool force = false)
    {
        var now = NowUnixSeconds();
        var deletedAnything = false;

        if (force || now >= _nextMaintenanceAtUnix)
        {
            _nextMaintenanceAtUnix = now + Math.Max(1, (long)_options.MaintenanceInterval.TotalSeconds);
            var cutoff = now - Math.Max(1, (long)_options.SessionTtl.TotalSeconds);
            var expired = _db.ExecuteQuery(SelectExpiredSql, Parameters(
                    ("@cutoff", cutoff), ("@current_session_id", currentSessionId ?? "")))
                .Select(row => (string)row["session_id"]!)
                .ToList();
            if (expired.Count > 0)
            {
                DeleteSessions(expired);
                _expiredSessions += expired.Count;
                deletedAnything = true;
                _logger?.LogInformation("Expired {Count} idle reasoning session(s) past the {Ttl} retention TTL.",
                    expired.Count, _options.SessionTtl);
            }
        }

        if (_totalBytes > _options.MaxTotalBytes || _totalEntries > _options.MaxItems)
        {
            var candidates = _db.ExecuteQuery(SelectEvictionCandidatesSql, Parameters(
                ("@current_session_id", currentSessionId ?? "")));
            var toEvict = new List<string>();
            var projectedBytes = _totalBytes;
            var projectedEntries = _totalEntries;
            foreach (var row in candidates)
            {
                if (projectedBytes <= _options.MaxTotalBytes && projectedEntries <= _options.MaxItems) break;
                var candidateId = (string)row["session_id"]!;
                toEvict.Add(candidateId);
                projectedBytes -= Convert.ToInt64(row["bytes"]);
                if (row.TryGetValue("entries", out var entriesValue) && entriesValue is not null)
                    projectedEntries -= Convert.ToInt64(entriesValue);
                else if (_sessionEntries.TryGetValue(candidateId, out var knownEntries))
                    projectedEntries -= knownEntries;
            }
            if (toEvict.Count > 0)
            {
                DeleteSessions(toEvict);
                _evictedSessions += toEvict.Count;
                deletedAnything = true;
                _logger?.LogWarning(
                    "Reasoning cache exceeded its limits ({MaxBytes} bytes / {MaxItems} entries); evicted {Count} least-recently-used conversation session(s) as a whole.",
                    _options.MaxTotalBytes, _options.MaxItems, toEvict.Count);
            }
        }

        if ((_totalBytes > _options.MaxTotalBytes || _totalEntries > _options.MaxItems) &&
            now >= _nextBudgetWarningAtUnix)
        {
            _nextBudgetWarningAtUnix = now + 300;
            _logger?.LogWarning(
                "The active conversation session exceeds the cache budget ({TotalBytes} > {MaxBytes} bytes or {TotalEntries} > {MaxItems} entries); it is kept intact so reasoning context is not lost mid-conversation.",
                _totalBytes, _options.MaxTotalBytes, _totalEntries, _options.MaxItems);
        }

        if (deletedAnything) Vacuum();
    }

    private void DeleteSessions(IReadOnlyList<string> sessionIds)
    {
        if (sessionIds.Count == 0) return;
        _db.BeginStorageTransactionOnly();
        try
        {
            foreach (var sessionId in sessionIds)
            {
                var parameters = Parameters(("@session_id", sessionId));
                _db.ExecuteSQL(DeleteBlobSql, parameters);
                _db.ExecuteSQL(DeleteSessionSql, parameters);
            }
            _db.CommitStorageTransaction();
        }
        catch
        {
            _db.RollbackStorageTransaction();
            throw;
        }

        foreach (var sessionId in sessionIds)
        {
            if (_sessionBytes.Remove(sessionId, out var bytes)) _totalBytes -= bytes;
            if (_sessionEntries.Remove(sessionId, out var entries)) _totalEntries -= entries;
            _lastTouchedMilliseconds.Remove(sessionId);
        }
    }

    private void Vacuum()
    {
        try
        {
            _db.VacuumAsync(VacuumMode.Full, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Could not compact the reasoning database after deleting expired sessions.");
        }
    }

    private bool CaptureOpenAiMessageCore(SessionState state, JsonObject message)
    {
        var reasoning = GetString(message["reasoning_content"]);
        if (string.IsNullOrEmpty(reasoning)) return false;
        var fingerprint = OpenAiFingerprint(message);
        var entryId = EntryId("openai", fingerprint);
        state.Entries[entryId] = reasoning;
        foreach (var id in OpenAiToolIds(message))
            state.OpenAiByToolId[Hash(id)] = entryId;
        state.OpenAiByFingerprint[Hash(fingerprint)] = entryId;
        state.OpenAiByFnv[ReasoningFingerprint.ForOpenAi(message)] = entryId;
        foreach (var text in TextValues(message["content"]))
            StoreTextHash(state, state.OpenAiByTextHash, Hash(text), entryId);
        return true;
    }

    private bool CaptureAnthropicContentCore(SessionState state, JsonArray content)
    {
        var thinking = new JsonArray(content.Where(IsThinkingBlock)
            .Where(IsCompleteThinkingBlock)
            .Select(block => block?.DeepClone()).ToArray());
        if (thinking.Count == 0) return false;
        var payload = thinking.ToJsonString();
        var fingerprint = AnthropicFingerprint(content);
        var entryId = EntryId("anthropic", fingerprint);
        state.Entries[entryId] = payload;
        foreach (var id in AnthropicToolIds(content))
            state.AnthropicByToolId[Hash(id)] = entryId;
        state.AnthropicByFingerprint[Hash(fingerprint)] = entryId;
        state.AnthropicByFnv[ReasoningFingerprint.ForAnthropic(content)] = entryId;
        foreach (var text in AnthropicTextValues(content))
            StoreTextHash(state, state.AnthropicByTextHash, Hash(text), entryId);
        return true;
    }

    private bool RestoreOpenAi(SessionState state, JsonObject message)
    {
        var reasoning = FindByToolId(state, state.OpenAiByToolId, OpenAiToolIds(message)) ??
                        FindByIndex(state, state.OpenAiByFingerprint, Hash(OpenAiFingerprint(message))) ??
                        FindByIndex(state, state.OpenAiByFnv, ReasoningFingerprint.ForOpenAi(message)) ??
                        FindTextHashValue(state, state.OpenAiByTextHash, TextValues(message["content"]));
        if (reasoning is null) return false;
        message["reasoning_content"] = reasoning;
        return true;
    }

    private static string? FindAnthropic(SessionState state, JsonArray content) =>
        FindByToolId(state, state.AnthropicByToolId, AnthropicToolIds(content)) ??
        FindByIndex(state, state.AnthropicByFingerprint, Hash(AnthropicFingerprint(content))) ??
        FindByIndex(state, state.AnthropicByFnv, ReasoningFingerprint.ForAnthropic(content)) ??
        FindTextHashValue(state, state.AnthropicByTextHash, AnthropicTextValues(content));

    private static bool RestoreAnthropic(JsonObject message, JsonArray content, string? serialized)
    {
        if (string.IsNullOrEmpty(serialized)) return false;
        JsonArray? thinking;
        try
        {
            thinking = JsonNode.Parse(serialized) as JsonArray;
        }
        catch (JsonException)
        {
            return false;
        }
        if (thinking is null || !HasCompleteThinkingContent(thinking)) return false;
        var currentThinking = new JsonArray(content.Where(IsThinkingBlock)
            .Select(block => block?.DeepClone()).ToArray());
        if (CanonicalJson.Serialize(currentThinking) == CanonicalJson.Serialize(thinking))
            return false;
        var restored = new JsonArray();
        foreach (var block in thinking) restored.Add(block?.DeepClone());
        foreach (var block in content.Where(block => !IsThinkingBlock(block)))
            restored.Add(block?.DeepClone());
        message["content"] = restored;
        return true;
    }

    private Dictionary<string, AnthropicRecoveryCandidate?> LoadAnthropicRecoveryIndex(string currentSessionId)
    {
        var index = new Dictionary<string, AnthropicRecoveryCandidate?>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        var cutoff = NowUnixSeconds() - Math.Max(1, (long)_options.SessionTtl.TotalSeconds);
        var rows = _db.ExecuteQuery(SelectAnthropicRecoverySql, Parameters(
            ("@current_session_id", currentSessionId), ("@cutoff", cutoff)));
        foreach (var row in rows)
        {
            if (row["session_id"] is not string sourceSessionId ||
                row["payload"] is not string serializedState)
                continue;
            SessionState? state;
            try
            {
                state = JsonSerializer.Deserialize<SessionState>(serializedState);
            }
            catch (JsonException exception)
            {
                _logger?.LogWarning(exception,
                    "Anthropic cache session {Session} could not be parsed during cross-session recovery.",
                    ShortId(sourceSessionId));
                continue;
            }
            if (state is not { Version: 1 }) continue;
            state.Normalize();
            foreach (var (toolIdHash, entryId) in state.AnthropicByToolId)
            {
                if (ambiguous.Contains(toolIdHash)) continue;
                var payload = Resolve(state, entryId);
                if (payload is null)
                {
                    ambiguous.Add(toolIdHash);
                    index.Remove(toolIdHash);
                    continue;
                }
                if (!IsCompleteAnthropicPayload(payload))
                {
                    ambiguous.Add(toolIdHash);
                    index.Remove(toolIdHash);
                    continue;
                }
                if (!index.TryGetValue(toolIdHash, out var existing))
                {
                    index[toolIdHash] = new AnthropicRecoveryCandidate(sourceSessionId, payload);
                    continue;
                }
                if (existing is null || existing.SessionId != sourceSessionId || existing.Payload != payload)
                {
                    ambiguous.Add(toolIdHash);
                    index[toolIdHash] = null;
                }
            }
        }
        return index;
    }

    private static AnthropicRecoveryCandidate? FindAnthropicRecovery(
        JsonArray content, Dictionary<string, AnthropicRecoveryCandidate?> index)
    {
        AnthropicRecoveryCandidate? match = null;
        foreach (var id in AnthropicToolIds(content))
        {
            if (!index.TryGetValue(Hash(id), out var candidate)) continue;
            if (candidate is null) return null;
            if (match is null) match = candidate;
            else if (match.SessionId != candidate.SessionId || match.Payload != candidate.Payload)
                return null;
        }
        return match;
    }

    private static string? FindByToolId(SessionState state, Dictionary<string, string> index, IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            if (index.TryGetValue(Hash(id), out var entryId) && Resolve(state, entryId) is { } payload)
                return payload;
        }
        return null;
    }

    private static string? FindByIndex(SessionState state, Dictionary<string, string> index, string key) =>
        index.TryGetValue(key, out var entryId) ? Resolve(state, entryId) : null;

    private static string? Resolve(SessionState state, string? entryId) =>
        entryId is not null && entryId != AmbiguousEntryId &&
        state.Entries.TryGetValue(entryId, out var payload)
            ? payload
            : null;

    private static void StoreTextHash(SessionState state, Dictionary<string, string> index, string hash, string entryId)
    {
        if (!index.TryGetValue(hash, out var existing))
        {
            index[hash] = entryId;
            return;
        }
        if (existing == AmbiguousEntryId || existing == entryId) return;
        if (!state.Entries.ContainsKey(existing))
        {
            index[hash] = entryId;
            return;
        }
        var existingPayload = state.Entries[existing];
        state.Entries.TryGetValue(entryId, out var newPayload);
        if (existingPayload != newPayload) index[hash] = AmbiguousEntryId;
    }

    private static string? FindTextHashValue(SessionState state, Dictionary<string, string> index, IEnumerable<string> texts)
    {
        string? match = null;
        foreach (var text in texts)
        {
            if (!index.TryGetValue(Hash(text), out var entryId)) continue;
            var value = Resolve(state, entryId);
            if (value is null) continue;
            if (match is not null && match != value) return null;
            match = value;
        }
        return match;
    }

    private static IEnumerable<string> OpenAiToolIds(JsonObject message) =>
        message["tool_calls"] is JsonArray calls
            ? calls.OfType<JsonObject>().Select(call => GetString(call["id"]))
                .Where(id => id is not null).Select(id => id!)
            : [];

    private static IEnumerable<string> AnthropicToolIds(JsonArray content) =>
        content.OfType<JsonObject>()
            .Where(block => GetString(block["type"]) == "tool_use")
            .Select(block => GetString(block["id"]))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!);

    private static bool IsThinkingBlock(JsonNode? block)
    {
        var type = block is JsonObject obj ? GetString(obj["type"]) : null;
        return type is "thinking" or "redacted_thinking";
    }

    private static bool HasCompleteThinkingContent(JsonArray content)
    {
        var thinkingBlocks = content.Where(IsThinkingBlock).ToArray();
        return thinkingBlocks.Length > 0 && thinkingBlocks.All(IsCompleteThinkingBlock);
    }

    private static bool IsCompleteThinkingBlock(JsonNode? block)
    {
        if (block is not JsonObject obj) return false;
        return GetString(obj["type"]) switch
        {
            "thinking" => !string.IsNullOrEmpty(GetString(obj["thinking"])) &&
                          !string.IsNullOrEmpty(GetString(obj["signature"])),
            "redacted_thinking" => !string.IsNullOrEmpty(GetString(obj["data"])),
            _ => false
        };
    }

    private static bool IsCompleteAnthropicPayload(string serialized)
    {
        try
        {
            return JsonNode.Parse(serialized) is JsonArray thinking &&
                   HasCompleteThinkingContent(thinking);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string OpenAiFingerprint(JsonObject message)
    {
        var ids = new JsonArray(OpenAiToolIds(message)
            .Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        return CanonicalJson.Serialize(new JsonObject
        {
            ["content"] = message["content"]?.DeepClone(),
            ["tool_call_ids"] = ids
        });
    }

    private static string AnthropicFingerprint(JsonArray content) =>
        CanonicalJson.Serialize(new JsonArray(content.Where(block => !IsThinkingBlock(block))
            .Select(block => block?.DeepClone()).ToArray()));

    private static bool IsThinkingDisabled(JsonObject request) =>
        GetString(request["thinking"]?["type"]) == "disabled" ||
        GetString(request["reasoning_effort"]) == "none" ||
        GetString(request["reasoning"]?["effort"]) == "none";

    private static IEnumerable<string> TextValues(JsonNode? content)
    {
        if (GetString(content) is { } text)
        {
            yield return text;
            yield break;
        }
        if (content is not JsonArray blocks) yield break;
        foreach (var block in blocks.OfType<JsonObject>())
            if (GetString(block["type"]) == "text" && GetString(block["text"]) is { } blockText)
                yield return blockText;
    }

    private static IEnumerable<string> AnthropicTextValues(JsonArray content) =>
        content.OfType<JsonObject>()
            .Where(block => GetString(block["type"]) == "text")
            .Select(block => GetString(block["text"]))
            .Where(text => text is not null)
            .Select(text => text!);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string EntryId(string kind, string fingerprint) => Hash(kind + "\u001f" + fingerprint);

    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static Dictionary<string, object?> Parameters(params (string Name, object? Value)[] values)
    {
        var parameters = new Dictionary<string, object?>(values.Length, StringComparer.Ordinal);
        foreach (var (name, value) in values) parameters[name] = value;
        return parameters;
    }

    private long NowUnixSeconds() => _options.TimeProvider.GetUtcNow().ToUnixTimeSeconds();

    private static string ShortId(string sessionId) => sessionId.Length <= 8 ? sessionId : sessionId[..8];

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ReasoningCache));
    }

    private sealed class SessionState
    {
        public SessionState() { }

        public int Version { get; set; } = 1;
        public Dictionary<string, string> Entries { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> OpenAiByToolId { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> OpenAiByFingerprint { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> OpenAiByFnv { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> OpenAiByTextHash { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> AnthropicByToolId { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> AnthropicByFingerprint { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> AnthropicByFnv { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> AnthropicByTextHash { get; set; } = new(StringComparer.Ordinal);

        public void Normalize()
        {
            Entries ??= new(StringComparer.Ordinal);
            OpenAiByToolId ??= new(StringComparer.Ordinal);
            OpenAiByFingerprint ??= new(StringComparer.Ordinal);
            OpenAiByFnv ??= new(StringComparer.Ordinal);
            OpenAiByTextHash ??= new(StringComparer.Ordinal);
            AnthropicByToolId ??= new(StringComparer.Ordinal);
            AnthropicByFingerprint ??= new(StringComparer.Ordinal);
            AnthropicByFnv ??= new(StringComparer.Ordinal);
            AnthropicByTextHash ??= new(StringComparer.Ordinal);
        }
    }

    private sealed record AnthropicRecoveryCandidate(string SessionId, string Payload);
}
