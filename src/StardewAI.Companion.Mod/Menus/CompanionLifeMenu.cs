using System.Text;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.Menus;
using StardewAI.Companion.Mod.Domain;
using StardewAI.Companion.Mod.Transport;

namespace StardewAI.Companion.Mod.Menus;

/// <summary>
/// Life menu — shown when the player interacts with the companion.
/// Provides: chat (随便聊聊), plan (商量计划), request task (帮我做件事),
/// view memories (查看记忆), companion settings (伙伴设置).
///
/// The menu is fully independent from F8/<see cref="CompanionCommandMenu"/> state.
/// "帮我做件事" closes this menu and opens <see cref="CompanionCommandMenu"/> with
/// any prefilled text, reusing the existing dispatch path.
/// </summary>
public sealed class CompanionLifeMenu : IClickableMenu
{
    public const string MenuTitle = "和伙伴聊聊";

    // -----------------------------------------------------------------------
    // Sub-panels
    // -----------------------------------------------------------------------

    private enum Panel { Main, Chat, Memory, Care }

    private Panel _activePanel = Panel.Main;
    private bool _memoryOnly;
    private bool _chatOnly;
    private int _suggestionIndex;
    private static readonly string[] Suggestions = { "今天先做什么？", "帮我照料农场。", "我想调整一下安排。" };
    public void OpenChatOnly()
    {
        _chatOnly = true;
        _activePanel = Panel.Chat;
        _chatMode = "chat";
        ActivateChatInput();
        _scrollBack = MaxChatScroll();
        _state.MarkConversationRead();
    }

    public void OpenMemoryOnly()
    {
        _memoryOnly = true;
        _activePanel = Panel.Memory;
        _onRefreshMemory();
    }


    // -----------------------------------------------------------------------
    // Callbacks
    // -----------------------------------------------------------------------

    /// <summary>Submits a life-chat message (mode = "chat" or "plan").</summary>
    private readonly Func<string, string, bool> _onSubmitLifeChat;

    /// <summary>Closes this menu and opens CompanionCommandMenu with optional prefill.</summary>
    private readonly Action<string> _onOpenCommandMenu;

    /// <summary>Opens the CompanionSetupMenu.</summary>
    private readonly Action _onOpenSetup;
    private readonly Action? _onOpenDirections;

    /// <summary>Refreshes the confirmed work plan when the plan panel opens.</summary>
    private readonly Action _onRefreshWork;

    /// <summary>Requests a fresh memory list (§1.5 life.memory.list) when the memory panel opens.</summary>
    private readonly Action _onRefreshMemory;

    /// <summary>Requests a fresh milestone snapshot (§2.1 life.milestones.get) when the plan panel opens.</summary>
    private readonly Action _onRefreshMilestones;

    /// <summary>Sends a memory edit request.</summary>
    private readonly Func<string, string?, string?, string?, bool> _onMemoryEdit;  // op, id, kind, text

    // -----------------------------------------------------------------------
    // Read-only state (mirrored from LifeMenuUiState)
    // -----------------------------------------------------------------------

    private readonly LifeMenuUiState _state;

    // -----------------------------------------------------------------------
    // Chat panel state
    // -----------------------------------------------------------------------

    private string _chatMode = "chat"; // "chat" | "plan"
    private TextBox _chatInput = null!;
    private IReadOnlyList<CompanionConversationEntry> ChatHistory => _state.Conversation;
    private int _seenConversationRevision = -1;
    public bool IsChatVisible => _activePanel == Panel.Chat;
    private int _scrollBack;

    // -----------------------------------------------------------------------
    // Memory panel state
    // -----------------------------------------------------------------------

    private TextBox _memoryAddInput = null!;
    private string _memoryAddKind = "preference"; // "preference" | "agreement"
    private string? _memoryDeletePendingId;   // delete is a two-step, explicitly confirmed action
    private string? _memoryCorrectPendingId;  // correct loads the entry text into the input box
    private string? _memorySelectedId;        // entry shown full-text in the detail strip
    private readonly Action<string, DiaryQuery, string?, string?, string?>? _sendDiary;
    private bool _journal;
    private int _filter;
    private static readonly string[] DiaryViews = { "events", "date", "notes", "usage" };
    private static readonly string[] FilterLabels = { "主题", "日期 / 季节", "记忆版本", "用量" };
    private DiaryQuery _query = new();
    private string? _pendingDiary;
    private string? _diaryFeedback;
    private int? _nextOffset;
    private List<MemoryEntrySnapshot> _diaryEntries = new();
    private IReadOnlyList<MemoryEntrySnapshot> VisibleEntries => _journal ? _diaryEntries : _state.MemoryEntries;
    private Rectangle DiaryTab => new(_memBackRect.Right + 8, _memBackRect.Y, 112, 30);
    private Rectangle PreviousPage => new(DiaryTab.Right + 8, DiaryTab.Y, 68, 30);
    private Rectangle NextPage => new(PreviousPage.Right + 4, DiaryTab.Y, 68, 30);
    private Rectangle Revisions => new(NextPage.Right + 4, DiaryTab.Y, 64, 30);
    private Rectangle SourceLink => new(Revisions.Right + 4, DiaryTab.Y, 64, 30);

    private void RequestDiary(DiaryQuery query, string? op = null, string? id = null, string? text = null)
    {
        _query = query;
        _pendingDiary = Guid.NewGuid().ToString("N");
        _diaryFeedback = "正在读取…";
        _diaryEntries.Clear();
        _memorySelectedId = null;
        _memoryScroll = 0;
        _nextOffset = null;
        _sendDiary?.Invoke(_pendingDiary, query, op, id, text);
    }

    public void ReceiveDiary(LifeMemoryStatePayload state)
    {
        if (!_journal || state.RequestId != _pendingDiary) return;
        _pendingDiary = null;
        _nextOffset = state.NextOffset;
        _diaryFeedback = state.Status == "confirmed" ? null : state.Reason ?? "日记读取失败";
        _diaryEntries = state.Entries.Select(e => new MemoryEntrySnapshot(e.Id, e.Kind, e.Text,
            e.Source, e.GameDate, e.CreatedAt, e.Detail, e.SourceEventId, e.CanWithdraw == true, e.CanCorrect == true)).ToList();
    }

    private int _memoryScroll;
    private int _memoryDetailScroll;
    private int _careScroll;

    // -----------------------------------------------------------------------
    // Layout rectangles
    // -----------------------------------------------------------------------

    private Rectangle _closeButtonRect;

    // Main panel buttons
    private Rectangle _chatButtonRect;
    private Rectangle _planButtonRect;
    private Rectangle _taskButtonRect;
    private Rectangle _memoryButtonRect;
    private Rectangle _setupButtonRect;
    private Rectangle _careButtonRect;

    // Chat panel
    private Rectangle _chatModeToggleRect;
    private Rectangle _chatSendRect;
    private Rectangle _chatBackRect;
    private Rectangle _chatViewport;
    private Rectangle _careViewport;

    // Memory panel
    private Rectangle _memBackRect;
    private Rectangle _memAddKindRect;
    private Rectangle _memAddSendRect;
    private Rectangle _memCancelEditRect;
    private Rectangle _memConfirmYesRect;
    private Rectangle _memConfirmNoRect;
    private Rectangle _memViewport;
    private Rectangle _memDetailCorrectRect;
    private Rectangle _memDetailDeleteRect;

    /// <summary>Height of the detail strip that shows the selected entry's full text.</summary>
    private int MemDetailStripHeight => Math.Min(180, _memViewport.Height / 2);
    private int MemoryRowHeight => Game1.smallFont.LineSpacing * 2 + 20;
    private Rectangle MemoryListViewport => new(_memViewport.X, _memViewport.Y, _memViewport.Width, _memViewport.Height - (_memorySelectedId != null ? MemDetailStripHeight + 8 : 0));
    private Rectangle MemoryDetailTextViewport => new(MemDetailStripRect.X + 12, MemDetailStripRect.Y + 48, MemDetailStripRect.Width - 24, MemDetailStripRect.Height - 60);

    private int _layoutWidth;
    private int _layoutHeight;

    // -----------------------------------------------------------------------

    /// <summary>
    /// Initializes the life menu.
    /// </summary>
    public CompanionLifeMenu(
        LifeMenuUiState state,
        Func<string, string, bool> onSubmitLifeChat,
        Action<string> onOpenCommandMenu,
        Action onOpenSetup,
        Action onRefreshWork,
        Action onRefreshMemory,
        Action onRefreshMilestones,
        Func<string, string?, string?, string?, bool> onMemoryEdit, Action? onOpenDirections = null,
        Action<string, DiaryQuery, string?, string?, string?>? sendDiary = null)
        : base(
            Math.Max(0, (Game1.uiViewport.Width - 640) / 2),
            Math.Max(0, (Game1.uiViewport.Height - 500) / 2),
            Math.Min(640, Math.Max(480, Game1.uiViewport.Width - 32)),
            Math.Min(500, Math.Max(400, Game1.uiViewport.Height - 32)))
    {
        _sendDiary = sendDiary;
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _onSubmitLifeChat = onSubmitLifeChat ?? throw new ArgumentNullException(nameof(onSubmitLifeChat));
        _onOpenCommandMenu = onOpenCommandMenu ?? throw new ArgumentNullException(nameof(onOpenCommandMenu));
        _onOpenDirections = onOpenDirections;
        _onOpenSetup = onOpenSetup ?? throw new ArgumentNullException(nameof(onOpenSetup));
        _onRefreshWork = onRefreshWork ?? throw new ArgumentNullException(nameof(onRefreshWork));
        _onRefreshMemory = onRefreshMemory ?? throw new ArgumentNullException(nameof(onRefreshMemory));
        _onRefreshMilestones = onRefreshMilestones ?? throw new ArgumentNullException(nameof(onRefreshMilestones));
        _onMemoryEdit = onMemoryEdit ?? throw new ArgumentNullException(nameof(onMemoryEdit));

        BuildLayout();
    }

    private void BuildLayout()
    {
        _layoutWidth = Game1.uiViewport.Width;
        _layoutHeight = Game1.uiViewport.Height;

        int w = Math.Min(640, Math.Max(480, Game1.uiViewport.Width - 32));
        int h = Math.Min(500, Math.Max(400, Game1.uiViewport.Height - 32));
        width = w;
        height = h;
        xPositionOnScreen = Math.Max(0, (Game1.uiViewport.Width - w) / 2);
        yPositionOnScreen = Math.Max(0, (Game1.uiViewport.Height - h) / 2);

        _closeButtonRect = new Rectangle(xPositionOnScreen + w - 40, yPositionOnScreen + 12, 28, 28);

        // Main panel buttons
        int btnY = yPositionOnScreen + 80;
        int btnH = 44;
        int btnW = w - 48;
        _chatButtonRect = new Rectangle(xPositionOnScreen + 24, btnY, btnW, btnH);
        _planButtonRect = new Rectangle(xPositionOnScreen + 24, btnY + 54, btnW, btnH);
        _taskButtonRect = new Rectangle(xPositionOnScreen + 24, btnY + 108, btnW, btnH);
        _memoryButtonRect = new Rectangle(xPositionOnScreen + 24, btnY + 162, btnW, btnH);
        _setupButtonRect = new Rectangle(xPositionOnScreen + 24, btnY + 216, btnW, btnH);
        _careButtonRect = new Rectangle(xPositionOnScreen + 24, btnY + 270, btnW, btnH);

        // Chat panel
        Texture2D? tbTex = null;
        try { tbTex = Game1.content.Load<Texture2D>(@"LooseSprites\textBox"); } catch { }

        if (_chatInput is null)
        {
            _chatInput = new TextBox(tbTex, null, Game1.smallFont, Game1.textColor)
            { limitWidth = false, textLimit = LifeChatSubmitPayload.MaxTextLength };
        }
        int chatInputY = yPositionOnScreen + h - 64;
        _chatInput.X = xPositionOnScreen + 24;
        _chatInput.Y = chatInputY;
        _chatInput.Width = w - 220;
        _chatInput.Height = 44;

        _chatModeToggleRect = new Rectangle(xPositionOnScreen + w - 190, chatInputY, 100, 44);
        _chatSendRect = new Rectangle(xPositionOnScreen + w - 84, chatInputY, 60, 44);
        _chatBackRect = new Rectangle(xPositionOnScreen + 24, yPositionOnScreen + 46, 72, 30);
        _chatViewport = new Rectangle(xPositionOnScreen + 24, yPositionOnScreen + 86, w - 48, h - 160);
        _careViewport = new Rectangle(xPositionOnScreen + 24, yPositionOnScreen + 86, w - 48, h - 112);

        // Memory panel
        if (_memoryAddInput is null)
        {
            _memoryAddInput = new TextBox(tbTex, null, Game1.smallFont, Game1.textColor)
            { limitWidth = false, textLimit = 200 };
        }
        int memInputY = yPositionOnScreen + h - 68;
        _memoryAddInput.X = xPositionOnScreen + 24;
        _memoryAddInput.Y = memInputY;
        _memoryAddInput.Width = w - 260;
        _memoryAddInput.Height = 40;

        _memAddKindRect = new Rectangle(xPositionOnScreen + w - 230, memInputY, 110, 40);
        _memAddSendRect = new Rectangle(xPositionOnScreen + w - 114, memInputY, 90, 40);
        _memCancelEditRect = new Rectangle(xPositionOnScreen + w - 230, memInputY - 44, 110, 36);
        _memBackRect = new Rectangle(xPositionOnScreen + 24, yPositionOnScreen + 46, 72, 30);
        _memViewport = new Rectangle(xPositionOnScreen + 24, yPositionOnScreen + 86, w - 48, h - 170);

        // Selected-entry detail strip (bottom of the list viewport)
        _memDetailCorrectRect = new Rectangle(_memViewport.Right - 150, _memViewport.Bottom - MemDetailStripHeight + 8, 66, 34);
        _memDetailDeleteRect = new Rectangle(_memViewport.Right - 78, _memViewport.Bottom - MemDetailStripHeight + 8, 66, 34);

        // Delete-confirmation strip (fixed position, overlays the top of the list)
        int stripY = yPositionOnScreen + 46;
        _memConfirmYesRect = new Rectangle(xPositionOnScreen + w - 170, stripY, 72, 30);
        _memConfirmNoRect = new Rectangle(xPositionOnScreen + w - 92, stripY, 72, 30);
    }

    public override void gameWindowSizeChanged(Rectangle oldBounds, Rectangle newBounds)
    {
        base.gameWindowSizeChanged(oldBounds, newBounds);
        BuildLayout();
    }

    public override void receiveKeyPress(Keys key)
    {
        if (key == Keys.Escape)
        {
            if (_activePanel != Panel.Main)
            {
                if (_activePanel == Panel.Memory && (_memoryDeletePendingId != null || _memoryCorrectPendingId != null))
                {
                    _memoryDeletePendingId = null;
                    _memoryCorrectPendingId = null;
                    return;
                }
                if (_activePanel == Panel.Memory)
                {
                    // Second Esc clears the selection, a third returns to main.
                    if (_memorySelectedId != null)
                    {
                        _memorySelectedId = null;
                        return;
                    }
                }
                if (_memoryOnly || _chatOnly) exitThisMenu(playSound: false);
                else _activePanel = Panel.Main;
                return;
            }
            exitThisMenu(playSound: false);
            return;
        }
        if (key == Keys.Enter)
        {
            if (_activePanel == Panel.Chat) SubmitChat();
            return;
        }
        base.receiveKeyPress(key);
    }

    public override void receiveScrollWheelAction(int direction)
    {
        if (_activePanel == Panel.Chat)
            _scrollBack = Math.Clamp(_scrollBack + (direction > 0 ? -48 : 48), 0, MaxChatScroll());
        else if (_activePanel == Panel.Memory)
        {
            int delta = direction > 0 ? -48 : 48;
            if (_memorySelectedId != null && MemDetailStripRect.Contains(Game1.getOldMouseX(), Game1.getOldMouseY()))
                _memoryDetailScroll = Math.Clamp(_memoryDetailScroll + delta, 0, MaxMemoryDetailScroll());
            else _memoryScroll = Math.Clamp(_memoryScroll + delta, 0, MaxMemScroll());
        }
        else if (_activePanel == Panel.Care)
            _careScroll = Math.Clamp(_careScroll + (direction > 0 ? 48 : -48), 0, MaxCareScroll());
        base.receiveScrollWheelAction(direction);
    }

    public override void receiveLeftClick(int x, int y, bool playSound = true)
    {
        base.receiveLeftClick(x, y, playSound);

        if (_closeButtonRect.Contains(x, y)) { exitThisMenu(playSound: false); return; }

        if (_activePanel == Panel.Main)
        {
            HandleMainClick(x, y);
            return;
        }
        if (_activePanel == Panel.Chat)
        {
            HandleChatClick(x, y);
            return;
        }
        if (_activePanel == Panel.Memory)
        {
            HandleMemoryClick(x, y);
            return;
        }
        if (_activePanel == Panel.Care && _chatBackRect.Contains(x, y))
        {
            _activePanel = Panel.Main;
        }
    }

    // -----------------------------------------------------------------------
    // Main panel
    // -----------------------------------------------------------------------

    private void HandleMainClick(int x, int y)
    {
        if (_chatButtonRect.Contains(x, y))
        {
            _chatMode = "chat";
            _activePanel = Panel.Chat;
            ActivateChatInput();
            return;
        }
        if (_planButtonRect.Contains(x, y))
        {
            exitThisMenu(false);
            _onOpenCommandMenu(string.Empty);
            return;
        }
        if (_taskButtonRect.Contains(x, y))
        {
            exitThisMenu(false);
            _onOpenDirections?.Invoke();
            return;
        }
        if (_memoryButtonRect.Contains(x, y))
        {
            _activePanel = Panel.Memory;
            _onRefreshMemory();
            return;
        }
        if (_careButtonRect.Contains(x, y))
        {
            _activePanel = Panel.Care;
            _careScroll = MaxCareScroll();
            _state.MarkAllCareHintsRead();
            return;
        }
        if (_setupButtonRect.Contains(x, y))
        {
            _onOpenSetup();
            // Keep life menu open behind setup; setup callbacks will refresh state.
            return;
        }
    }

    // -----------------------------------------------------------------------
    // Chat panel
    // -----------------------------------------------------------------------

    private void ActivateChatInput()
    {
        _chatInput.Text = string.Empty;
        _chatInput.SelectMe();
        if (Game1.keyboardDispatcher != null)
            Game1.keyboardDispatcher.Subscriber = _chatInput;
    }

    private void HandleChatClick(int x, int y)
    {
        if (_chatOnly && _chatBackRect.Contains(x, y)) { exitThisMenu(false); return; }
        if (_chatBackRect.Contains(x, y)) { _activePanel = Panel.Main; return; }

        if (_chatModeToggleRect.Contains(x, y))
        {
            _chatInput.Text = Suggestions[_suggestionIndex++ % Suggestions.Length];
            return;
        }
        if (_chatSendRect.Contains(x, y)) { SubmitChat(); return; }

        if (_chatInput.X <= x && x <= _chatInput.X + _chatInput.Width &&
            _chatInput.Y <= y && y <= _chatInput.Y + _chatInput.Height)
        {
            _chatInput.SelectMe();
            if (Game1.keyboardDispatcher != null)
                Game1.keyboardDispatcher.Subscriber = _chatInput;
        }
    }

    private void SubmitChat()
    {
        string text = _chatInput?.Text.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (_state.IsChatPending) return;

        bool ok = _onSubmitLifeChat(text, _chatMode);
        if (ok)
        {
            bool followBottom = _scrollBack >= MaxChatScroll() - 24;
            _chatInput!.Text = string.Empty;
            if (followBottom) _scrollBack = MaxChatScroll();
        }
    }

    private static string ConversationText(CompanionConversationEntry entry) => $"{FormatGameDate(entry.GameDate)}\n{entry.Text}";

    private int ChatEntryHeight(string speaker, string text)
    {
        string wrapped = Game1.parseText($"[{speaker}]: {text}", Game1.smallFont, _chatViewport.Width - 8);
        return (int)Game1.smallFont.MeasureString(wrapped).Y + 8;
    }

    private int MaxChatScroll()
    {
        int total = ChatHistory.Sum(m => ChatEntryHeight(m.Speaker, ConversationText(m)));
        int height = _chatViewport.Height - PlanInfoBandHeight();
        return Math.Max(0, total - height);
    }

    // -----------------------------------------------------------------------
    // Plan-mode milestone info band (§2)
    // -----------------------------------------------------------------------

    /// <summary>Vertical space the fixed work-projection lines occupy at the top of the plan band.</summary>
    private const int PlanInfoLinesHeight = 64;

    /// <summary>At most this many milestone nodes are rendered in the plan info band.</summary>
    private const int MaxVisibleMilestoneNodes = 3;

    /// <summary>Total height of the plan-mode info band (work lines + milestone nodes).</summary>
    private int PlanInfoBandHeight()
    {
        if (_chatMode != "plan") return 0;
        int nodesHeight = 0;
        int shown = Math.Min(_state.MilestoneNodes.Count, MaxVisibleMilestoneNodes);
        for (int i = 0; i < shown; i++)
            nodesHeight += MilestoneNodeHeight(_state.MilestoneNodes[i]);
        if (_state.MilestoneNodes.Count > 0)
            nodesHeight += 4 + (_state.MilestoneNodes.Count > MaxVisibleMilestoneNodes ? 20 : 0);
        return PlanInfoLinesHeight + nodesHeight;
    }

    private static bool HasPendingGap(MilestoneNodeSnapshot node) =>
        node.PrepItems.Any(p => p.Status is "pending" or "unknown");

    private static int MilestoneNodeHeight(MilestoneNodeSnapshot node) => HasPendingGap(node) ? 40 : 20;

    private static string MilestoneDaysLabel(int? daysUntil) => daysUntil switch
    {
        null => string.Empty,
        0 => "就是今天",
        > 0 => $"还有{daysUntil}天",
        _ => "已过期"
    };

    /// <summary>Renders up to <see cref="MaxVisibleMilestoneNodes"/> milestone nodes, two lines each.</summary>
    private void DrawMilestoneInfoBand(SpriteBatch b, int startY)
    {
        float ny = startY;
        int shown = Math.Min(_state.MilestoneNodes.Count, MaxVisibleMilestoneNodes);
        for (int i = 0; i < shown; i++)
        {
            var node = _state.MilestoneNodes[i];
            string line1 = $"[{LifeMenuUiState.MilestoneStatusLabel(node.Status, node.Verification)}] {node.Title}";
            if (!string.IsNullOrWhiteSpace(node.TargetDate))
                line1 += $" · {FormatGameDate(node.TargetDate)}";
            string days = MilestoneDaysLabel(node.DaysUntil);
            if (!string.IsNullOrEmpty(days))
                line1 += $" · {days}";
            b.DrawString(Game1.smallFont, ClipToWidth(Game1.smallFont, line1, _chatViewport.Width - 8),
                new Vector2(_chatViewport.X + 4, ny), Color.DarkSlateGray);

            var gap = node.PrepItems.FirstOrDefault(p => p.Status is "pending" or "unknown");
            if (gap != null)
            {
                string line2 = $"缺口：{gap.Label}";
                b.DrawString(Game1.smallFont, ClipToWidth(Game1.smallFont, line2, _chatViewport.Width - 8),
                    new Vector2(_chatViewport.X + 4, ny + 18), Color.DimGray);
            }
            ny += MilestoneNodeHeight(node);
        }
        if (_state.MilestoneNodes.Count > MaxVisibleMilestoneNodes)
        {
            b.DrawString(Game1.smallFont, $"共{_state.MilestoneNodes.Count}条，可在对话中详谈",
                new Vector2(_chatViewport.X + 4, ny + 2), Color.DimGray);
        }
    }

    private string CareEntryText(PendingCareHint hint)
    {
        string kind = hint.Kind switch
        {
            "morning" => "早晨",
            "evening" => "傍晚",
            "work-done" => "工作后",
            "milestone" => "计划提醒",
            _ => "消息"
        };
        return $"[{FormatGameDate(hint.GameDate)} · {kind}] {hint.Text}";
    }

    private int CareEntryHeight(PendingCareHint hint)
    {
        string wrapped = Game1.parseText(CareEntryText(hint), Game1.smallFont, _careViewport.Width - 8);
        return (int)Game1.smallFont.MeasureString(wrapped).Y + 12;
    }

    private int MaxCareScroll()
    {
        int total = _state.RecentCareHints.Sum(CareEntryHeight);
        return Math.Max(0, total - _careViewport.Height);
    }

    // -----------------------------------------------------------------------
    // Memory panel
    // -----------------------------------------------------------------------

    private void HandleMemoryClick(int x, int y)
    {
        if (_memBackRect.Contains(x, y))
        {
            if (_memoryOnly || _chatOnly) exitThisMenu(playSound: false);
            else _activePanel = Panel.Main;
            return;
        }

        if (_memoryDeletePendingId == null && _sendDiary != null && DiaryTab.Contains(x, y))
        {
            _journal = !_journal;
            _memorySelectedId = _memoryCorrectPendingId = null;
            _memoryAddInput.Text = "";
            _memoryScroll = 0;
            if (_journal) RequestDiary(new());
            else _onRefreshMemory();
            return;
        }
        if (_pendingDiary != null && _journal) return;
        var chosen = VisibleEntries.FirstOrDefault(e => e.Id == _memorySelectedId);
        if (_memoryDeletePendingId == null && _memoryCorrectPendingId == null &&
            SourceLink.Contains(x, y) && chosen?.SourceEventId is string source && source.Length > 0)
        {
            _journal = true;
            RequestDiary(new(SourceRef: source, View: chosen.Kind switch { "季度回顾" => "day", "当日概述" => "day-raw", _ => "evidence" }));
            return;
        }
        if (_journal && _memoryDeletePendingId == null && _memoryCorrectPendingId == null)
        {
            if (PreviousPage.Contains(x, y) && _query.Offset > 0)
            { RequestDiary(_query with { Offset = Math.Max(0, _query.Offset - 12) }); return; }
            if (NextPage.Contains(x, y) && _nextOffset is int next)
            { RequestDiary(_query with { Offset = next }); return; }
            if (Revisions.Contains(x, y) && _memorySelectedId != null)
            { RequestDiary(new(SourceRef: _memorySelectedId, View: _query.View is "notes" or "versions" ? "versions" : "revisions")); return; }
        }

        // Wait for the persisted edit response before accepting another change.
        if (_state.PendingMemoryEditRequestId != null) return;

        // Delete confirmation takes priority while pending.
        if (_memoryDeletePendingId != null)
        {
            if (_memConfirmYesRect.Contains(x, y))
            {
                if (_journal) RequestDiary(_query, "delete", _memoryDeletePendingId);
                else _onMemoryEdit("delete", _memoryDeletePendingId, null, null);
                _memoryDeletePendingId = null;
                _memorySelectedId = null;
            }
            else if (_memConfirmNoRect.Contains(x, y))
            {
                _memoryDeletePendingId = null;
            }
            return;
        }

        // Selected-entry detail strip: full text + correct/delete for this entry.
        var selected = VisibleEntries.FirstOrDefault(e => e.Id == _memorySelectedId);
        if (selected != null && MemDetailStripRect.Contains(x, y))
        {
            if (_journal || selected.Source != "system")
            {
                if ((!_journal || selected.CanCorrect) && _memDetailCorrectRect.Contains(x, y))
                {
                    _memoryCorrectPendingId = selected.Id;
                    _memoryDeletePendingId = null;
                    _memoryAddInput!.Text = selected.Text;
                    _memoryAddInput.SelectMe();
                    if (Game1.keyboardDispatcher != null)
                        Game1.keyboardDispatcher.Subscriber = _memoryAddInput;
                }
                else if ((!_journal || selected.CanWithdraw) && _memDetailDeleteRect.Contains(x, y))
                {
                    _memoryDeletePendingId = selected.Id;
                    _memoryCorrectPendingId = null;
                }
            }
            return;
        }

        if (_memAddKindRect.Contains(x, y))
        {
            if (_journal && _memoryCorrectPendingId == null) _filter = (_filter + 1) % DiaryViews.Length;
            else if (_memoryCorrectPendingId == null)
                _memoryAddKind = _memoryAddKind == "preference" ? "agreement" : "preference";
            return;
        }
        if (_memoryCorrectPendingId != null && _memCancelEditRect.Contains(x, y))
        {
            _memoryCorrectPendingId = null;
            _memoryAddInput!.Text = string.Empty;
            return;
        }
        if (_memAddSendRect.Contains(x, y))
        {
            string text = _memoryAddInput?.Text.Trim() ?? string.Empty;
            if (_journal)
            {
                if (_memoryCorrectPendingId != null)
                {
                    if (text.Length == 0) return;
                    RequestDiary(_query, "correct", _memoryCorrectPendingId, text);
                    _memoryCorrectPendingId = null;
                    _memoryAddInput!.Text = "";
                }
                else RequestDiary(_filter == 1 ? new(GameDate: text, View: "date") : new(Query: text, View: DiaryViews[_filter]));
                return;
            }
            if (!string.IsNullOrWhiteSpace(text))
            {
                bool ok;
                if (_memoryCorrectPendingId != null)
                {
                    ok = _onMemoryEdit("correct", _memoryCorrectPendingId, null, text);
                    if (ok) _memoryCorrectPendingId = null;
                }
                else
                {
                    ok = _onMemoryEdit("add", null, _memoryAddKind, text);
                }
                if (ok) _memoryAddInput!.Text = string.Empty;
            }
            return;
        }

        if (_memoryAddInput.X <= x && x <= _memoryAddInput.X + _memoryAddInput.Width &&
            _memoryAddInput.Y <= y && y <= _memoryAddInput.Y + _memoryAddInput.Height)
        {
            _memoryAddInput.SelectMe();
            if (Game1.keyboardDispatcher != null)
                Game1.keyboardDispatcher.Subscriber = _memoryAddInput;
            return;
        }

        // The list selects; editing lives in the separate detail panel.
        if (!MemoryListViewport.Contains(x, y)) return;
        int index = (y - MemoryListViewport.Y + _memoryScroll) / MemoryRowHeight;
        if (index >= 0 && index < VisibleEntries.Count)
        {
            _memorySelectedId = VisibleEntries[index].Id;
            _memoryDetailScroll = 0;
            _memoryScroll = Math.Clamp(_memoryScroll, 0, MaxMemScroll());
        }
    }

    /// <summary>Rectangle of the selected-entry detail strip at the bottom of the list.</summary>
    private Rectangle MemDetailStripRect =>
        new(_memViewport.X, _memViewport.Bottom - MemDetailStripHeight, _memViewport.Width, MemDetailStripHeight);

    private int MaxMemScroll()
    {
        int total = VisibleEntries.Count * MemoryRowHeight;
        return Math.Max(0, total - MemoryListViewport.Height);
    }

    private int MaxMemoryDetailScroll()
    {
        var entry = VisibleEntries.FirstOrDefault(e => e.Id == _memorySelectedId);
        if (entry == null) return 0;
        string text = Game1.parseText(entry.Detail ?? entry.Text, Game1.smallFont, MemoryDetailTextViewport.Width);
        return Math.Max(0, (int)Game1.smallFont.MeasureString(text).Y - MemoryDetailTextViewport.Height);
    }

    // -----------------------------------------------------------------------
    // Draw
    // -----------------------------------------------------------------------

    public override void draw(SpriteBatch b)
    {
        if (_layoutWidth != Game1.uiViewport.Width || _layoutHeight != Game1.uiViewport.Height)
            BuildLayout();

        if (_seenConversationRevision != _state.ConversationRevision)
        {
            _seenConversationRevision = _state.ConversationRevision;
            _scrollBack = MaxChatScroll();
        }
        if (IsChatVisible) _state.MarkConversationRead();

        b.Draw(Game1.fadeToBlackRect, Game1.graphics.GraphicsDevice.Viewport.Bounds, Color.Black * 0.45f);
        drawTextureBox(b, xPositionOnScreen, yPositionOnScreen, width, height, Color.White);

        // Close button
        b.DrawString(Game1.smallFont, "X",
            new Vector2(_closeButtonRect.X + 8, _closeButtonRect.Y + 2), Color.Red);

        switch (_activePanel)
        {
            case Panel.Main: DrawMainPanel(b); break;
            case Panel.Chat: DrawChatPanel(b); break;
            case Panel.Memory: DrawMemoryPanel(b); break;
            case Panel.Care: DrawCarePanel(b); break;
        }

        drawMouse(b);
    }

    private void DrawMainPanel(SpriteBatch b)
    {
        // Header: name + personality natural-language line
        string header = PersonalityLine(_state.CompanionName, _state.Personality);
        b.DrawString(Game1.dialogueFont, header,
            new Vector2(xPositionOnScreen + 24, yPositionOnScreen + 12), Game1.textColor);

        // Unread care-hint indicator
        if (_state.UnreadCareHints.Count > 0)
        {
            b.DrawString(Game1.smallFont,
                $"阿星有 {_state.UnreadCareHints.Count} 条消息想和你聊聊 →",
                new Vector2(xPositionOnScreen + 24, yPositionOnScreen + 50), Color.DarkOrange);
        }

        int mx = Game1.getOldMouseX(), my = Game1.getOldMouseY();
        DrawButton(b, _chatButtonRect, "直接对话", Color.SteelBlue, _chatButtonRect.Contains(mx, my));
        DrawButton(b, _planButtonRect, "查看当前计划", Color.SaddleBrown, _planButtonRect.Contains(mx, my));
        DrawButton(b, _taskButtonRect, "确定大方向", Color.ForestGreen, _taskButtonRect.Contains(mx, my));

        DrawButton(b, _memoryButtonRect, "查看记忆", Color.DarkOrchid, _memoryButtonRect.Contains(mx, my));
        DrawButton(b, _setupButtonRect, "伙伴设置", Color.SlateGray, _setupButtonRect.Contains(mx, my));
        int unread = _state.UnreadCareHints.Count;
        string careLabel = unread > 0 ? $"伙伴消息  （{unread} 条新消息）" : "伙伴消息";
        DrawButton(b, _careButtonRect, careLabel, Color.DarkOrange, _careButtonRect.Contains(mx, my));
    }

    private void DrawChatPanel(SpriteBatch b)
    {
        string modeLabel = "和" + _state.CompanionName + "对话";
        b.DrawString(Game1.dialogueFont, modeLabel,
            new Vector2(xPositionOnScreen + 24, yPositionOnScreen + 12), Game1.textColor);

        DrawButton(b, _chatBackRect, "← 返回", Color.SlateGray,
            _chatBackRect.Contains(Game1.getOldMouseX(), Game1.getOldMouseY()));

        if (_chatMode == "plan")
        {
            string current = _state.WorkPaused ? "已暂停" : _state.WorkMode == "free" ? "自主帮忙中" : "按指令帮忙";
            string goal = _state.WorkGoal ?? "还没有设定目标";
            string next = _state.ActiveGoalSummaries.FirstOrDefault()
                ?? _state.RecentTodoSummaries.FirstOrDefault()
                ?? "眼下没有待办，可商量下一步";
            string wait = _state.WaitingConditions.FirstOrDefault()
                ?? _state.PlanWaitReason
                ?? "没有等待条件";
            string[] lines = { $"当前：{current}　目标：{goal}", $"近期：{next}", $"等待：{wait}" };
            for (int i = 0; i < lines.Length; i++)
                b.DrawString(Game1.smallFont, ClipToWidth(Game1.smallFont, lines[i], _chatViewport.Width - 8),
                    new Vector2(_chatViewport.X + 4, _chatViewport.Y + i * 20), Color.DarkSlateGray);

            DrawMilestoneInfoBand(b, _chatViewport.Y + PlanInfoLinesHeight);
        }

        int infoBandHeight = PlanInfoBandHeight();
        Rectangle historyViewport = _chatMode == "plan"
            ? new Rectangle(_chatViewport.X, _chatViewport.Y + infoBandHeight, _chatViewport.Width, _chatViewport.Height - infoBandHeight)
            : _chatViewport;
        if (ChatHistory.Count == 0)
            b.DrawString(Game1.smallFont, "聊聊近况、安排农活，或告诉我你的想法。",
                new Vector2(historyViewport.X + 4, historyViewport.Y + 8), Color.DimGray);
        // Chat history
        float cy = historyViewport.Y - _scrollBack;
        foreach (var message in ChatHistory)
        {
            Color color = message.IsPlayer ? Color.DarkBlue : Color.DarkGreen;
            string line = $"[{message.Speaker}]: {ConversationText(message)}";
            string wrapped = Game1.parseText(line, Game1.smallFont, historyViewport.Width - 8);
            int entryHeight = (int)Game1.smallFont.MeasureString(wrapped).Y + 8;
            if (cy + entryHeight > historyViewport.Top && cy < historyViewport.Bottom)
                ClippedSpriteText.Draw(b, Game1.smallFont, wrapped,
                    new Vector2(historyViewport.X + 4, cy), color, historyViewport);
            cy += entryHeight;
        }

        // Chat status
        if (_state.IsChatPending)
        {
            string statusMsg = _state.ChatStatus switch
            {
                LifeChatStatus.Queued => $"排队中（位置 {_state.QueuePosition ?? 0}）…",
                LifeChatStatus.Processing => "伙伴正在思考…",
                _ => "发送中…"
            };
            b.DrawString(Game1.smallFont, statusMsg,
                new Vector2(historyViewport.X + 4, historyViewport.Bottom - 28), Color.DarkOrange);
        }

        int mx = Game1.getOldMouseX(), my = Game1.getOldMouseY();
        string toggleLabel = "聊什么？";
        DrawButton(b, _chatModeToggleRect, toggleLabel, Color.SaddleBrown, _chatModeToggleRect.Contains(mx, my));
        DrawButton(b, _chatSendRect, "发送", _state.IsChatPending ? Color.Gray : Color.ForestGreen,
            _chatSendRect.Contains(mx, my));
        _chatInput.Draw(b);

        if (_chatMode == "plan")
            b.DrawString(Game1.smallFont, "直接说出你的想法或安排",
                new Vector2(xPositionOnScreen + 112, yPositionOnScreen + 50), Color.DimGray);

    }

    private void DrawCarePanel(SpriteBatch b)
    {
        b.DrawString(Game1.dialogueFont, "伙伴消息",
            new Vector2(xPositionOnScreen + 24, yPositionOnScreen + 12), Game1.textColor);
        DrawButton(b, _chatBackRect, "← 返回", Color.SlateGray,
            _chatBackRect.Contains(Game1.getOldMouseX(), Game1.getOldMouseY()));

        if (_state.RecentCareHints.Count == 0)
        {
            b.DrawString(Game1.smallFont, "还没有伙伴消息。",
                new Vector2(_careViewport.X + 4, _careViewport.Y + 4), Game1.textColor);
            return;
        }

        _careScroll = Math.Clamp(_careScroll, 0, MaxCareScroll());
        float y = _careViewport.Y - _careScroll;
        foreach (var hint in _state.RecentCareHints)
        {
            string wrapped = Game1.parseText(CareEntryText(hint), Game1.smallFont, _careViewport.Width - 8);
            int height = (int)Game1.smallFont.MeasureString(wrapped).Y + 12;
            if (y + height > _careViewport.Top && y < _careViewport.Bottom)
                ClippedSpriteText.Draw(b, Game1.smallFont, wrapped,
                    new Vector2(_careViewport.X + 4, y), Game1.textColor, _careViewport);
            y += height;
        }
    }

    private void DrawMemoryPanel(SpriteBatch b)
    {
        b.DrawString(Game1.dialogueFont, _journal ? "伙伴日记" : "偏好与约定",
            new Vector2(xPositionOnScreen + 24, yPositionOnScreen + 12), Game1.textColor);

        if ((_journal ? _diaryFeedback : _state.MemoryEditFeedback) is string feedback)
            b.DrawString(Game1.smallFont, feedback,
                new Vector2(xPositionOnScreen + 210, yPositionOnScreen + 22), Color.DarkGreen);

        DrawButton(b, _memBackRect, "← 返回", Color.SlateGray,
            _memBackRect.Contains(Game1.getOldMouseX(), Game1.getOldMouseY()));
        if (_sendDiary != null)
            DrawButton(b, DiaryTab, _journal ? "偏好与约定" : "伙伴日记", Color.SaddleBrown, false);
        if (_journal)
        {
            if (_query.Offset > 0) DrawButton(b, PreviousPage, "上一页", Color.SaddleBrown, false);
            if (_nextOffset != null) DrawButton(b, NextPage, "下一页", Color.SaddleBrown, false);
            if (_memorySelectedId != null && _query.View != "usage") DrawButton(b, Revisions, "修订", Color.SaddleBrown, false);
        }

        if (VisibleEntries.FirstOrDefault(e => e.Id == _memorySelectedId)?.SourceEventId is { Length: > 0 })
            DrawButton(b, SourceLink, "依据", Color.SaddleBrown, false);
        var entries = VisibleEntries;
        Rectangle list = MemoryListViewport;
        _memoryScroll = Math.Clamp(_memoryScroll, 0, MaxMemScroll());
        int ey = list.Y - _memoryScroll;
        foreach (var entry in entries)
        {
            if (ey + MemoryRowHeight > list.Top && ey < list.Bottom)
            {
                string kind = entry.Kind switch { "preference" => "偏好", "agreement" => "约定", "event" => "共同经历", _ => entry.Kind };
                string source = entry.Source switch { "player" => "玩家", "companion" => "伙伴", "system" => "系统", _ => entry.Source };
                string selected = entry.Id == _memorySelectedId ? "▶ " : "";
                ClippedSpriteText.Draw(b, Game1.smallFont,
                    ClipToWidth(Game1.smallFont, $"{selected}{kind} · {source} · {FormatGameDate(entry.GameDate)}", list.Width - 16),
                    new Vector2(list.X + 8, ey + 4), Color.DarkSlateGray, list);
                ClippedSpriteText.Draw(b, Game1.smallFont,
                    ClipToWidth(Game1.smallFont, entry.Text, list.Width - 16),
                    new Vector2(list.X + 8, ey + Game1.smallFont.LineSpacing + 10), Game1.textColor, list);
            }
            ey += MemoryRowHeight;
        }

        var selectedEntry = entries.FirstOrDefault(e => e.Id == _memorySelectedId);
        if (selectedEntry != null)
        {
            Rectangle strip = MemDetailStripRect;
            drawTextureBox(b, strip.X, strip.Y, strip.Width, strip.Height, Color.White);
            b.DrawString(Game1.smallFont, ClipToWidth(Game1.smallFont, "全文 · 滚轮查看 · Esc 收起", strip.Width - 172),
                new Vector2(strip.X + 12, strip.Y + 10), Color.DarkSlateGray);
            _memoryDetailScroll = Math.Clamp(_memoryDetailScroll, 0, MaxMemoryDetailScroll());
            Rectangle textViewport = MemoryDetailTextViewport;
            ClippedSpriteText.Draw(b, Game1.smallFont,
                Game1.parseText(selectedEntry.Detail ?? selectedEntry.Text, Game1.smallFont, textViewport.Width),
                new Vector2(textViewport.X, textViewport.Y - _memoryDetailScroll), Game1.textColor, textViewport);
            if (_journal || selectedEntry.Source != "system")
            {
                int mx1 = Game1.getOldMouseX(), my1 = Game1.getOldMouseY();
                if (!_journal || selectedEntry.CanCorrect) DrawButton(b, _memDetailCorrectRect, "纠正", Color.SaddleBrown, _memDetailCorrectRect.Contains(mx1, my1));
                if (!_journal || selectedEntry.CanWithdraw) DrawButton(b, _memDetailDeleteRect, _journal ? "撤下" : "删除", Color.Firebrick, _memDetailDeleteRect.Contains(mx1, my1));
            }
        }

        if (entries.Count == 0)
        {
            b.DrawString(Game1.smallFont, _journal ? (_pendingDiary != null ? "" : "当前筛选没有记录。") : "还没有任何记忆。可以在聊天中记下约定或偏好。",
                new Vector2(_memViewport.X + 4, _memViewport.Y + 4), Color.DimGray);
        }

        // Delete-confirmation strip: deleting a memory always requires an explicit second click.
        if (_memoryDeletePendingId != null)
        {
            b.Draw(Game1.fadeToBlackRect,
                new Rectangle(_memViewport.X, _memConfirmYesRect.Y - 2, _memViewport.Width, 36),
                Color.Black * 0.75f);
            b.DrawString(Game1.smallFont, _journal ? "撤下这段经历？聊天原文仍保留。" : "确定删除这条记忆？",
                new Vector2(_memViewport.X + 4, _memConfirmYesRect.Y + 4), Color.White);
            int mx0 = Game1.getOldMouseX(), my0 = Game1.getOldMouseY();
            DrawButton(b, _memConfirmYesRect, "确认删除", Color.Firebrick,
                _memConfirmYesRect.Contains(mx0, my0));
            DrawButton(b, _memConfirmNoRect, "取消", Color.SlateGray,
                _memConfirmNoRect.Contains(mx0, my0));
        }

        // Add / correct memory input
        int mx = Game1.getOldMouseX(), my = Game1.getOldMouseY();
        bool correcting = _memoryCorrectPendingId != null;
        b.DrawString(Game1.smallFont, correcting ? "纠正记忆：" : _journal ? (_filter == 1 ? "年:季节:日 或 年:季节（如 1:spring）" : "主题或关键词，留空查看全部") : "新增：",
            new Vector2(xPositionOnScreen + 24, _memoryAddInput.Y - 24), Color.DimGray);
        _memoryAddInput.Draw(b);
        DrawButton(b, _memAddKindRect,
            _journal ? FilterLabels[_filter] : _memoryAddKind == "preference" ? "类型：偏好" : "类型：约定",
            Color.SaddleBrown, !correcting && _memAddKindRect.Contains(mx, my));
        DrawButton(b, _memAddSendRect, correcting ? "保存纠正" : _journal ? "查询" : "记下",
            _state.PendingMemoryEditRequestId != null ? Color.Gray : Color.ForestGreen,
            _memAddSendRect.Contains(mx, my));
        if (correcting)
        {
            DrawButton(b, _memCancelEditRect, "取消纠正", Color.SlateGray,
                _memCancelEditRect.Contains(mx, my));
        }
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static string PersonalityLine(string name, string personality) => personality switch
    {
        "gentle" => $"{name} 温柔地看着你",
        "lively" => $"{name} 活泼地向你打招呼",
        "calm" => $"{name} 沉稳地站在那里",
        "tsundere" => $"{name} 别过脸，但看上去很在意你",
        _ => $"{name} 看着你"
    };

    private static string FormatGameDate(string date)
    {
        string[] parts = date.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[0], out int year) ||
            !int.TryParse(parts[2], out int day)) return date;
        string season = parts[1] switch
        {
            "spring" => "春",
            "summer" => "夏",
            "fall" => "秋",
            "winter" => "冬",
            _ => parts[1]
        };
        return $"第{year}年{season}{day}日";
    }

    /// <summary>
    /// Truncates <paramref name="text"/> to a single line of at most
    /// <paramref name="maxWidth"/> pixels, appending an ellipsis when clipped.
    /// </summary>
    private static string ClipToWidth(SpriteFont font, string text, float maxWidth)
    {
        if (font.MeasureString(text).X <= maxWidth) return text;
        const string ellipsis = "…";
        float budget = maxWidth - font.MeasureString(ellipsis).X;
        var sb = new StringBuilder();
        float width = 0f;
        foreach (char c in text)
        {
            float charWidth = font.MeasureString(c.ToString()).X;
            if (width + charWidth > budget) break;
            sb.Append(c);
            width += charWidth;
        }
        return sb.ToString() + ellipsis;
    }

    private static void DrawButton(SpriteBatch b, Rectangle rect, string text, Color baseColor, bool hovered)
    {
        Color bg = hovered ? Color.Lerp(baseColor, Color.White, 0.25f) : baseColor;
        b.Draw(Game1.fadeToBlackRect, rect, bg * 0.85f);
        Vector2 sz = Game1.smallFont.MeasureString(text);
        b.DrawString(Game1.smallFont, text,
            new Vector2(rect.X + (rect.Width - sz.X) / 2f, rect.Y + (rect.Height - sz.Y) / 2f),
            Color.White);
    }

    protected override void cleanupBeforeExit()
    {
        base.cleanupBeforeExit();
        if (Game1.keyboardDispatcher?.Subscriber == _chatInput ||
            Game1.keyboardDispatcher?.Subscriber == _memoryAddInput)
            Game1.keyboardDispatcher.Subscriber = null;
    }
}
