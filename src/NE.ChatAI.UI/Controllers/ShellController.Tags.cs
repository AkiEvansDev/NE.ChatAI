using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

/// <summary>One tag row in the tag management dialog.</summary>
internal sealed partial class TagRow : RecursiveObservable, IBindableItem, IContentItem
{
    [RecursiveMember(false)]
    public required string Id { get; init; }

    public bool IsContent => true;

    [RecursiveMember]
    public partial string Name { get; set; } = string.Empty;

    [RecursiveMember]
    public partial UIThemeColor? Color { get; set; }

    [RecursiveMember]
    public partial string Count { get; set; } = "0";
}

/// <summary>Card tag selection and tag catalog dialog commands.</summary>
internal abstract partial class ShellController
{
    public const string TagsDialogKey = "chatai-card-tags";
    public const string DeleteTagDialogKey = "chatai-card-tag-delete";
    public const string TagsSearchId = "chatai-tags-search";
    public const string TagsTableId = "chatai-tags-table";

    private string? _deletingTag;

    [RecursiveMember]
    public partial IReadOnlyList<string> CardTags { get; set; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> CardTagOptions { get; } = [];

    [RecursiveMember(false)]
    public RecursiveCollection<TagRow> AllTags { get; } = [];

    [RecursiveMember]
    public partial UIPhrase? DeleteTagQuestion { get; set; }

    protected void PrepareNewProfileTags()
    {
        _editingCardScope = TagScope.Profile;
        _editingCardId = null;
        CardTags = [];

        IEnumerable<string> carried = KnownCharacters
            .SelectMany(static stored => stored.Document.Tags.Distinct(StringComparer.OrdinalIgnoreCase))
            .Concat(KnownProfiles.SelectMany(static stored => stored.Document.Tags.Distinct(StringComparer.OrdinalIgnoreCase)));
        IReadOnlyList<KnownTag> known = TagCatalog.Compose(_characterTagStyles, carried);
        RefreshCardTagOptions(known, _characterTagColors);
        SyncAllTags(known, _characterTagColors);
    }

    private Task ShowTagsAsync(CancellationToken cancellationToken)
        => RefreshTagsAsync(cancellationToken);

    private async Task RefreshTagsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<KnownTag> known = await TagCatalog.ListAsync(Data, _editingCardScope, cancellationToken).ConfigureAwait(false);
        Dictionary<string, UIThemeColor> colors = TagBadges.ColorsOf(known);

        RefreshCardTagOptions(known, colors);
        SyncAllTags(known, colors);
    }

    private void RefreshCardTagOptions(IReadOnlyList<KnownTag> known, Dictionary<string, UIThemeColor> colors)
    {
        HashSet<string> kept = [with(StringComparer.Ordinal)];

        for (var i = 0; i < known.Count; i++)
            _ = kept.Add(known[i].Name);

        for (var i = CardTagOptions.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(CardTagOptions[i].Id))
                _ = CardTagOptions.Remove(CardTagOptions[i].Id);
        }

        for (var i = 0; i < known.Count; i++)
        {
            var name = known[i].Name;

            if (CardTagOptions.TryGet(name, out OptionItem? existing))
            {
                existing.BadgeTitle = name;
                existing.BadgeColor = colors.TryGetValue(name, out UIThemeColor color) ? color : null;

                if (!string.Equals(CardTagOptions[i].Id, name, StringComparison.Ordinal))
                    _ = CardTagOptions.Move(name, i);
            }
            else
            {
                CardTagOptions.Insert(i, TagBadges.OptionOf(name, colors));
            }
        }
    }

    private void SyncAllTags(IReadOnlyList<KnownTag> known, Dictionary<string, UIThemeColor> colors)
    {
        HashSet<string> kept = [with(StringComparer.Ordinal)];

        for (var i = 0; i < known.Count; i++)
            _ = kept.Add(known[i].Name);

        for (var i = AllTags.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(AllTags[i].Id))
                _ = AllTags.Remove(AllTags[i].Id);
        }

        for (var i = 0; i < known.Count; i++)
        {
            var name = known[i].Name;
            var count = known[i].Count.ToString(CultureInfo.InvariantCulture);
            UIThemeColor? badgeColor = colors.TryGetValue(name, out UIThemeColor color) ? color : null;

            if (AllTags.TryGet(name, out TagRow? existing))
            {
                existing.Name = name;
                existing.Color = badgeColor;
                existing.Count = count;

                if (!string.Equals(AllTags[i].Id, name, StringComparison.Ordinal))
                    _ = AllTags.Move(name, i);
            }
            else
            {
                AllTags.Insert(i, new TagRow { Id = name, Name = name, Color = badgeColor, Count = count });
            }
        }
    }

    [UICommand]
    public async Task SaveTagsAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (await WriteCardTagsAsync(cancellationToken).ConfigureAwait(false))
            await RefreshTagsAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> WriteCardTagsAsync(CancellationToken cancellationToken)
    {
        CardTags = [.. CardTags.Distinct(StringComparer.OrdinalIgnoreCase)];

        if (_editingCardId is not string cardId || !Slug.IsValidId(cardId))
            return false;

        var panelVersionBefore = Data.PanelVersion;

        switch (_editingCardScope)
        {
            case TagScope.Persona:
                if (await Data.Personas.ReadAsync(cardId, cancellationToken).ConfigureAwait(false) is Persona persona)
                {
                    Persona updated = persona with { Tags = CardTags };
                    await Data.Personas.WriteAsync(cardId, updated, cancellationToken).ConfigureAwait(false);
                    PatchKnownPersona(cardId, updated, patchTags: true);
                    AdvanceLoadedPanelVersion(panelVersionBefore);
                    return true;
                }

                return false;

            case TagScope.World:
                if (await Data.Worlds.ReadAsync(cardId, cancellationToken).ConfigureAwait(false) is World world)
                {
                    World updated = world with { Tags = CardTags };
                    await Data.Worlds.WriteAsync(cardId, updated, cancellationToken).ConfigureAwait(false);
                    PatchKnownWorld(cardId, updated, patchTags: true);
                    AdvanceLoadedPanelVersion(panelVersionBefore);
                    return true;
                }

                return false;

            case TagScope.Profile:
                if (await Data.Profiles.ReadAsync(cardId, cancellationToken).ConfigureAwait(false) is CharacterProfile profile)
                {
                    CharacterProfile updated = profile with { Tags = CardTags };
                    await Data.Profiles.WriteAsync(cardId, updated, cancellationToken).ConfigureAwait(false);
                    PatchKnownProfile(cardId, updated, patchTags: true);
                    AdvanceLoadedPanelVersion(panelVersionBefore);
                    return true;
                }

                return false;

            case TagScope.Character:
            default:
                if (await Data.Characters.ReadAsync(cardId, cancellationToken).ConfigureAwait(false) is Character character)
                {
                    Character updated = character with { Tags = CardTags };
                    await Data.Characters.WriteAsync(cardId, updated, cancellationToken).ConfigureAwait(false);
                    PatchKnownCharacter(cardId, updated, patchTags: true);
                    AdvanceLoadedPanelVersion(panelVersionBefore);
                    return true;
                }

                return false;
        }
    }

    [UICommand]
    public async Task AddTagAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        IReadOnlyList<KnownTag> existing = await TagCatalog.ListAsync(Data, _editingCardScope, cancellationToken).ConfigureAwait(false);
        var name = NextDefaultTagName(existing);

        if (!await TagCatalog.AddAsync(Data, _editingCardScope, name, cancellationToken).ConfigureAwait(false))
            return;

        await RefreshTagsAsync(cancellationToken).ConfigureAwait(false);
        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string NextDefaultTagName(IReadOnlyList<KnownTag> existing)
    {
        const string BaseName = "Tag";
        HashSet<string> used = [with(StringComparer.OrdinalIgnoreCase), .. existing.Select(static tag => tag.Name)];

        if (!used.Contains(BaseName))
            return BaseName;

        for (var index = 2; ; index++)
        {
            var candidate = $"{BaseName} {index.ToString(CultureInfo.InvariantCulture)}";

            if (!used.Contains(candidate))
                return candidate;
        }
    }

    [UICommand]
    public async Task MoveTagAsync(string tag, int index, CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (!await TagCatalog.MoveAsync(Data, _editingCardScope, tag, index, cancellationToken).ConfigureAwait(false))
            return;

        await RefreshTagsAsync(cancellationToken).ConfigureAwait(false);
        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task RenameTagAsync(string tag, CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (!AllTags.TryGet(tag, out TagRow? row))
            return;

        if (await TagCatalog.RenameAsync(Data, _editingCardScope, row.Id, row.Name, cancellationToken).ConfigureAwait(false))
            await ShowRetaggedAsync(row.Id, row.Name.Trim(), cancellationToken).ConfigureAwait(false);
        else
            row.Name = row.Id;
    }

    private async Task ShowRetaggedAsync(string from, string? to, CancellationToken cancellationToken)
    {
        if (_editingCardId is string cardId && Slug.IsValidId(cardId))
        {
            Card? card = _editingCardScope switch
            {
                TagScope.Persona => await Data.Personas.ReadAsync(cardId, cancellationToken).ConfigureAwait(false),
                TagScope.World => await Data.Worlds.ReadAsync(cardId, cancellationToken).ConfigureAwait(false),
                TagScope.Profile => await Data.Profiles.ReadAsync(cardId, cancellationToken).ConfigureAwait(false),
                _ => await Data.Characters.ReadAsync(cardId, cancellationToken).ConfigureAwait(false)
            };

            if (card is not null)
                CardTags = card.Tags;
        }
        else
        {
            CardTags =
            [
                .. CardTags
                    .Select(tag => StringComparer.OrdinalIgnoreCase.Equals(tag, from) ? to : tag)
                    .OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
            ];
        }

        await ShowTagsAsync(cancellationToken).ConfigureAwait(false);
        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public async Task SaveTagColorAsync(string tag, CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (!AllTags.TryGet(tag, out TagRow? row))
            return;

        var hasColor = TagBadges.HasColor(row.Color);
        var canonical = hasColor ? row.Color!.Value.ToCanonical() : null;

        if (!hasColor && row.Color is not null)
            row.Color = null;

        await TagCatalog.SetColorAsync(Data, _editingCardScope, row.Id, canonical, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<KnownTag> known = await TagCatalog.ListAsync(Data, _editingCardScope, cancellationToken).ConfigureAwait(false);
        RefreshCardTagOptions(known, TagBadges.ColorsOf(known));
        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
    }

    [UICommand]
    public UICommandResult AskDeleteTag(string tag)
    {
        _deletingTag = tag;
        var questionKey = _editingCardScope switch
        {
            TagScope.Persona => "chatai.tags.delete.persona.question",
            TagScope.World => "chatai.tags.delete.world.question",
            _ => "chatai.tags.delete.question"
        };
        DeleteTagQuestion = UIPhrase.Of(questionKey, ("name", tag));

        return UICommandResult.Ok([new OpenDialogEffect(DeleteTagDialogKey)]);
    }

    [UICommand]
    public async Task<UICommandResult> DeleteTagAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_deletingTag is string tag)
        {
            _deletingTag = null;
            await TagCatalog.DeleteAsync(Data, _editingCardScope, tag, cancellationToken).ConfigureAwait(false);
            await ShowRetaggedAsync(tag, null, cancellationToken).ConfigureAwait(false);
        }

        return UICommandResult.Ok([new CloseDialogEffect(DeleteTagDialogKey)]);
    }
}
