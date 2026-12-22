using NE.ChatAI.Chats;

namespace NE.ChatAI.Controllers;

/// <summary>One message row in the chat feed: author, avatar, folded thought, Markdown text, inline editor, variants, and records.</summary>
internal sealed partial class ChatMessageItem : RecursiveObservable, IBindableItem, IContentItem
{
    private bool _thinking;
    private bool _hasVariants;

    [RecursiveMember(false)]
    public required string Id { get; init; }

    public bool IsContent => true;

    [RecursiveMember(false)]
    public MessageRole Role { get; set; }

    [RecursiveMember(false)]
    public bool Npc { get; set; }

    [RecursiveMember(false)]
    public string? Speaker { get; set; }

    [RecursiveMember]
    public partial string Author { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string? Avatar { get; set; }

    [RecursiveMember]
    public partial UIVisibility ActorAvatarVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial UIVisibility SceneAvatarVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility NpcAvatarVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial bool CanOpenAuthor { get; set; }

    [RecursiveMember]
    public partial string Text { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility LoadingVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility TextVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial string EditDraft { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility EditorVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility ToolsVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember(false)]
    public RecursiveCollection<MenuItem> Actions { get; } = [];

    [RecursiveMember]
    public partial string? Thought { get; set; }

    [RecursiveMember]
    public partial UIVisibility ThoughtVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIPhrase ThoughtTitle { get; set; } = new("chatai.chat.thought");

    [RecursiveMember]
    public partial string TokenCount { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIPhrase? TokenCountTooltip { get; set; }

    [RecursiveMember]
    public partial UIVisibility TokenCountVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial string VariantLabel { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility SwipeVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility FooterVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial bool HasPrevious { get; set; }

    [RecursiveMember]
    public partial bool HasNext { get; set; }

    [RecursiveMember(false)]
    public RecursiveCollection<ChatRecordItem> Records { get; } = [];

    public void ShowLoading(bool loading)
    {
        LoadingVisibility = loading ? UIVisibility.Visible : UIVisibility.Collapsed;
        TextVisibility = loading || EditorVisibility == UIVisibility.Visible ? UIVisibility.Collapsed : UIVisibility.Visible;
    }

    public void ShowEditor(string? draft)
    {
        EditDraft = draft ?? string.Empty;
        LoadingVisibility = UIVisibility.Collapsed;
        TextVisibility = draft is null ? UIVisibility.Visible : UIVisibility.Collapsed;
        EditorVisibility = draft is null ? UIVisibility.Collapsed : UIVisibility.Visible;
        ToolsVisibility = TextVisibility;
        SwipeVisibility = _hasVariants && draft is null ? UIVisibility.Visible : UIVisibility.Collapsed;
    }

    public void ShowVariants(string label, bool hasVariants, bool hasPrevious, bool hasNext)
    {
        _hasVariants = hasVariants;
        VariantLabel = label;
        SwipeVisibility = hasVariants && EditorVisibility == UIVisibility.Collapsed ? UIVisibility.Visible : UIVisibility.Collapsed;
        HasPrevious = hasPrevious;
        HasNext = hasNext;
    }

    public void ShowThought(string? thought, bool hidden, bool thinking)
    {
        Thought = string.IsNullOrEmpty(thought) ? null : thought;
        ThoughtVisibility = Thought is null || hidden ? UIVisibility.Collapsed : UIVisibility.Visible;

        if (thinking != _thinking)
        {
            _thinking = thinking;
            ThoughtTitle = new UIPhrase(thinking ? "chatai.chat.thinking" : "chatai.chat.thought");
        }
    }

    public void RefreshThought(bool hidden)
        => ShowThought(Thought, hidden, _thinking);

    public void SyncFooterVisibility()
        => FooterVisibility = Records.Count > 0 ? UIVisibility.Visible : UIVisibility.Collapsed;
}

/// <summary>One scenario record shown as a folded block under the message it follows or replaces up to.</summary>
internal sealed partial class ChatRecordItem : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public required string Id { get; init; }

    public bool IsContent => true;

    [RecursiveMember]
    public partial UIPhrase Title { get; set; } = new("chatai.scenarios.record");

    [RecursiveMember]
    public partial string Text { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility TextVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember]
    public partial string EditDraft { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility EditorVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial UIVisibility ToolsVisibility { get; set; } = UIVisibility.Visible;

    [RecursiveMember(false)]
    public RecursiveCollection<MenuItem> Actions { get; } =
    [
        UIMenuItems.Refresh(ChatController.RefreshAction),
        UIMenuItems.Delete(ChatController.DeleteAction)
    ];

    public void ShowEditor(string? draft)
    {
        EditDraft = draft ?? string.Empty;
        TextVisibility = draft is null ? UIVisibility.Visible : UIVisibility.Collapsed;
        EditorVisibility = draft is null ? UIVisibility.Collapsed : UIVisibility.Visible;
        ToolsVisibility = TextVisibility;
    }

    public void SetCanRefresh(bool canRefresh)
    {
        if (Actions.TryGet(ChatController.RefreshAction, out MenuItem? refresh))
            refresh.Enabled = canRefresh;
    }
}
