using System;
using System.Collections.Generic;
using System.Globalization;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Prompts;

namespace NE.ChatAI.Controllers;

/// <summary>A character, a persona or a world in the chats panel: its picture, its name and its tags as badges.</summary>
internal sealed partial class CardRow : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public required string Id { get; init; }

    /// <summary>A name and tags are the reader's own, never keys.</summary>
    public bool IsContent => true;

    [RecursiveMember]
    public partial string Name { get; set; } = string.Empty;

    /// <summary>The card's picture; with none, the row shows the person's glyph.</summary>
    [RecursiveMember]
    public partial string? Avatar { get; set; }

    [RecursiveMember(false)]
    public RecursiveCollection<TagBadge> Tags { get; } = [];

    /// <summary>Shown on the character, persona or world active in the open chat.</summary>
    [RecursiveMember]
    public partial UIVisibility ActiveVisibility { get; set; } = UIVisibility.Collapsed;
}

/// <summary>A chat in the chats panel: its title, single-line preview and active badge.</summary>
internal sealed partial class ChatRow : RecursiveObservable, IBindableItem
{
    [RecursiveMember(false)]
    public required string Id { get; init; }

    [RecursiveMember]
    public partial UIPhrase? Title { get; set; }

    [RecursiveMember]
    public partial UIPhrase? Description { get; set; }

    [RecursiveMember]
    public partial UIVisibility DescriptionVisibility { get; set; } = UIVisibility.Collapsed;

    /// <summary>Shown on the chat currently open on the page.</summary>
    [RecursiveMember]
    public partial UIVisibility ActiveVisibility { get; set; } = UIVisibility.Collapsed;
}

internal abstract partial class CardFoldItem : RecursiveObservable, IBindableItem
{
    private const int MaxPreviewLength = 80;

    /// <summary>The row's own key while the dialog is open; entries are kept as a list, not by id.</summary>
    [RecursiveMember(false)]
    public string Id { get; } = Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture);

    [RecursiveMember]
    public partial string Text { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIPhrase Header { get; set; } = new("chatai.card.untitled");

    [RecursiveMember]
    public partial bool Expanded { get; set; }

    public virtual void RefreshHeader()
        => Header = FirstLineHeader(Text);

    protected static UIPhrase FirstLineHeader(string text)
    {
        foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> trimmed = line.Trim();

            if (!trimmed.IsEmpty)
                return UIPhrase.Text(trimmed.Length <= MaxPreviewLength ? trimmed.ToString() : $"{trimmed[..MaxPreviewLength].TrimEnd()}…");
        }

        return new UIPhrase("chatai.card.untitled");
    }
}

/// <summary>One of a character's first messages: the variant a new chat opens with.</summary>
internal sealed partial class GreetingItem : CardFoldItem
{
    public override void RefreshHeader()
    {
        IReadOnlyList<ChatDraftSegment> segments = ChatComposer.Parse(Text, MessageRole.Character);

        Header = segments.Count > 0 ? FirstLineHeader(segments[0].Text) : FirstLineHeader(Text);
    }
}

/// <summary>One article of a world in its editor dialog: its title, its words, any triggers that wake it, where they go and whether they go.</summary>
internal sealed partial class ArticleItem : CardFoldItem
{
    [RecursiveMember]
    public partial string Title { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Triggers { get; set; } = string.Empty;

    /// <summary>A <see cref="LorePosition"/>'s name.</summary>
    [RecursiveMember]
    public partial string Position { get; set; } = nameof(LorePosition.AfterStory);

    [RecursiveMember]
    public partial bool Enabled { get; set; } = true;

    [RecursiveMember]
    public partial UIPhrase? Summary { get; set; }

    [RecursiveMember]
    public partial string SearchText { get; set; } = string.Empty;

    public override void RefreshHeader()
    {
        Header = !string.IsNullOrWhiteSpace(Title) ? UIPhrase.Text(Title.Trim()) : FirstLineHeader(Text);
        Summary = BuildSummary();
        SearchText = $"{Title}\n{Triggers}\n{Text}";
    }

    private UIPhrase BuildSummary()
    {
        var triggers = Triggers.Trim();
        UIPhrase state = !Enabled
            ? new UIPhrase("chatai.stats.off")
            : triggers.Length == 0
                ? new UIPhrase("chatai.world.article.triggers.placeholder")
                : UIPhrase.Text(triggers);
        UIPhrase position = new(Position switch
        {
            nameof(LorePosition.BeforeStory) => "chatai.world.position.before",
            nameof(LorePosition.InHistory) => "chatai.world.position.history",
            _ => "chatai.world.position.after"
        });
        var tokens = ApproximateTokenCounter.Estimate(Text.TrimEnd('\r', '\n'));

        return UIPhrase.Of("chatai.world.article.summary", ("state", state), ("position", position), ("tokens", tokens));
    }
}

/// <summary>One inline <c>{{value}}</c> parameter field rendered under a selected blueprint option.</summary>
internal sealed partial class ProfileParamItem : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public required string Id { get; init; }

    public bool IsContent => true;

    [RecursiveMember]
    public partial string Title { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Placeholder { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Value { get; set; } = string.Empty;
}

/// <summary>One reactive category row rendered inside a profile editor or chat-start assembly dialog.</summary>
internal sealed partial class ProfileFieldItem : RecursiveObservable, IBindableItem, IContentItem
{
    public const string SectionVariant = "section";
    public const string ValueVariant = "value";
    public const string SingleVariant = "single";
    public const string SingleExtraVariant = "single-extra";
    public const string MultiVariant = "multi";
    public const string MultiExtraVariant = "multi-extra";

    public static readonly UIResponsive<UIGridPlacement> Span24 = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 1, 24, 1));
    public static readonly UIResponsive<UIGridPlacement> Span12 = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 1, 24, 1), md: new UIGridPlacement(1, 1, 12, 1));
    public static readonly UIResponsive<UIGridPlacement> Span8 = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 1, 24, 1), md: new UIGridPlacement(1, 1, 8, 1));
    public static readonly UIResponsive<UIGridPlacement> Span6 = UIResponsive<UIGridPlacement>.Create(new UIGridPlacement(1, 1, 24, 1), md: new UIGridPlacement(1, 1, 6, 1));

    [RecursiveMember(false)]
    public required string Id { get; init; }

    public bool IsContent => true;

    [RecursiveMember(false)]
    public bool IsSection { get; set; }

    [RecursiveMember(false)]
    public BlueprintCategoryKind Kind { get; set; }

    [RecursiveMember]
    public partial string TemplateKind { get; set; } = SingleVariant;

    [RecursiveMember]
    public partial UIResponsive<UIGridPlacement> Placement { get; set; } = Span24;

    [RecursiveMember]
    public partial string SectionTitle { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Title { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string Placeholder { get; set; } = string.Empty;

    [RecursiveMember]
    public partial string TextValue { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIVisibility RandomVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial string SelectedOption { get; set; } = string.Empty;

    [RecursiveMember]
    public partial IReadOnlyList<string> SelectedOptions { get; set; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> Options { get; } = [];

    [RecursiveMember]
    public partial UIVisibility ParamsVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember(false)]
    public RecursiveCollection<ProfileParamItem> Params { get; } = [];

    [RecursiveMember]
    public partial UIVisibility CustomVisibility { get; set; } = UIVisibility.Collapsed;

    [RecursiveMember]
    public partial string CustomNote { get; set; } = string.Empty;
}
