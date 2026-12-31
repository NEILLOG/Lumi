using Lumi.Core.Chat;

namespace Lumi.App.Tests.TestSupport;

internal sealed class InMemoryConversationStore : IConversationStore
{
    private readonly Dictionary<string, Conversation> _conversations = [];
    private readonly Dictionary<string, List<ChatMessage>> _messages = [];
    private readonly Dictionary<string, DateTimeOffset> _pinned = [];
    private readonly Dictionary<string, string> _systemPrompts = [];
    private readonly Dictionary<string, string> _toolSnapshots = [];
    private readonly Dictionary<string, List<(CompactionRecord Record, int AtSeq)>> _compactions = [];
    private readonly Dictionary<string, string> _meta = [];

    private readonly object _lock = new();

    /// <summary>有研究本的對話 id（<see cref="ListInventoryAsync"/> 的 HasContextNote）。</summary>
    public HashSet<string> NoteConversationIds { get; } = [];

    public Task<Conversation> CreateAsync(string title, CancellationToken ct = default) => CreateAsync(title, ConversationKind.Chat, ct);

    public Task<Conversation> CreateAsync(string title, ConversationKind kind, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var conversation = new Conversation(Conversation.NewId(), title, now, now, kind);
        lock (_lock)
        {
            _conversations[conversation.Id] = conversation;
            _messages[conversation.Id] = [];
        }
        return Task.FromResult(conversation);
    }

    public Task<Conversation?> GetLatestAsync(CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(_conversations.Values.Where(c => c.Kind == ConversationKind.Chat).OrderByDescending(c => c.UpdatedAt).FirstOrDefault());
    }

    public Task<IReadOnlyList<Conversation>> ListAsync(int limit, CancellationToken ct = default) => ListAsync(limit, null, ct);

    public Task<IReadOnlyList<Conversation>> ListAsync(int limit, ConversationCursor? before, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyList<Conversation>>(_conversations.Values
                .Where(c => c.Kind == ConversationKind.Chat && _messages[c.Id].Count > 0)
                .Where(c => before is null || c.UpdatedAt < before.UpdatedAt
                            || (c.UpdatedAt == before.UpdatedAt && string.CompareOrdinal(c.Id, before.Id) < 0))
                .OrderByDescending(c => c.UpdatedAt).ThenByDescending(c => c.Id, StringComparer.Ordinal)
                .Take(limit).Select(WithPin).ToList());
    }

    public Task<IReadOnlyList<ConversationInventoryItem>> ListInventoryAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<ConversationInventoryItem>>(_conversations.Values
                .Select(c => new ConversationInventoryItem(c.Id, c.Kind, _messages[c.Id].Count > 0, NoteConversationIds.Contains(c.Id)))
                .ToList());
        }
    }

    public Task<bool> DeleteAsync(string conversationId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var existed = _conversations.Remove(conversationId);
            _messages.Remove(conversationId);
            _compactions.Remove(conversationId);
            return Task.FromResult(existed);
        }
    }

    public Task<IReadOnlyList<ConversationSearchHit>> SearchAsync(string query, int limit, CancellationToken ct = default)
    {
        var text = query.Trim();
        var hits = new List<ConversationSearchHit>();
        if (text.Length == 0 || limit <= 0)
            return Task.FromResult<IReadOnlyList<ConversationSearchHit>>(hits);

        lock (_lock)
        {
            foreach (var conversation in _conversations.Values.Where(c => c.Kind == ConversationKind.Chat && _messages[c.Id].Count > 0).OrderByDescending(c => c.UpdatedAt))
            {
                var matched = _messages[conversation.Id]
                    .Select(m => SearchTextExtractor.Extract(m.Content))
                    .FirstOrDefault(t => t.Contains(text, StringComparison.OrdinalIgnoreCase));
                if (matched is null && !conversation.Title.Contains(text, StringComparison.OrdinalIgnoreCase))
                    continue;
                hits.Add(new ConversationSearchHit(WithPin(conversation), matched is null ? "" : SearchSnippet.Create(matched, text)));
                if (hits.Count >= limit)
                    break;
            }
        }
        return Task.FromResult<IReadOnlyList<ConversationSearchHit>>(hits);
    }

    public Task<bool> RemoveLastMessageAsync(string conversationId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var list = _messages[conversationId];
            if (list.Count == 0)
                return Task.FromResult(false);
            list.RemoveAt(list.Count - 1);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(string conversationId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_lock)
            return Task.FromResult<IReadOnlyList<ChatMessage>>(_messages[conversationId].Select((m, i) => m with { Seq = i + 1 }).ToList());
    }

    public Task AddCompactionAsync(string conversationId, CompactionRecord record, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_compactions.TryGetValue(conversationId, out var list))
                _compactions[conversationId] = list = [];
            list.Add((record, _messages[conversationId].Count));
        }
        return Task.CompletedTask;
    }

    public Task<CompactionState> GetCompactionStateAsync(string conversationId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_compactions.TryGetValue(conversationId, out var list) || list.Count == 0)
                return Task.FromResult(CompactionState.Empty);
            var tool = list.LastOrDefault(r => r.Record.Kind == CompactionKind.ToolResults).Record;
            var summary = list.LastOrDefault(r => r.Record.Kind == CompactionKind.Summary).Record;
            return Task.FromResult(new CompactionState(tool?.UptoSeq, summary?.UptoSeq, summary?.Summary, list.Max(r => r.AtSeq)));
        }
    }

    public Task<TokenUsage> GetCompactionUsageAsync(string conversationId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var usages = _compactions.GetValueOrDefault(conversationId)?.Select(r => r.Record.Usage).OfType<TokenUsage>().ToList() ?? [];
            return Task.FromResult(new TokenUsage(
                usages.Sum(u => u.InputTokens), usages.Sum(u => u.OutputTokens),
                usages.Sum(u => u.CacheCreationInputTokens), usages.Sum(u => u.CacheReadInputTokens)));
        }
    }

    public Task AppendMessageAsync(string conversationId, ChatMessage message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_lock)
        {
            _messages[conversationId].Add(message);
            _conversations[conversationId] = _conversations[conversationId] with { UpdatedAt = DateTimeOffset.UtcNow };
        }
        return Task.CompletedTask;
    }

    public Task<string?> GetSystemPromptAsync(string conversationId, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(_systemPrompts.GetValueOrDefault(conversationId));
    }

    public Task SetSystemPromptAsync(string conversationId, string systemPrompt, CancellationToken ct = default)
    {
        lock (_lock)
            _systemPrompts[conversationId] = systemPrompt;
        return Task.CompletedTask;
    }

    public Task<string?> GetToolSnapshotAsync(string conversationId, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(_toolSnapshots.GetValueOrDefault(conversationId));
    }

    public Task SetToolSnapshotAsync(string conversationId, string snapshotJson, CancellationToken ct = default)
    {
        lock (_lock)
            _toolSnapshots[conversationId] = snapshotJson;
        return Task.CompletedTask;
    }

    public Task SetTurnSuffixAsync(string conversationId, string messageId, string? turnSuffix, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var list = _messages[conversationId];
            var index = list.FindIndex(m => m.Id == messageId);
            if (index >= 0)
                list[index] = list[index] with { TurnSuffix = turnSuffix };
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Conversation>> ListPinnedAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<Conversation>>(_conversations.Values
                .Where(c => c.Kind == ConversationKind.Chat && _pinned.ContainsKey(c.Id) && _messages[c.Id].Count > 0)
                .OrderByDescending(c => _pinned[c.Id]).ThenByDescending(c => c.Id, StringComparer.Ordinal)
                .Select(WithPin).ToList());
        }
    }

    public Task<bool> SetPinnedAsync(string conversationId, bool pinned, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_conversations.TryGetValue(conversationId, out var conversation) || conversation.Kind != ConversationKind.Chat)
                return Task.FromResult(false);
            if (pinned)
                _pinned[conversationId] = PinClock?.Invoke() ?? DateTimeOffset.UtcNow;
            else
                _pinned.Remove(conversationId);
            return Task.FromResult(true);
        }
    }

    /// <summary>釘選用的時間（測試可以指定，讓釘選順序固定）；null＝現在。</summary>
    public Func<DateTimeOffset>? PinClock { get; set; }

    private Conversation WithPin(Conversation conversation) =>
        _pinned.TryGetValue(conversation.Id, out var at) ? conversation with { PinnedAt = at } : conversation;

    public Task RenameAsync(string conversationId, string title, CancellationToken ct = default)
    {
        lock (_lock)
            _conversations[conversationId] = _conversations[conversationId] with { Title = title };
        return Task.CompletedTask;
    }

    public Task<Conversation?> GetConversationAsync(string conversationId, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(_conversations.GetValueOrDefault(conversationId));
    }

    public Task ClearMessagesAsync(string conversationId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_messages.TryGetValue(conversationId, out var list))
                list.Clear();
            _compactions.Remove(conversationId);
            _systemPrompts.Remove(conversationId);
            _toolSnapshots.Remove(conversationId);
        }
        return Task.CompletedTask;
    }

    public Task<string?> GetMetaAsync(string key, CancellationToken ct = default)
    {
        lock (_lock)
            return Task.FromResult(_meta.GetValueOrDefault(key));
    }

    public Task SetMetaAsync(string key, string value, CancellationToken ct = default)
    {
        lock (_lock)
            _meta[key] = value;
        return Task.CompletedTask;
    }

    public Task<TokenTotals> GetTokenTotalsAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var usages = _messages.Values.SelectMany(list => list)
                .Where(m => m.Role == ChatRole.Assistant && m.Usage is not null && m.CreatedAt >= since)
                .Select(m => m.Usage!)
                .ToList();
            var input = usages.Sum(u => (long)u.InputTokens + u.CacheCreationInputTokens + u.CacheReadInputTokens);
            var cacheRead = usages.Sum(u => (long)u.CacheReadInputTokens);
            var output = usages.Sum(u => (long)u.OutputTokens);
            return Task.FromResult(new TokenTotals(input, cacheRead, output));
        }
    }

    public Task<IReadOnlyList<RecentToolAction>> ListRecentToolActionsAsync(int limit, CancellationToken ct = default)
    {
        var actions = new List<RecentToolAction>();
        if (limit <= 0)
            return Task.FromResult<IReadOnlyList<RecentToolAction>>(actions);

        lock (_lock)
        {
            var rows = _messages
                .SelectMany(pair => pair.Value.Where(m => m.Role == ChatRole.Tool).Select(m => (ConversationId: pair.Key, Message: m)))
                .OrderByDescending(row => row.Message.CreatedAt)
                .ToList();
            foreach (var row in rows)
            {
                foreach (var result in row.Message.Content.OfType<ToolResultBlock>().Reverse())
                {
                    if (actions.Count >= limit)
                        break;
                    actions.Add(new RecentToolAction(row.Message.CreatedAt, row.ConversationId, result));
                }
                if (actions.Count >= limit)
                    break;
            }
        }
        return Task.FromResult<IReadOnlyList<RecentToolAction>>(actions);
    }

    public Conversation Get(string id)
    {
        lock (_lock)
            return _conversations[id];
    }
}
