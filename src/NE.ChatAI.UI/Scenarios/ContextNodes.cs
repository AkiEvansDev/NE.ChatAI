using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Hosting;
using NE.ChatAI.Prompts;

namespace NE.ChatAI.Scenarios;

/// <summary>Reads the system prompt of the chat's active connection.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Prompt", Description = "The system prompt of the chat's connection.", Icon = UIGlyphs.TextFields, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class PromptNode : IGraphNode
{
    public const string NodeKey = "chat.prompt";

    [GraphOutput(Title = "Prompt")]
    public string Prompt { get; set; } = string.Empty;

    public void Execute(UINodeRunContext context)
        => Prompt = ScenarioRunScope.From(context).ActiveProfile?.SystemPrompt.Content ?? string.Empty;
}

/// <summary>Reads the chat's persona: its structured card, name, text, and tags.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Persona", Description = "The chat's persona: its name, description, and tags.", Icon = AppIcons.Persona, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class PersonaNode : IGraphNode
{
    public const string NodeKey = "chat.persona";

    [GraphOutput(Title = "Persona")]
    public PersonaCard? Persona { get; set; }

    [GraphOutput(Title = "Name")]
    public string Name { get; set; } = string.Empty;

    [GraphOutput(Title = "Text")]
    public string Text { get; set; } = string.Empty;

    [GraphOutput(Title = "Tags")]
    public string[] Tags { get; set; } = [];

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        Name = scope.UserName;
        Text = scope.Persona?.Description ?? string.Empty;
        Tags = scope.Persona is { Tags.Count: > 0 } persona ? [.. persona.Tags] : [];
        Persona = scope.Persona is null ? null : new PersonaCard(scope.Persona, scope.UserName);
    }
}

/// <summary>Reads the chat's character: its card, name, author's note, and tags.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Character", Description = "The chat's character: its name, card, author's note, and tags.", Icon = AppIcons.Chats, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class CharacterNode : IGraphNode
{
    public const string NodeKey = "chat.character";

    [GraphOutput(Title = "Character")]
    public CharacterCard? Character { get; set; }

    [GraphOutput(Title = "Name")]
    public string Name { get; set; } = string.Empty;

    [GraphOutput(Title = "Card")]
    public string Card { get; set; } = string.Empty;

    [GraphOutput(Title = "Author's note")]
    public string AuthorsNote { get; set; } = string.Empty;

    [GraphOutput(Title = "Tags")]
    public string[] Tags { get; set; } = [];

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        CharacterCard? card = scope.Character is null ? null : new CharacterCard(scope.Character, scope.CharacterName);
        Character = card;
        Name = scope.CharacterName;
        Card = card?.CardText ?? string.Empty;
        AuthorsNote = scope.Character?.AuthorsNote ?? string.Empty;
        Tags = scope.Character is { Tags.Count: > 0 } character ? [.. character.Tags] : [];
    }
}

/// <summary>Reads the chat's active blueprint profile or snapshot and resolves any category or section macro key.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Profile", Description = "The chat's active blueprint profile: its sheet, tags, and category/section values.", Icon = AppIcons.Profile, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class ProfileNode : IGraphNode
{
    public const string NodeKey = "chat.profile";

    [GraphInput(Title = "Key", MaxLength = 80, Placeholder = "outfit or exposure", Description = "Blueprint category or sub-block macro key to read.")]
    public string Key { get; set; } = string.Empty;

    [GraphInput(Title = "Fallback", MaxLength = 120, Description = "Handed out as Value when Key is absent or empty.")]
    public string Fallback { get; set; } = string.Empty;

    [GraphOutput(Title = "Active")]
    public bool Active { get; set; }

    [GraphOutput(Title = "Name")]
    public string Name { get; set; } = string.Empty;

    [GraphOutput(Title = "Card")]
    public string Card { get; set; } = string.Empty;

    [GraphOutput(Title = "Text")]
    public string Text { get; set; } = string.Empty;

    [GraphOutput(Title = "Tags")]
    public string[] Tags { get; set; } = [];

    [GraphOutput(Title = "Value")]
    public string Value { get; set; } = string.Empty;

    [GraphOutput(Title = "Found")]
    public bool Found { get; set; }

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        Active = scope.HasProfile;
        Name = scope.HasProfile ? (scope.ProfileName.Length > 0 ? scope.ProfileName : scope.CharacterName) : string.Empty;
        Card = scope.RawCardName.Length > 0 ? scope.RawCardName : scope.Character?.Name ?? scope.CharacterName;
        Text = scope.TryLookupBlueprintMacro(BlueprintEngine.BlueprintMacro, out var sheet) ? sheet : string.Empty;
        Tags = scope.ProfileTags.Count > 0 ? [.. scope.ProfileTags] : [];

        var wanted = Key.Trim();

        if (wanted.Length > 0 && scope.TryLookupBlueprintMacro(wanted, out var resolved) && !string.IsNullOrWhiteSpace(resolved))
        {
            Found = true;
            Value = resolved;
        }
        else
        {
            Found = false;
            Value = Fallback;
        }
    }
}

/// <summary>Reads the world the chat is played in: its overview, enabled articles, and tags.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "World", Description = "The chat's world: its overview, enabled articles, and tags.", Icon = UIGlyphs.Folder, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class WorldNode : IGraphNode
{
    public const string NodeKey = "chat.world";

    [GraphOutput(Title = "World")]
    public WorldLore? World { get; set; }

    [GraphOutput(Title = "Overview")]
    public string Overview { get; set; } = string.Empty;

    [GraphOutput(Title = "Articles")]
    public string[] Articles { get; set; } = [];

    [GraphOutput(Title = "Tags")]
    public string[] Tags { get; set; } = [];

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);

        if (scope.World is not World world)
        {
            World = null;
            Overview = string.Empty;
            Articles = [];
            Tags = [];
            return;
        }

        IReadOnlyList<PromptMessage> history = ChatRecords.ProjectHistory(scope.Chat.Messages, scope.Chat.Records);
        IReadOnlyList<WorldArticle> articles = WorldInfo.ArticlesOf(world, history, scope.PendingOutgoingDraft, scope.CharacterName, scope.UserName, scope.BlueprintMacros);
        var skipOverview = !string.IsNullOrWhiteSpace(world.Description) ? 1 : 0;
        var enabledTexts = new string[Math.Max(0, articles.Count - skipOverview)];

        for (var i = skipOverview; i < articles.Count; i++)
            enabledTexts[i - skipOverview] = articles[i].Text;

        World = new WorldLore(world, articles);
        Overview = world.Description;
        Articles = enabledTexts;
        Tags = world.Tags.Count > 0 ? [.. world.Tags] : [];
    }
}

/// <summary>Takes a slice of the chat's history as the prompt sees it, or raw without records.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Messages", Description = "A slice of the chat's history, carrying its message ids.", Icon = AppIcons.Messages, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class MessagesNode : IGraphNode
{
    public const string NodeKey = "chat.messages";

    [GraphInput(Title = "Skip start", Min = 0)]
    public int SkipStart { get; set; }

    [GraphInput(Title = "Skip end", Min = 0)]
    public int SkipEnd { get; set; }

    [GraphInput(Title = "Last", Min = 0, Description = "How many from the end; 0 for all.")]
    public int Last { get; set; }

    [GraphInput(Title = "Raw", Description = "Reads the messages as they are, ignoring records.")]
    public bool Raw { get; set; }

    [GraphOutput(Title = "Slice")]
    public MessageSlice Slice { get; set; } = MessageSlice.Empty;

    [GraphOutput(Title = "Text")]
    public string Text { get; set; } = string.Empty;

    [GraphOutput(Title = "Count")]
    public int Count { get; set; }

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        (IReadOnlySet<string>? overwrittenTags, var beforeAnchorId) = scope.ResolveOverwrittenReplacements();
        ChatHistorySlice sliced = ChatRecords.Slice(scope.Chat.Messages, scope.Chat.Records, SkipStart, SkipEnd, Last, Raw, overwrittenTags, beforeAnchorId);
        MessageSlice result = MessageSlice.From(sliced, scope.CharacterName, scope.UserName, scope.BlueprintMacros);
        scope.RememberSlice(context.NodeId, result);
        Slice = result;
        Text = result.Text;
        Count = result.Messages.Count;
    }
}

/// <summary>Reads the chat's latest active record carrying a given tag.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Record", Description = "The chat's record of a tag: its text, whether found, and whether stale.", Icon = AppIcons.Tags, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class RecordNode : IGraphNode
{
    public const string NodeKey = "chat.record";

    [GraphInput(Title = "Tag", MaxLength = 80)]
    public string Tag { get; set; } = string.Empty;

    [GraphInput(Title = "Fallback", MaxLength = 120, Description = "Handed out as Text when no record of this tag exists yet.")]
    public string Fallback { get; set; } = string.Empty;

    [GraphOutput(Title = "Text")]
    public string Text { get; set; } = string.Empty;

    [GraphOutput(Title = "Found")]
    public bool Found { get; set; }

    [GraphOutput(Title = "Stale")]
    public bool Stale { get; set; }

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        var beforeAnchorId = scope.ResolveOverwrittenAnchor(Tag);
        ChatRecord? record = ChatRecords.FindByTag(scope.Chat.Messages, scope.Chat.Records, Tag, beforeAnchorId);
        Found = record is { Stale: false };
        Stale = record?.Stale ?? false;
        Text = record is { Stale: false } ? record.Text : Fallback;
    }
}

/// <summary>Reads the composer's current draft text, falling back to preview text during a canvas run with an empty composer.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Draft", Description = "The composer's current draft text.", Icon = AppIcons.AuthorNotes, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class ReadDraftNode : IGraphNode
{
    public const string NodeKey = "chat.draft-input";

    [GraphInput(Title = "Preview text", MaxLines = 3, Description = "Used during a canvas preview when the composer draft is empty.")]
    public string PreviewText { get; set; } = string.Empty;

    [GraphOutput(Title = "Text")]
    public string Text { get; set; } = string.Empty;

    [GraphOutput(Title = "Has text")]
    public bool HasText { get; set; }

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        var text = !scope.CommitToChat && scope.InitialDraft.Length == 0 ? PreviewText : scope.InitialDraft;
        Text = text;
        HasText = !string.IsNullOrWhiteSpace(text);
    }
}

/// <summary>Reads the active timeline visual (<see cref="ChatVisualTarget.Stage"/> or <see cref="ChatVisualTarget.Background"/>) at the current turn.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Visual", Description = "Reads the active stage picture or timeline background at the current turn.", Icon = AppIcons.Stage, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class VisualNode : IGraphNode
{
    public const string NodeKey = "chat.visual-state";

    [GraphInput(Title = "Target")]
    public ChatVisualTarget Target { get; set; } = ChatVisualTarget.Stage;

    [GraphOutput(Title = "Active")]
    public bool Active { get; set; }

    [GraphOutput(Title = "Key")]
    public string Key { get; set; } = string.Empty;

    [GraphOutput(Title = "Image", Image = true)]
    public string Image { get; set; } = string.Empty;

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        var key = ChatVisuals.ResolveActive(scope.Chat.Messages, scope.Chat.Visuals, Target);

        if (string.IsNullOrWhiteSpace(key))
        {
            Active = false;
            Key = string.Empty;
            Image = string.Empty;
            return;
        }

        PictureContent? pictures = context.Services?.GetService(typeof(PictureContent)) as PictureContent;
        Active = true;
        Key = key;
        Image = pictures?.VisualAddressOf(key, scope.GalleryOwnerId, scope.Character?.ImageTags, scope.Settings.ImageTags) ?? key;
    }
}

/// <summary>Lists gallery image keys available to the chat and resolves a key to its served image address.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Gallery", Description = "Lists available gallery keys and resolves a key to an image.", Icon = AppIcons.Gallery, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class GalleryNode : IGraphNode
{
    public const string NodeKey = "chat.gallery";

    [GraphInput(Title = "Key", MaxLength = 120, Placeholder = "happy or global.sunset", Description = "Gallery key to resolve; bare slugs check the character's gallery before global.")]
    public string Key { get; set; } = string.Empty;

    [GraphInput(Title = "Character gallery", Description = "Includes the open chat's character gallery in the available keys.")]
    public bool IncludeCharacter { get; set; } = true;

    [GraphInput(Title = "Global gallery", Description = "Includes the global gallery in the available keys.")]
    public bool IncludeGlobal { get; set; } = true;

    [GraphOutput(Title = "Image", Image = true)]
    public string Image { get; set; } = string.Empty;

    [GraphOutput(Title = "Resolved key")]
    public string ResolvedKey { get; set; } = string.Empty;

    [GraphOutput(Title = "Found")]
    public bool Found { get; set; }

    [GraphOutput(Title = "Keys")]
    public string[] Keys { get; set; } = [];

    [GraphOutput(Title = "Available", Description = "Available keys formatted one per line for prompt instructions.")]
    public string Available { get; set; } = string.Empty;

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        var ownerScopeId = scope.GalleryOwnerId;
        List<string> keys = [];

        if (IncludeCharacter)
        {
            IReadOnlyList<GalleryImage> ownerImages = scope.Chat.Character is string charId
                ? GalleryPictures.ListCharacter(scope.Data, charId, scope.Character?.ImageTags)
                : scope.BlueprintId is string bpId
                    ? GalleryPictures.ListBlueprint(scope.Data, bpId, scope.Character?.ImageTags)
                    : [];

            for (var i = 0; i < ownerImages.Count; i++)
                keys.Add(ownerImages[i].CopyKey);
        }

        if (IncludeGlobal)
        {
            IReadOnlyList<GalleryImage> globalImages = GalleryPictures.ListGlobal(scope.Data, scope.Settings.ImageTags);

            for (var i = 0; i < globalImages.Count; i++)
                keys.Add(globalImages[i].CopyKey);
        }

        Keys = [.. keys];
        Available = string.Join('\n', keys);

        if (string.IsNullOrWhiteSpace(Key))
        {
            ClearResolved();
            return;
        }

        (string Key, string Path)? resolved = GalleryPictures.Resolve(
            scope.Data,
            Key,
            IncludeCharacter ? ownerScopeId : null,
            IncludeCharacter ? scope.Character?.ImageTags : null,
            IncludeGlobal ? scope.Settings.ImageTags : null
        );

        if (resolved is not (var resolvedKey, _) || !IsScopeEnabled(resolvedKey))
        {
            ClearResolved();
            return;
        }

        PictureContent? pictures = context.Services?.GetService(typeof(PictureContent)) as PictureContent;
        Image = pictures?.VisualAddressOf(resolvedKey, ownerScopeId, scope.Character?.ImageTags, scope.Settings.ImageTags) ?? resolvedKey;
        ResolvedKey = resolvedKey;
        Found = true;
    }

    private void ClearResolved()
    {
        Image = string.Empty;
        ResolvedKey = string.Empty;
        Found = false;
    }

    private bool IsScopeEnabled(string resolvedKey)
    {
        if (resolvedKey.StartsWith(GalleryPictures.ChatPrefix, StringComparison.Ordinal))
            return true;

        return resolvedKey.StartsWith(GalleryPictures.GlobalScope + ".", StringComparison.Ordinal)
            ? IncludeGlobal
            : IncludeCharacter;
    }
}

/// <summary>Reads high-level timeline metadata, execution trigger, and chat/global author's notes.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Chat state", Description = "Reads turn and message counts, latest speaker role, active trigger, and author's notes.", Icon = AppIcons.Info, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class ChatStateNode : IGraphNode
{
    public const string NodeKey = "chat.state";

    [GraphOutput(Title = "Turns", Description = "Player-submitted turns on the active branch (including an outgoing BeforeSend turn).")]
    public int Turns { get; set; }

    [GraphOutput(Title = "Messages", Description = "Total messages on the active timeline branch.")]
    public int Messages { get; set; }

    [GraphOutput(Title = "Last role", Description = "Role of the latest message (User, Character, System), or empty when none.")]
    public string LastRole { get; set; } = string.Empty;

    [GraphOutput(Title = "Trigger", Description = "Trigger executing this scenario (Manual, BeforeSend, BeforeReply, AfterReply).")]
    public string Trigger { get; set; } = string.Empty;

    [GraphOutput(Title = "Chat note", Description = "The open chat's own author's note.")]
    public string ChatNote { get; set; } = string.Empty;

    [GraphOutput(Title = "Global note", Description = "The application's global author's note from Generation settings.")]
    public string GlobalNote { get; set; } = string.Empty;

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        var pendingOutgoingTurn = scope.PendingOutgoingDraft is not null && (scope.Chat.Messages.Count == 0 || scope.Chat.Messages[^1].Role != MessageRole.User) ? 1 : 0;
        Turns = ChatRecords.CountUserTurns(scope.Chat.Messages) + pendingOutgoingTurn;
        Messages = scope.Chat.Messages.Count;
        LastRole = scope.Chat.Messages.Count > 0
            ? (scope.Chat.Messages[^1].Current.Role ?? scope.Chat.Messages[^1].Role).ToString()
            : string.Empty;
        Trigger = scope.Trigger.Kind.ToString();
        ChatNote = scope.Chat.AuthorsNote ?? string.Empty;
        GlobalNote = scope.Settings.AuthorsNote ?? string.Empty;
    }
}

/// <summary>Measures the chat's assembled prompt fill against the active context length and tests threshold crossing.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Context", Description = "Measures prompt token fill against the context length and detects threshold crossings.", Icon = AppIcons.Context, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class ContextNode : IGraphNodeAsync
{
    public const string NodeKey = "chat.context";

    [GraphInput(Title = "Threshold", Min = 5, Max = 95, Step = 5, Unit = "%", Description = "Context fill percentage tested by Reached and Crossed.")]
    public int Threshold { get; set; } = 50;

    [GraphOutput(Title = "Crossed", Description = "True when this turn moved context fill from below Threshold to at or above it.")]
    public bool Crossed { get; set; }

    [GraphOutput(Title = "Reached", Description = "True whenever current context fill is at or above Threshold.")]
    public bool Reached { get; set; }

    [GraphOutput(Title = "Percent", Description = "Current prompt context fill from 0 to 100%.")]
    public double Percent { get; set; }

    [GraphOutput(Title = "Tokens", Description = "Current assembled chat prompt tokens.")]
    public int Tokens { get; set; }

    [GraphOutput(Title = "Context", Description = "Resolved maximum context length in tokens.")]
    public int ContextLength { get; set; }

    public async ValueTask ExecuteAsync(UINodeRunContext context, CancellationToken cancellationToken = default)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        (var currentTokens, var previousTokens, var contextLength) = await scope.MeasureContextAsync(cancellationToken).ConfigureAwait(false);
        var threshold = Math.Clamp(Threshold, 5, 95);
        var currentPercent = contextLength > 0 ? currentTokens * 100.0 / contextLength : 0.0;
        var previousPercent = contextLength > 0 ? previousTokens * 100.0 / contextLength : 0.0;

        Tokens = currentTokens;
        ContextLength = contextLength;
        Percent = Math.Round(currentPercent, 1);
        Reached = contextLength > 0 && currentPercent >= threshold;
        Crossed = contextLength > 0 && previousPercent < threshold && currentPercent >= threshold;
    }
}
