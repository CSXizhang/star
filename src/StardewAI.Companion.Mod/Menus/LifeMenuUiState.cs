using StardewAI.Companion.Mod.Domain;

namespace StardewAI.Companion.Mod.Menus;

/// <summary>
/// Pure-logic UI state machine for <see cref="CompanionLifeMenu"/>.
/// No StardewValley game types are referenced; all state is in CLR primitives.
/// Designed to be directly testable with xUnit.
/// </summary>
public sealed class LifeMenuUiState
{
    private readonly List<CompanionConversationEntry> _conversation = new();
    public IReadOnlyList<CompanionConversationEntry> Conversation => _conversation;
    public int UnreadReplyCount => _conversation.Count(e => e.Unread);
    public int ConversationRevision { get; private set; }
    public event Action? ConversationChanged;

    public void RestoreConversation(IEnumerable<CompanionConversationEntry> entries)
    {
        _conversation.Clear();
        _conversation.AddRange(CompanionConversationStore.Retain(entries.Where(e => !string.IsNullOrWhiteSpace(e.Text)).GroupBy(e => e.Id).Select(g => g.Last())));
        ConversationRevision++;
    }

    public bool RecordConversation(string id, string speaker, string text, string gameDate, bool isPlayer, bool unread = false,
        string? decisionId = null, string? replyToDecisionId = null)
    {
        if (string.IsNullOrWhiteSpace(text) || _conversation.Any(e => e.Id == id)) return false;
        _conversation.Add(new(id, speaker, text, gameDate, isPlayer, unread, decisionId,
            decisionId == null ? null : "pending", replyToDecisionId));
        while (_conversation.Count(e => e.DecisionStatus != "pending") > CompanionConversationStore.MaxEntries)
            _conversation.RemoveAt(_conversation.FindIndex(e => e.DecisionStatus != "pending"));
        ConversationRevision++;
        ConversationChanged?.Invoke();
        return true;
    }

    public bool RecordCompanionReply(string requestId, string text, string gameDate)
    {
        // De-duplicate against messages actually received by the game, not merely
        // sent by the bridge. A missed early delivery remains in the final reply.
        foreach (var entry in _conversation.Where(e => e.Id.StartsWith(requestId + ":message:", StringComparison.Ordinal)))
            if (text.StartsWith(entry.Text, StringComparison.Ordinal)) text = text[entry.Text.Length..].TrimStart();
        return RecordConversation(requestId + ":companion", CompanionName, text, gameDate, false, unread: true);
    }

    public void MarkConversationRead(string? entryId = null)
    {
        if (UnreadReplyCount == 0) return;
        for (int i = 0; i < _conversation.Count; i++)
            if (entryId == null || _conversation[i].Id == entryId) _conversation[i] = _conversation[i] with { Unread = false };
        _unreadCareHints.RemoveAll(h => _conversation.Any(e => e.Id == "care:" + h.EventKey && !e.Unread));
        ConversationChanged?.Invoke();
    }
    private readonly HashSet<string> _decisionNoticeKeys = new(StringComparer.Ordinal);
    public IReadOnlyList<CompanionConversationEntry> PendingDecisions => _conversation
        .Where(e => e.DecisionId != null && e.DecisionStatus == "pending").ToArray();

    public void ConfirmDecisionReply(string noticeId)
    {
        int index = _conversation.FindIndex(e => e.DecisionId == noticeId && e.DecisionStatus == "pending");
        if (index < 0) return;
        _conversation[index] = _conversation[index] with { DecisionStatus = "answered", Unread = false };
        _unreadCareHints.RemoveAll(h => h.EventKey == "decision:" + noticeId);
        ConversationRevision++;
        ConversationChanged?.Invoke();
    }

    public void SetDecisionStatus(string noticeId, string status)
    {
        int index = _conversation.FindIndex(e => e.DecisionId == noticeId);
        if (index < 0 || _conversation[index].DecisionStatus == status) return;
        _conversation[index] = _conversation[index] with { DecisionStatus = status, Unread = false };
        _unreadCareHints.RemoveAll(h => h.EventKey == "decision:" + noticeId);
        ConversationRevision++;
        ConversationChanged?.Invoke();
    }

    public void ReconcileDecisionIds(IEnumerable<string> currentIds)
    {
        var ids = currentIds.ToHashSet();
        foreach (var entry in PendingDecisions)
            if (!ids.Contains(entry.DecisionId!)) SetDecisionStatus(entry.DecisionId!, "expired");
    }

    /// <summary>Independent, save-scoped important messages; never changes a chat command's state.</summary>
    public bool TryAddDecisionNotice(string currentSaveId, string? noticeSaveId, string noticeId, string gameDate, string text,
        IReadOnlyList<string>? choices = null)
    {
        if (string.IsNullOrWhiteSpace(currentSaveId) || !string.Equals(currentSaveId, noticeSaveId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(noticeId) || string.IsNullOrWhiteSpace(text)) return false;
        int existing = _conversation.FindIndex(e => e.DecisionId == noticeId);
        if (existing >= 0)
        {
            if (choices != null && !choices.SequenceEqual(_conversation[existing].Choices ?? Array.Empty<string>()))
            {
                _conversation[existing] = _conversation[existing] with { Choices = choices.ToArray() };
                ConversationChanged?.Invoke();
            }
            return false;
        }
        if (!_decisionNoticeKeys.Add(currentSaveId + ":" + noticeId)) return false;
        RecordConversation("decision:" + noticeId, CompanionName, text, gameDate, false, true, decisionId: noticeId);
        if (choices != null)
        {
            int added = _conversation.FindIndex(e => e.DecisionId == noticeId);
            _conversation[added] = _conversation[added] with { Choices = choices.ToArray() };
            ConversationChanged?.Invoke();
        }
        AddUnreadCareHint(new PendingCareHint("decision:" + noticeId, gameDate, "player-decision", text));
        return true;
    }
    // -----------------------------------------------------------------------
    // Life chat state
    // -----------------------------------------------------------------------

    /// <summary>The pending life-chat request ID (<c>null</c> when idle).</summary>
    public string? PendingChatRequestId { get; private set; }

    /// <summary>The mode used for the pending chat request.</summary>
    public string? PendingChatMode { get; private set; }

    /// <summary>Whether a life-chat request is in flight.</summary>
    public bool IsChatPending => PendingChatRequestId is not null;
    private DateTime _pendingChatStartedAt;
    public string PendingChatDescription
    {
        get
        {
            if (!IsChatPending) return string.Empty;
            string phase = ChatStatus == LifeChatStatus.Queued ? "消息排队中" : "正在回复";
            int seconds = Math.Max(0, (int)(DateTime.UtcNow - _pendingChatStartedAt).TotalSeconds);
            return seconds >= 30 ? $"{phase} · 已等待 {seconds} 秒" : phase;
        }
    }

    /// <summary>Current status of the chat exchange.</summary>
    public LifeChatStatus ChatStatus { get; private set; } = LifeChatStatus.Idle;

    /// <summary>
    /// The companion's reply text when <see cref="ChatStatus"/> is
    /// <see cref="LifeChatStatus.Completed"/> or <see cref="LifeChatStatus.Failed"/>.
    /// </summary>
    public string? ReplyText { get; private set; }

    /// <summary>Error description when <see cref="ChatStatus"/> is <see cref="LifeChatStatus.Failed"/>.</summary>
    public string? ErrorText { get; private set; }

    /// <summary>Queue position when <see cref="ChatStatus"/> is <see cref="LifeChatStatus.Queued"/>.</summary>
    public int? QueuePosition { get; private set; }

    // -----------------------------------------------------------------------
    // Profile state (mirrored from life.profile.state)
    // -----------------------------------------------------------------------

    /// <summary>Whether the companion profile has been set up.</summary>
    public bool IsOnboarded { get; private set; }

    /// <summary>Whether the player explicitly skipped setup.</summary>
    public bool IsSkipped { get; private set; }

    /// <summary>The built-in profile name, kept separate from an external connection's display alias.</summary>
    public string ProfileCompanionName { get; private set; } = "阿星";
    private string? _connectionDisplayName;
    public string CompanionName => _connectionDisplayName ?? ProfileCompanionName;

    /// <summary>Projects the acknowledged connection; existing conversation speakers remain historical facts.</summary>
    public void ApplyConnectionName(string source, string? conversationName)
    {
        _connectionDisplayName = source == "external"
            ? string.IsNullOrWhiteSpace(conversationName) ? "已有伙伴" : conversationName.Trim()
            : null;
    }

    /// <summary>
    /// Play-style: <c>"earn"</c>, <c>"workhorse"</c>, <c>"community"</c>, or <c>"decor"</c>.
    /// </summary>
    public int Bedtime { get; set; } = 2400;
    /// <summary>Projects the normalized preference and reports an actual actor-state change.</summary>
    public bool ApplyBedtime(int bedtime, int? actorBedtime = null)
    {
        int previous = actorBedtime ?? Bedtime;
        Bedtime = CompanionBedtime.Normalize(bedtime);
        return Bedtime != previous;
    }
    public string PlayStyle { get; private set; } = "earn";

    /// <summary>
    /// Personality: <c>"gentle"</c>, <c>"lively"</c>, <c>"calm"</c>, or <c>"tsundere"</c>.
    /// </summary>
    public string Personality { get; private set; } = "gentle";

    /// <summary>
    /// Care frequency: <c>"quiet"</c>, <c>"moderate"</c>, or <c>"chatty"</c>.
    /// </summary>
    public string CareFrequency { get; private set; } = "moderate";

    /// <summary>Current profile revision used for optimistic-locking on edits.</summary>
    public int ProfileRevision { get; private set; }

    /// <summary>
    /// Whether any <c>life.profile.state</c> has been received for the current save.
    /// Until then the setup form only shows defaults and saving must stay disabled.
    /// </summary>
    public bool HasProfileState { get; private set; }

    // -----------------------------------------------------------------------
    // Work state (read-only projection from life.profile.state.work)
    // -----------------------------------------------------------------------

    /// <summary>Autonomy mode: <c>"free"</c> or <c>"command"</c>.</summary>
    public string WorkMode { get; private set; } = "command";

    /// <summary>Whether the companion is paused.</summary>
    public bool WorkPaused { get; private set; }

    /// <summary>Daily spend limit from the bridge (null = unknown).</summary>

    /// <summary>Confirmed, read-only work plan shown in the plan panel.</summary>
    public string? WorkGoal { get; private set; }

    public IReadOnlyList<string> ActiveGoalSummaries { get; private set; } = Array.Empty<string>();

    public IReadOnlyList<string> RecentTodoSummaries { get; private set; } = Array.Empty<string>();

    public IReadOnlyList<string> WaitingConditions { get; private set; } = Array.Empty<string>();

    public string? PlanWaitReason { get; private set; }

    /// <summary>Updates the work projection from a confirmed profile-state reply.</summary>
    public void ApplyWorkProjection(
        string? goal,
        IEnumerable<string> activeGoals,
        IEnumerable<string> recentTodos,
        IEnumerable<string> waitingConditions,
        string? planWaitReason,
        string? mode = null,
        bool? paused = null)
    {
        WorkGoal = goal;
        ActiveGoalSummaries = activeGoals.Take(5).ToArray();
        RecentTodoSummaries = recentTodos.Take(5).ToArray();
        WaitingConditions = waitingConditions.Take(5).ToArray();
        PlanWaitReason = planWaitReason;
        if (mode is "free" or "command") WorkMode = mode;
        if (paused.HasValue) WorkPaused = paused.Value;
    }

    // -----------------------------------------------------------------------
    // Memory state
    // -----------------------------------------------------------------------

    /// <summary>Current memory revision used for optimistic-locking on edits.</summary>
    public int MemoryRevision { get; private set; }

    /// <summary>Snapshot of memory entries from <c>life.memory.state</c>.</summary>
    public IReadOnlyList<MemoryEntrySnapshot> MemoryEntries { get; private set; } =
        Array.Empty<MemoryEntrySnapshot>();

    // -----------------------------------------------------------------------
    // Milestone state (§2, mirrored from life.milestones.state)
    // -----------------------------------------------------------------------

    /// <summary>Maximum number of milestone nodes kept from <c>life.milestones.state</c>.</summary>
    public const int MaxMilestoneNodes = 12;

    /// <summary>Snapshot of milestone nodes for the current save (runtime-ordered).</summary>
    public IReadOnlyList<MilestoneNodeSnapshot> MilestoneNodes { get; private set; } =
        Array.Empty<MilestoneNodeSnapshot>();

    /// <summary>Applies a <c>life.milestones.state</c> payload snapshot, capping at <see cref="MaxMilestoneNodes"/>.</summary>
    public void ApplyMilestoneState(IEnumerable<MilestoneNodeSnapshot> nodes)
    {
        MilestoneNodes = nodes.Take(MaxMilestoneNodes).ToArray();
    }

    /// <summary>Player-facing status label for a milestone node (§2.3/§4).</summary>
    public static string MilestoneStatusLabel(string status, string? verification)
    {
        string label = status switch
        {
            "suggested" => "建议",
            "adopted" => "已采纳",
            "deferred" => "暂缓",
            "cancelled" => "已撤销",
            "completed" => "已完成",
            "missed" => "已错过",
            _ => status
        };
        if (string.Equals(verification, "unverified", StringComparison.Ordinal))
            label += "（未确认）";
        return label;
    }

    // -----------------------------------------------------------------------
    // Care hint pending list
    // -----------------------------------------------------------------------

    private readonly List<PendingCareHint> _unreadCareHints = new();
    private readonly List<PendingCareHint> _recentCareHints = new();

    /// <summary>Care hints from <see cref="CareHintController"/> not yet read by the player.</summary>
    public IReadOnlyList<PendingCareHint> UnreadCareHints => _unreadCareHints;

    /// <summary>Recent care text remains readable after the unread badge is cleared.</summary>
    public IReadOnlyList<PendingCareHint> RecentCareHints => _recentCareHints;

    // -----------------------------------------------------------------------
    // Pending operations (optimistic-lock tracking)
    // -----------------------------------------------------------------------

    /// <summary>Pending profile-set request ID (<c>null</c> when none in flight).</summary>
    public string? PendingProfileSetRequestId { get; private set; }

    /// <summary>Expected profile revision for the pending profile-set operation.</summary>
    public int PendingProfileSetExpectedRevision { get; private set; }

    /// <summary>Pending memory-edit request ID (<c>null</c> when none in flight).</summary>
    public string? PendingMemoryEditRequestId { get; private set; }

    /// <summary>Player-facing result of the latest confirmed memory edit.</summary>
    public string? MemoryEditFeedback { get; private set; }

    // -----------------------------------------------------------------------
    // Life-chat methods
    // -----------------------------------------------------------------------

    private readonly Dictionary<string, string> _pendingChats = new();
    public IReadOnlyList<string> PendingChatRequestIds => _pendingChats.Keys.ToArray();
    /// <summary>Tracks bounded exchanges; the most recent exchange owns the current UI status.</summary>
    public bool BeginChat(string requestId, string mode, bool priority = false)
    {
        if (_pendingChats.Count >= 8 && !priority) return false;
        // Reserve admission for controls even when ordinary conversations fill
        // the queue. Bound retained UI state without blocking native stopping.
        if (_pendingChats.Count >= 32) _pendingChats.Remove(_pendingChats.Keys.First());
        _pendingChats[requestId] = mode;
        PendingChatRequestId = requestId;
        _pendingChatStartedAt = DateTime.UtcNow;
        PendingChatMode = mode;
        ChatStatus = LifeChatStatus.Sending;
        ReplyText = null;
        ErrorText = null;
        QueuePosition = null;
        return true;
    }

    /// <summary>
    /// Applies a <c>life.chat.reply</c> payload to this state.
    /// </summary>
    /// <returns><see langword="false"/> when the reply does not match the pending request.</returns>
    public bool ApplyChatReply(
        string requestId,
        string status,
        string? replyText,
        int? queuePosition,
        string? error,
        int profileRevision,
        int memoryRevision)
    {
        bool terminal = status is "completed" or "failed";
        if (!_pendingChats.ContainsKey(requestId))
            return terminal && _conversation.Any(e => e.IsPlayer && e.Id == requestId + ":player")
                && !_conversation.Any(e => e.Id == requestId + ":companion");
        if (terminal) _pendingChats.Remove(requestId);
        if (!string.Equals(PendingChatRequestId, requestId, StringComparison.Ordinal))
            return terminal; // Persist an older receipt without changing current status.

        ProfileRevision = profileRevision;
        MemoryRevision = memoryRevision;
        QueuePosition = queuePosition;

        ChatStatus = status switch
        {
            "processing" => LifeChatStatus.Processing,
            "queued" => LifeChatStatus.Queued,
            "completed" => LifeChatStatus.Completed,
            "failed" => LifeChatStatus.Failed,
            _ => LifeChatStatus.Processing
        };

        if (ChatStatus is LifeChatStatus.Completed or LifeChatStatus.Failed)
        {
            ReplyText = replyText;
            ErrorText = error;
            PendingChatRequestId = null;
            PendingChatMode = null;
        }
        else
        {
            ReplyText = replyText;
        }

        return true;
    }

    /// <summary>Receive a persisted work result independently of a pending chat turn.</summary>
    public bool ReceiveWorkResult(string deliveryId, string text, string gameDate)
    {
        if (string.IsNullOrWhiteSpace(deliveryId) || string.IsNullOrWhiteSpace(text)) return false;
        RecordConversation("work:" + deliveryId, CompanionName, text, gameDate, false, unread: true);
        if (!IsChatPending)
        {
            ChatStatus = LifeChatStatus.Completed;
            ReplyText = text;
            ErrorText = null;
        }
        return true; // Duplicates still acknowledge the same durable receipt.
    }

    // -----------------------------------------------------------------------
    // Profile-state methods
    // -----------------------------------------------------------------------

    /// <summary>Applies a <c>life.profile.state</c> payload.</summary>
    public void ApplyProfileState(
        bool onboarded,
        bool skipped,
        string companionName,
        string playStyle,
        string personality,
        string careFrequency,
        int profileRevision,
        string workMode,
        bool workPaused,
        int memoryRevision,
        string? requestId = null)
    {
        IsOnboarded = onboarded;
        IsSkipped = skipped;
        ProfileCompanionName = companionName;
        PlayStyle = playStyle;
        Personality = personality;
        CareFrequency = careFrequency;
        ProfileRevision = profileRevision;
        WorkMode = workMode;
        WorkPaused = workPaused;
        MemoryRevision = memoryRevision;

        // An unrelated profile.get refresh must not claim this edit was saved.
        if (requestId != null && requestId == PendingProfileSetRequestId)
            PendingProfileSetRequestId = null;
    }

    /// <summary>
    /// Marks that a <c>life.profile.state</c> reply has arrived for the current save,
    /// even when it carries <c>profile: null</c> (not onboarded yet).
    /// </summary>
    public void MarkProfileStateReceived()
    {
        HasProfileState = true;
    }

    /// <summary>Records that a <c>life.profile.set</c> request is in flight.</summary>
    public void BeginProfileSet(string requestId, int expectedRevision)
    {
        PendingProfileSetRequestId = requestId;
        PendingProfileSetExpectedRevision = expectedRevision;
    }

    public void EndProfileSet(string requestId)
    {
        if (requestId == PendingProfileSetRequestId) PendingProfileSetRequestId = null;
    }

    // -----------------------------------------------------------------------
    // Memory-state methods
    // -----------------------------------------------------------------------

    /// <summary>Applies a <c>life.memory.state</c> payload.</summary>
    public void ApplyMemoryState(
        int memoryRevision,
        IEnumerable<MemoryEntrySnapshot> entries,
        string? requestId = null,
        string status = "confirmed",
        string? reason = null)
    {
        MemoryRevision = memoryRevision;
        MemoryEntries = entries.ToList();
        if (requestId != null && requestId == PendingMemoryEditRequestId)
        {
            MemoryEditFeedback = status == "confirmed"
                ? "记忆已保存。"
                : reason == "STALE_REVISION"
                    ? "记忆已变化，请查看最新列表后重试。"
                    : "记忆未保存，请重试。";
            PendingMemoryEditRequestId = null;
        }
    }

    /// <summary>Records that a <c>life.memory.edit</c> request is in flight.</summary>
    public void BeginMemoryEdit(string requestId)
    {
        PendingMemoryEditRequestId = requestId;
        MemoryEditFeedback = null;
    }

    // -----------------------------------------------------------------------
    // Care-hint methods
    // -----------------------------------------------------------------------

    /// <summary>Adds an unread care hint to the pending list (capped at 5).</summary>
    public void AddUnreadCareHint(PendingCareHint hint)
    {
        if (string.IsNullOrWhiteSpace(hint.Text)) return;
        if (hint.Kind != "player-decision")
            RecordConversation("care:" + hint.EventKey, CompanionName, hint.Text, hint.GameDate, false, unread: true);
        if (_recentCareHints.Any(h => h.EventKey == hint.EventKey))
            return;
        while (_recentCareHints.Count >= CareHintController.MaxPendingCount)
            _recentCareHints.RemoveAt(0);
        _recentCareHints.Add(hint);
        while (_unreadCareHints.Count >= CareHintController.MaxPendingCount)
            _unreadCareHints.RemoveAt(0);
        _unreadCareHints.Add(hint);
    }

    /// <summary>Clears all unread care hints (e.g. player opened the read list).</summary>
    public void MarkAllCareHintsRead()
    {
        _unreadCareHints.Clear();
    }

    public void MarkDecisionNoticesRead() => _unreadCareHints.RemoveAll(h => h.Kind == "player-decision");

    // -----------------------------------------------------------------------
    // Reset
    // -----------------------------------------------------------------------

    /// <summary>Resets transient state (e.g. on return-to-title).</summary>
    public void Reset()
    {
        _connectionDisplayName = null;
        _conversation.Clear();
        ConversationRevision++;
        _decisionNoticeKeys.Clear();
        PendingChatRequestId = null;
        PendingChatMode = null;
        _pendingChats.Clear();
        ChatStatus = LifeChatStatus.Idle;
        ReplyText = null;
        ErrorText = null;
        QueuePosition = null;
        PendingProfileSetRequestId = null;
        PendingMemoryEditRequestId = null;
        MemoryEditFeedback = null;
        HasProfileState = false;
        WorkGoal = null;
        ActiveGoalSummaries = Array.Empty<string>();
        RecentTodoSummaries = Array.Empty<string>();
        WaitingConditions = Array.Empty<string>();
        PlanWaitReason = null;
        MilestoneNodes = Array.Empty<MilestoneNodeSnapshot>();
        _unreadCareHints.Clear();
        _recentCareHints.Clear();
    }
}

/// <summary>Life-chat status values.</summary>
public enum LifeChatStatus
{
    /// <summary>No exchange in progress.</summary>
    Idle,
    /// <summary>Request has been created locally but not yet sent.</summary>
    Sending,
    /// <summary>Request has been sent; waiting for the first reply.</summary>
    Processing,
    /// <summary>Request is queued behind another active exchange.</summary>
    Queued,
    /// <summary>Exchange completed successfully.</summary>
    Completed,
    /// <summary>Exchange failed.</summary>
    Failed
}

/// <summary>Snapshot of a single memory entry from <c>life.memory.state</c>.</summary>
/// <param name="Id">Unique identifier.</param>
/// <param name="Kind"><c>"preference"</c>, <c>"agreement"</c>, or <c>"event"</c>.</param>
/// <param name="Text">Display text (natural language).</param>
/// <param name="Source"><c>"player"</c>, <c>"companion"</c>, or <c>"system"</c>.</param>
/// <param name="GameDate">Game date in <c>"y:Season:d"</c> format.</param>
/// <param name="CreatedAt">RFC3339 creation timestamp.</param>
public sealed record MemoryEntrySnapshot(
    string Id,
    string Kind,
    string Text,
    string Source,
    string GameDate,
    string CreatedAt,
    string? Detail = null,
    string? SourceEventId = null,
    bool CanWithdraw = false,
    bool CanCorrect = true);

/// <summary>Snapshot of a single milestone preparation item from <c>life.milestones.state</c>.</summary>
/// <param name="Key">Stable item key (e.g. <c>"buy-at-festival"</c>).</param>
/// <param name="Label">Player-facing description of the preparation step.</param>
/// <param name="Support"><c>"manual"</c> (player-only) or <c>"capability"</c> (companion can help).</param>
/// <param name="Status"><c>"pending"</c>, <c>"done"</c>, or <c>"unknown"</c>.</param>
/// <param name="Note">Optional clarification, null when absent.</param>
public sealed record MilestonePrepItemSnapshot(
    string Key,
    string Label,
    string Support,
    string Status,
    string? Note);

/// <summary>Snapshot of a single milestone node from <c>life.milestones.state</c> (§2.2).</summary>
public sealed record MilestoneNodeSnapshot(
    string Id,
    string Title,
    string Status,
    string? Verification,
    string? TargetDate,
    int? DaysUntil,
    string? Summary,
    string? SourceUrl,
    IReadOnlyList<MilestonePrepItemSnapshot> PrepItems,
    int? ReservedFunds,
    int? PlannedCount,
    string? TermsNote,
    double? UpdatedAt);
