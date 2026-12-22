using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Hosting;

namespace NE.ChatAI.Scenarios;

/// <summary>Writes a record in place of a message slice: the messages stay in the feed and leave the prompt.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Replace", Description = "Writes a record sent in place of a message slice.", Icon = AppIcons.Regenerate, Color = ScenarioCatalog.WriteColor, AlwaysRuns = true)]
internal sealed class ReplaceRecordNode : IGraphNode
{
    public const string NodeKey = "chat.replace";

    [GraphInput(Title = "Slice", PinOnly = true, Required = true)]
    public MessageSlice? Slice { get; set; }

    [GraphInput(Title = "Text", PinOnly = true)]
    public string Text { get; set; } = string.Empty;

    [GraphInput(Title = "When", PinOnly = true, Description = "Writes this record only when true; unwired, always runs.")]
    public bool When { get; set; } = true;

    [GraphInput(Title = "Role")]
    public MessageRole Role { get; set; } = MessageRole.System;

    [GraphInput(Title = "Tag", MaxLength = 80)]
    public string Tag { get; set; } = string.Empty;

    [GraphInput(Title = "Template", MaxLines = 3, Placeholder = "{0}", Description = "Wraps the record when sent in the prompt; {0} is the record text.")]
    public string Template { get; set; } = string.Empty;

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);

        if (!scope.ShouldRunAction(context, When))
            return;

        if (Slice?.FirstMessageId is not string firstId || Slice.LastMessageId is not string lastId)
            throw new UINodeFailureException("The message slice has no messages to replace.");

        var cleaned = Text.Trim();

        if (cleaned.Length == 0)
            throw new UINodeFailureException("The record text is empty.");

        if (!scope.CommitToChat)
        {
            context.Log($"Preview: would replace [{firstId}..{lastId}] ({cleaned.Length} chars).");
            return;
        }

        (var generationId, var thought) = scope.ResolveSourceGeneration(context.NodeId);
        var invokedAtId = scope.Chat.Messages.Count > 0 ? scope.Chat.Messages[^1].Id : lastId;
        scope.StageRecord(new ChatRecord
        {
            Id = ChatLibrary.NewMessageId(),
            Scenario = scope.ScenarioId,
            Tag = string.IsNullOrWhiteSpace(Tag) ? null : Tag.Trim(),
            Replaces = [firstId, lastId],
            After = invokedAtId,
            Role = Role,
            Text = cleaned,
            Template = string.IsNullOrWhiteSpace(Template) ? null : Template.Trim(),
            Thought = thought,
            Generation = generationId
        });
    }
}

/// <summary>Writes a record immediately after the chat's last message, or after a wired slice's last message.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Insert", Description = "Writes a record after the chat's or a slice's last message.", Icon = UIGlyphs.Add, Color = ScenarioCatalog.WriteColor, AlwaysRuns = true)]
internal sealed class InsertRecordNode : IGraphNode
{
    public const string NodeKey = "chat.insert";

    [GraphInput(Title = "Text", PinOnly = true)]
    public string Text { get; set; } = string.Empty;

    [GraphInput(Title = "Slice", PinOnly = true)]
    public MessageSlice? Slice { get; set; }

    [GraphInput(Title = "When", PinOnly = true, Description = "Writes this record only when true; unwired, always runs.")]
    public bool When { get; set; } = true;

    [GraphInput(Title = "Role")]
    public MessageRole Role { get; set; } = MessageRole.System;

    [GraphInput(Title = "Tag", MaxLength = 80)]
    public string Tag { get; set; } = string.Empty;

    [GraphInput(Title = "Template", MaxLines = 3, Placeholder = "{0}", Description = "Wraps the record when sent in the prompt; {0} is the record text.")]
    public string Template { get; set; } = string.Empty;

    [GraphInput(Title = "One turn", Description = "Sends this record only while its anchor message is the very last message of the history.")]
    public bool OneTurn { get; set; }

    [GraphInput(Title = "Clear", Description = "Clears any active record with this Tag from this turn onward.")]
    public bool Clear { get; set; }

    [GraphInput(Title = "Ignore empty", Description = "Skips silently instead of failing when Text is blank.")]
    public bool IgnoreEmpty { get; set; }

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);

        if (!scope.ShouldRunAction(context, When))
            return;

        if (Clear)
        {
            var clearTag = Tag.Trim();

            if (clearTag.Length == 0)
                throw new UINodeFailureException("Tag is required when clearing a record.");

            var clearAfterId = Slice?.LastMessageId
                ?? (scope.Chat.Messages.Count > 0 ? scope.Chat.Messages[^1].Id : null)
                ?? throw new UINodeFailureException("The chat has no messages to clear a record after.");

            if (!scope.CommitToChat)
            {
                context.Log($"Preview: would clear tag '{clearTag}' after '{clearAfterId}'.");
                return;
            }

            (var clearGenId, _) = scope.ResolveSourceGeneration(context.NodeId);
            scope.StageRecord(new ChatRecord
            {
                Id = ChatLibrary.NewMessageId(),
                Scenario = scope.ScenarioId,
                Tag = clearTag,
                After = clearAfterId,
                Cleared = true,
                Generation = clearGenId,
                OneTurn = OneTurn
            });
            return;
        }

        var cleaned = Text.Trim();

        if (cleaned.Length == 0)
        {
            if (IgnoreEmpty)
            {
                context.Log("Skipped: record text is empty.");
                return;
            }

            throw new UINodeFailureException("The record text is empty.");
        }

        var afterId = Slice?.LastMessageId
            ?? (scope.Chat.Messages.Count > 0 ? scope.Chat.Messages[^1].Id : null)
            ?? throw new UINodeFailureException("The chat has no messages to insert a record after.");

        if (!scope.CommitToChat)
        {
            context.Log($"Preview: would insert after '{afterId}' ({cleaned.Length} chars{(OneTurn ? ", one turn" : string.Empty)}).");
            return;
        }

        (var generationId, var thought) = scope.ResolveSourceGeneration(context.NodeId);
        scope.StageRecord(new ChatRecord
        {
            Id = ChatLibrary.NewMessageId(),
            Scenario = scope.ScenarioId,
            Tag = string.IsNullOrWhiteSpace(Tag) ? null : Tag.Trim(),
            After = afterId,
            Role = Role,
            Text = cleaned,
            Template = string.IsNullOrWhiteSpace(Template) ? null : Template.Trim(),
            Thought = thought,
            Generation = generationId,
            OneTurn = OneTurn
        });
    }
}

/// <summary>Writes or continues text in the chat composer's draft field.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Write draft", Description = "Writes or continues text in the chat composer's draft field.", Icon = AppIcons.Impersonate, Color = ScenarioCatalog.WriteColor, AlwaysRuns = true)]
internal sealed class WriteDraftNode : IGraphNode
{
    public const string NodeKey = "chat.draft";

    [GraphInput(Title = "Text", PinOnly = true)]
    public string Text { get; set; } = string.Empty;

    [GraphInput(Title = "When", PinOnly = true, Description = "Writes the draft only when true; unwired, always runs.")]
    public bool When { get; set; } = true;

    [GraphInput(Title = "Mode")]
    public DraftWriteMode Mode { get; set; } = DraftWriteMode.Replace;

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);

        if (!scope.ShouldRunAction(context, When))
            return;

        (var generationId, _) = scope.ResolveSourceGeneration(context.NodeId);
        var modelPrependedDraft = generationId is not null && scope.HasDirectModelInput(context.NodeId);
        var combined = Mode == DraftWriteMode.Continue && !modelPrependedDraft && scope.InitialDraft.Length > 0
            ? JoinContinuedDraft(scope.InitialDraft, Text)
            : Text;
        var cleaned = combined.Trim();

        if (cleaned.Length == 0)
            throw new UINodeFailureException("The draft text is empty.");

        if (!scope.CommitToChat)
        {
            context.Log($"Preview: would write draft ({cleaned.Length} chars, {Mode}).");
            return;
        }

        var continued = Mode == DraftWriteMode.Continue && scope.InitialDraft.Length > 0;
        scope.StageDraft(cleaned, generationId, continued);
    }

    private static string JoinContinuedDraft(string initial, string continuation)
    {
        if (continuation.Length == 0)
            return initial;

        return char.IsWhiteSpace(initial[^1]) || char.IsWhiteSpace(continuation[0]) || continuation[0] is '.' or ',' or '!' or '?' or ';' or ':'
            ? initial + continuation
            : $"{initial} {continuation}";
    }
}

/// <summary>Sets or clears the chat's timeline-bound stage picture or background at the current turn.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Set visual", Description = "Sets or clears the chat's stage picture or background at the current turn.", Icon = AppIcons.Stage, Color = ScenarioCatalog.WriteColor, AlwaysRuns = true)]
internal sealed class SetVisualNode : IGraphNode
{
    public const string NodeKey = "chat.visual";

    [GraphInput(Title = "When", PinOnly = true, Description = "Updates the visual only when true; unwired, always runs.")]
    public bool When { get; set; } = true;

    [GraphInput(Title = "Target")]
    public ChatVisualTarget Target { get; set; } = ChatVisualTarget.Stage;

    [GraphInput(Title = "Image", Image = true, Large = true, Placeholder = "happy or global.sunset", Description = "An image output or gallery key (<char>.<id>, global.<id>, or <id>).")]
    public string Image { get; set; } = string.Empty;

    [GraphInput(Title = "Clear", Description = "Clears the active visual for this target from this turn onward.")]
    public bool Clear { get; set; }

    [GraphInput(Title = "Slice", PinOnly = true, Description = "Optional slice whose last message anchors the visual; defaults to the chat's last message.")]
    public MessageSlice? Slice { get; set; }

    [GraphInput(Title = "Ignore missing", Description = "Skips silently instead of failing when the image key is blank or not found.")]
    public bool IgnoreMissing { get; set; } = true;

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);

        if (!scope.ShouldRunAction(context, When))
            return;

        var afterId = Slice?.LastMessageId ?? (scope.Chat.Messages.Count > 0 ? scope.Chat.Messages[^1].Id : null);

        if (Clear)
        {
            if (!scope.CommitToChat)
            {
                context.Log($"Preview: would clear {Target}.");
                return;
            }

            (var clearGenId, _) = scope.ResolveSourceGeneration(context.NodeId);
            scope.StageVisual(new ChatVisual
            {
                Id = ChatLibrary.NewMessageId(),
                Scenario = scope.ScenarioId,
                Target = Target,
                After = afterId,
                Image = null,
                Generation = clearGenId
            });
            return;
        }

        PictureContent? pictures = context.Services?.GetService(typeof(PictureContent)) as PictureContent;
        (string Key, bool IsPreview)? resolved = pictures is not null
            ? pictures.TryResolveVisualKey(Image, scope.GalleryOwnerId, scope.Character?.ImageTags, scope.Settings.ImageTags)
            : GalleryPictures.Resolve(scope.Data, Image, scope.GalleryOwnerId, scope.Character?.ImageTags, scope.Settings.ImageTags) is (var fallbackKey, _) ? (fallbackKey, false) : null;

        if (resolved is not (var resolvedKey, var isPreview))
        {
            if (IgnoreMissing)
            {
                context.Log($"Skipped: visual '{Image.Trim()}' was not found.");
                return;
            }

            throw new UINodeFailureException(string.IsNullOrWhiteSpace(Image) ? $"No image was provided for {Target}." : $"The gallery image '{Image.Trim()}' was not found.");
        }

        if (!scope.CommitToChat || isPreview)
        {
            context.Log($"Preview: would set {Target} to '{resolvedKey}'.");
            return;
        }

        (var generationId, _) = scope.ResolveSourceGeneration(context.NodeId);
        scope.StageVisual(new ChatVisual
        {
            Id = ChatLibrary.NewMessageId(),
            Scenario = scope.ScenarioId,
            Target = Target,
            After = afterId,
            Image = resolvedKey,
            Generation = generationId
        });
    }
}
