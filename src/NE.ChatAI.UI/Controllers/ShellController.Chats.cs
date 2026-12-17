using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Hosting;
using NE.ChatAI.Prompts;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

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

/// <summary>
/// The chats panel: the characters, the personas and the worlds — each with its active one first and the rest by name, narrowed by a
/// search over their names and by their tags, and a new one made beside the search; a character picked shows its chats and opens
/// the last one — or starts one, having none — with a new chat and its editor dialog at hand; a persona or world picked opens its
/// editor dialog.
/// </summary>
internal abstract partial class ShellController
{
    /// <summary>How much of a chat's last message its row shows; the rest is the chat's own to read.</summary>
    private const int PreviewLength = 80;

    /// <summary>The panel's three lists, the keys of the switch between them.</summary>
    public const string CharactersList = "characters";
    public const string PersonasList = "personas";
    public const string WorldsList = "worlds";
    public const string ProfilesList = "profiles";

    public const string DeleteCharacterDialogKey = "chatai-panel-delete-character";
    public const string DeletePersonaDialogKey = "chatai-panel-delete-persona";
    public const string DeleteWorldDialogKey = "chatai-panel-delete-world";
    public const string DeleteProfileDialogKey = "chatai-panel-delete-profile";
    public const string RenameChatDialogKey = "chatai-panel-rename-chat";
    public const string DeleteChatDialogKey = "chatai-panel-delete-chat";

    /// <summary>What the last read found, so the panel turns between a character and the list without reading the folder again.</summary>
    private IReadOnlyList<ChatSummary> _chats = [];
    private long _chatsVersion;
    private long _loadedPanelVersion;
    private Dictionary<string, UIThemeColor> _tagColors = [with(StringComparer.OrdinalIgnoreCase)];
    private IReadOnlyList<TagStyle> _tagStyles = [];

    /// <summary>The persona new chats are started as; none, and the reader is "User".</summary>
    protected string? DefaultPersonaId { get; private set; }

    /// <summary>The persona active in the open chat.</summary>
    protected string? ActivePersonaId { get; set; }

    /// <summary>The world active in the open chat.</summary>
    protected string? ActiveWorldId { get; set; }

    /// <summary>The blueprint profile active in the open chat.</summary>
    protected string? ActiveProfileId { get; set; }

    /// <summary>The blueprint constructor active in the open chat.</summary>
    protected string? ActiveBlueprintId { get; set; }

    /// <summary>Every character, as the last read of the chats found them.</summary>
    protected IReadOnlyList<StoredDocument<Character>> KnownCharacters { get; private set; } = [];

    /// <summary>Every persona, as the last read of the chats found them.</summary>
    protected IReadOnlyList<StoredDocument<Persona>> KnownPersonas { get; private set; } = [];

    /// <summary>Every world, as the last read of the chats found them.</summary>
    protected IReadOnlyList<StoredDocument<World>> KnownWorlds { get; private set; } = [];

    /// <summary>Every saved blueprint profile, as the last read of the chats found them.</summary>
    protected IReadOnlyList<StoredDocument<CharacterProfile>> KnownProfiles { get; private set; } = [];

    /// <summary>Every named blueprint constructor schema, as the last read of the chats found them.</summary>
    protected IReadOnlyList<StoredDocument<Blueprint>> KnownBlueprints { get; private set; } = [];

    /// <summary>The open chat's character, which the panel shows each time it opens.</summary>
    protected string? OpenCharacterId { get; set; }

    /// <summary>The character or profile whose chats the panel shows; none, and it shows the card lists.</summary>
    private string? _panelCharacterId;
    private string? _panelProfileId;
    private bool _panelShowingList;

    private string? _deletingCardId;
    private string? _deletingCardList;
    private string? _renamingChatId;
    private string? _deletingChatId;

    [RecursiveMember(false)]
    public RecursiveCollection<OptionItem> TagFilterOptions { get; } = [];

    [RecursiveMember]
    public partial IReadOnlyList<string> TagFilter { get; set; } = [];

    [RecursiveMember]
    public partial string ChatSearch { get; set; } = string.Empty;

    /// <summary>Which list the panel shows, the switch over it writing it.</summary>
    [RecursiveMember]
    public partial string PanelList { get; set; } = CharactersList;

    [RecursiveMember]
    public partial UIPhrase? DeleteCardQuestion { get; set; }

    [RecursiveMember]
    public partial string RenameChatTitle { get; set; } = string.Empty;

    [RecursiveMember(false)]
    public RecursiveCollection<CardRow> CharacterRows { get; } = [];

    /// <summary>What the list says while it shows no one: that there is no one yet, or that no one matches.</summary>
    [RecursiveMember]
    public partial UIPhrase CharactersEmpty { get; set; } = new("chatai.chats.no-characters");

    [RecursiveMember(false)]
    public RecursiveCollection<CardRow> PersonaRows { get; } = [];

    [RecursiveMember]
    public partial UIPhrase PersonasEmpty { get; set; } = new("chatai.chats.no-personas");

    [RecursiveMember(false)]
    public RecursiveCollection<CardRow> WorldRows { get; } = [];

    [RecursiveMember]
    public partial UIPhrase WorldsEmpty { get; set; } = new("chatai.chats.no-worlds");

    [RecursiveMember(false)]
    public RecursiveCollection<CardRow> ProfileRows { get; } = [];

    [RecursiveMember]
    public partial UIPhrase ProfilesEmpty { get; set; } = new("chatai.chats.no-profiles");

    /// <summary>Switches the panel between the card lists and the chosen character's chats in one column.</summary>
    [RecursiveMember]
    public partial UIPanesState ChatsPanes { get; set; } = new(stacked: true);

    /// <summary>The character whose chats the panel shows, drawn as its row in the list is.</summary>
    [RecursiveMember]
    public partial CardRow PanelCharacter { get; set; } = new() { Id = string.Empty };

    /// <summary>The panel character's chats, the one last written to first.</summary>
    [RecursiveMember(false)]
    public RecursiveCollection<ChatRow> ChatEntries { get; } = [];

    /// <summary>The chat the page shows, marked with the active badge in the list as it changes.</summary>
    public string? OpenChatId { get; protected set; }

    protected ChatLibrary Chats => Context.Services.GetRequiredService<ChatLibrary>();

    protected PictureContent Pictures => Context.Services.GetRequiredService<PictureContent>();

    protected async Task LoadChatsAsync(CancellationToken cancellationToken, bool runtimeActive = true)
    {
        ChatsSnapshot snapshot = await ReadChatsSnapshotAsync(cancellationToken).ConfigureAwait(false);

        if (runtimeActive)
            await Context.Runtime.InvokeAsync(() => ApplyChatsSnapshot(snapshot), cancellationToken).ConfigureAwait(false);
        else
            ApplyChatsSnapshot(snapshot);
    }

    private async Task<ChatsSnapshot> ReadChatsSnapshotAsync(CancellationToken cancellationToken)
    {
        var panelVersion = Data.PanelVersion;
        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<StoredDocument<Character>> characters = (await Data.Characters.ListAsync(cancellationToken).ConfigureAwait(false)).Items;
        IReadOnlyList<StoredDocument<CharacterProfile>> profiles = (await Data.Profiles.ListAsync(cancellationToken).ConfigureAwait(false)).Items;
        IReadOnlyList<ChatSummary> chats = await Chats.ListAsync(characters, profiles, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<StoredDocument<Persona>> personas = (await Data.Personas.ListAsync(cancellationToken).ConfigureAwait(false)).Items;
        IReadOnlyList<StoredDocument<World>> worlds = (await Data.Worlds.ListAsync(cancellationToken).ConfigureAwait(false)).Items;
        IReadOnlyList<StoredDocument<Blueprint>> blueprints = (await Data.Blueprints.ListAsync(cancellationToken).ConfigureAwait(false)).Items;

        return new ChatsSnapshot(panelVersion, settings, characters, chats, personas, worlds, profiles, blueprints);
    }

    private void ApplyChatsSnapshot(ChatsSnapshot snapshot, long? expectedVersion = null)
    {
        KnownCharacters = snapshot.Characters;
        _chats = expectedVersion is long version && version != _chatsVersion ? MergeNewerChatActivity(snapshot.Chats, _chats) : snapshot.Chats;
        KnownPersonas = snapshot.Personas;
        KnownWorlds = snapshot.Worlds;
        KnownProfiles = snapshot.Profiles;
        KnownBlueprints = snapshot.Blueprints;
        _tagColors = TagBadges.ColorsOf(snapshot.Settings);
        _tagStyles = snapshot.Settings.Tags;
        DefaultPersonaId = snapshot.Settings.Persona is string persona && KnownPersonas.Any(stored => stored.Id == persona) ? persona : null;
        _loadedPanelVersion = Data.PanelVersion == snapshot.PanelVersion ? snapshot.PanelVersion : 0;

        ShowTagFilter();
        ShowCards();
        ShowPanelCharacter();

        if (_editingCardId is not null)
        {
            ShowCardWorlds(_editingCardWorld);

            if (_editingCardKind == CardKind.Profile)
                ShowCardBlueprints(_editingCardBlueprint, includeNone: false);
        }

        OnCardsLoaded();
    }

    protected (string? Id, Blueprint Blueprint) FindKnownBlueprint(string? preferredId)
    {
        if (preferredId is not null)
        {
            for (var i = 0; i < KnownBlueprints.Count; i++)
            {
                if (string.Equals(KnownBlueprints[i].Id, preferredId, StringComparison.Ordinal))
                    return (KnownBlueprints[i].Id, KnownBlueprints[i].Document);
            }
        }

        return KnownBlueprints.Count > 0
            ? (KnownBlueprints[0].Id, KnownBlueprints[0].Document)
            : (null, new Blueprint());
    }

    private static List<ChatSummary> MergeNewerChatActivity(IReadOnlyList<ChatSummary> loaded, IReadOnlyList<ChatSummary> current)
    {
        Dictionary<string, ChatSummary> byId = new(current.Count, StringComparer.Ordinal);

        for (var i = 0; i < current.Count; i++)
            byId[current[i].Id] = current[i];

        List<ChatSummary> merged = [with(loaded.Count)];

        for (var i = 0; i < loaded.Count; i++)
        {
            ChatSummary item = loaded[i];
            merged.Add(byId.TryGetValue(item.Id, out ChatSummary? existing) && existing.LastAt > item.LastAt
                ? item with { LastAt = existing.LastAt, LastText = existing.LastText, LastIsGreeting = existing.LastIsGreeting }
                : item);
        }

        merged.Sort(static (a, b) =>
        {
            var byTime = b.LastAt.CompareTo(a.LastAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(b.Id, a.Id);
        });

        return merged;
    }

    private sealed record ChatsSnapshot(
        long PanelVersion,
        AppSettings Settings,
        IReadOnlyList<StoredDocument<Character>> Characters,
        IReadOnlyList<ChatSummary> Chats,
        IReadOnlyList<StoredDocument<Persona>> Personas,
        IReadOnlyList<StoredDocument<World>> Worlds,
        IReadOnlyList<StoredDocument<CharacterProfile>> Profiles,
        IReadOnlyList<StoredDocument<Blueprint>> Blueprints
    );

    protected void AdvanceLoadedPanelVersion(long versionBefore, int expectedIncrements = 1)
    {
        var current = Data.PanelVersion;

        if (_loadedPanelVersion == versionBefore && current == versionBefore + expectedIncrements)
            _loadedPanelVersion = current;
    }

    protected static IReadOnlyList<StoredDocument<TDocument>> ReplaceKnownDocument<TDocument>(IReadOnlyList<StoredDocument<TDocument>> items, string id, TDocument document)
        where TDocument : NamedDocument
    {
        List<StoredDocument<TDocument>> updated = [with(items.Count + 1)];
        var replaced = false;

        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].Id, id, StringComparison.Ordinal))
            {
                updated.Add(new StoredDocument<TDocument>(id, document));
                replaced = true;
            }
            else
            {
                updated.Add(items[i]);
            }
        }

        if (!replaced)
        {
            updated.Add(new StoredDocument<TDocument>(id, document));
            updated.Sort(static (left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.Document.Name, right.Document.Name));
        }

        return updated;
    }

    protected void PatchKnownPersona(string id, Persona persona, bool patchTags = false)
    {
        KnownPersonas = ReplaceKnownDocument(KnownPersonas, id, persona);

        if (patchTags)
        {
            if (PersonaRows.TryGet(id, out CardRow? row))
                TagBadges.Fill(row.Tags, persona.Tags, _tagStyles, _tagColors);

            ShowTagFilter();
        }

        OnCardsLoaded();
    }

    protected void PatchKnownWorld(string id, World world, bool patchTags = false)
    {
        KnownWorlds = ReplaceKnownDocument(KnownWorlds, id, world);

        if (patchTags)
        {
            if (WorldRows.TryGet(id, out CardRow? row))
                TagBadges.Fill(row.Tags, world.Tags, _tagStyles, _tagColors);

            ShowTagFilter();
        }

        OnCardsLoaded();
    }

    protected void PatchKnownProfile(string id, CharacterProfile profile, bool patchTags = false)
    {
        KnownProfiles = ReplaceKnownDocument(KnownProfiles, id, profile);

        if (patchTags)
        {
            if (ProfileRows.TryGet(id, out CardRow? row))
                TagBadges.Fill(row.Tags, profile.Tags, _tagStyles, _tagColors);

            PatchChatTagsForProfile(id, profile.Tags);
            ShowTagFilter();
        }

        if (string.Equals(_panelProfileId, id, StringComparison.Ordinal))
            ShowPanelCharacter();

        OnCardsLoaded();
    }

    private void PatchChatTagsForProfile(string profileId, IReadOnlyList<string> tags)
    {
        List<ChatSummary>? copy = null;

        for (var i = 0; i < _chats.Count; i++)
        {
            if (!string.Equals(_chats[i].ProfileId, profileId, StringComparison.Ordinal))
                continue;

            copy ??= [.. _chats];
            copy[i] = copy[i] with { Tags = tags };
        }

        if (copy is not null)
            _chats = copy;
    }

    protected void PatchKnownCharacter(string id, Character character, bool patchTags = false)
    {
        KnownCharacters = ReplaceKnownDocument(KnownCharacters, id, character);

        if (patchTags)
        {
            if (CharacterRows.TryGet(id, out CardRow? row))
                TagBadges.Fill(row.Tags, character.Tags, _tagStyles, _tagColors);

            PatchChatTagsForCharacter(id, character.Tags);
            ShowTagFilter();
        }

        OnCardsLoaded();
    }

    private void PatchChatTagsForCharacter(string characterId, IReadOnlyList<string> tags)
    {
        List<ChatSummary>? copy = null;

        for (var i = 0; i < _chats.Count; i++)
        {
            if (_chats[i].ProfileId is not null || !string.Equals(_chats[i].CharacterId, characterId, StringComparison.Ordinal))
                continue;

            copy ??= [.. _chats];
            copy[i] = copy[i] with { Tags = tags };
        }

        if (copy is not null)
            _chats = copy;
    }

    protected void PatchKnownBlueprint(string id, Blueprint blueprint)
    {
        KnownBlueprints = ReplaceKnownDocument(KnownBlueprints, id, blueprint);

        if (_panelProfileId is not null)
            ShowPanelCharacter();

        OnCardsLoaded();
    }

    protected void PatchCardRowAvatar(CardKind kind, string id, string? avatar)
    {
        RecursiveCollection<CardRow> rows = kind switch
        {
            CardKind.Persona => PersonaRows,
            CardKind.World => WorldRows,
            CardKind.Profile => ProfileRows,
            _ => CharacterRows
        };

        if (rows.TryGet(id, out CardRow? row))
            row.Avatar = avatar;

        var expectedPanelKey = kind == CardKind.Profile ? "profile:" + id : kind == CardKind.Character ? id : null;

        if (expectedPanelKey is not null && string.Equals(PanelCharacter.Id, expectedPanelKey, StringComparison.Ordinal))
            PanelCharacter.Avatar = avatar;

        OnCardsLoaded();
    }

    protected void PatchDefaultPersona(string? personaId)
    {
        DefaultPersonaId = personaId is not null && KnownPersonas.Any(stored => stored.Id == personaId) ? personaId : null;
        ShowPersonas();
        OnCardsLoaded();
    }

    /// <summary>Notifies subclasses whenever characters, personas and worlds are reloaded.</summary>
    protected virtual void OnCardsLoaded()
    {
    }

    /// <summary>The filter menu's tags for the list currently shown, styled by the shared tag catalog.</summary>
    private void ShowTagFilter()
    {
        IEnumerable<string> source = PanelList switch
        {
            PersonasList => KnownPersonas.SelectMany(static stored => stored.Document.Tags),
            WorldsList => KnownWorlds.SelectMany(static stored => stored.Document.Tags),
            ProfilesList => KnownProfiles.SelectMany(static stored => stored.Document.Tags),
            _ => KnownCharacters.SelectMany(static stored => stored.Document.Tags)
        };
        IReadOnlyList<string> knownTags = TagCatalog.Order(source, _tagStyles);

        if (TagFilter.Count > 0)
        {
            string[] keptFilter = [.. TagFilter.Where(tag => knownTags.Contains(tag, StringComparer.OrdinalIgnoreCase))];

            if (keptFilter.Length != TagFilter.Count)
                TagFilter = keptFilter;
        }

        HashSet<string> keptOptions = [with(StringComparer.Ordinal), .. knownTags];

        for (var i = TagFilterOptions.Count - 1; i >= 0; i--)
        {
            if (!keptOptions.Contains(TagFilterOptions[i].Id))
                _ = TagFilterOptions.Remove(TagFilterOptions[i].Id);
        }

        for (var i = 0; i < knownTags.Count; i++)
        {
            var tag = knownTags[i];

            if (TagFilterOptions.TryGet(tag, out OptionItem? existing))
            {
                existing.BadgeTitle = tag;
                existing.BadgeColor = _tagColors.TryGetValue(tag, out UIThemeColor color) ? color : null;

                if (!string.Equals(TagFilterOptions[i].Id, tag, StringComparison.Ordinal))
                    _ = TagFilterOptions.Move(tag, i);
            }
            else
            {
                TagFilterOptions.Insert(i, TagBadges.OptionOf(tag, _tagColors));
            }
        }
    }

    /// <summary>The three card lists.</summary>
    protected void ShowCards()
    {
        ShowCharacters();
        ShowPersonas();
        ShowWorlds();
        ShowProfiles();
        SyncActiveChat();
    }

    /// <summary>The characters, the active chat's one first, then the rest by name.</summary>
    private void ShowCharacters()
    {
        List<StoredDocument<Character>> shown =
        [
            .. KnownCharacters
                .OrderByDescending(stored => stored.Id == OpenCharacterId)
                .ThenBy(static stored => stored.Document.Name, StringComparer.CurrentCultureIgnoreCase)
        ];

        SyncCardRows(CharacterRows, shown, Pictures.CharacterThumbnailOf, _tagStyles, _tagColors, OpenCharacterId);
        CharactersEmpty = new UIPhrase(KnownCharacters.Count == 0 ? "chatai.chats.no-characters" : "chatai.chats.no-match");
    }

    private static void SyncCardRows<TCard>(RecursiveCollection<CardRow> rows, List<StoredDocument<TCard>> shown, Func<string, string?> avatarOf, IReadOnlyList<TagStyle> tagStyles, IReadOnlyDictionary<string, UIThemeColor> tagColors, string? activeId)
        where TCard : Card
    {
        HashSet<string> kept = [with(StringComparer.Ordinal)];

        for (var i = 0; i < shown.Count; i++)
            _ = kept.Add(shown[i].Id);

        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(rows[i].Id))
                _ = rows.Remove(rows[i].Id);
        }

        for (var i = 0; i < shown.Count; i++)
        {
            StoredDocument<TCard> stored = shown[i];
            var avatar = avatarOf(stored.Id);
            UIVisibility activeVisibility = activeId is not null && stored.Id == activeId ? UIVisibility.Visible : UIVisibility.Collapsed;

            if (rows.TryGet(stored.Id, out CardRow? existing))
            {
                existing.Name = stored.Document.Name;
                existing.Avatar = avatar;
                existing.ActiveVisibility = activeVisibility;
                TagBadges.Fill(existing.Tags, stored.Document.Tags, tagStyles, tagColors);

                if (!string.Equals(rows[i].Id, stored.Id, StringComparison.Ordinal))
                    _ = rows.Move(stored.Id, i);
            }
            else
            {
                CardRow added = RowOf(stored.Id, stored.Document, avatar, tagStyles, tagColors);
                added.ActiveVisibility = activeVisibility;
                rows.Insert(i, added);
            }
        }
    }

    /// <summary>A card's row: its picture, its name, its tags in their colours.</summary>
    private static CardRow RowOf(string id, Card card, string? avatar, IReadOnlyList<TagStyle> tagStyles, IReadOnlyDictionary<string, UIThemeColor> tagColors)
    {
        CardRow row = new() { Id = id, Name = card.Name, Avatar = avatar };

        TagBadges.Fill(row.Tags, card.Tags, tagStyles, tagColors);

        return row;
    }

    /// <summary>The personas, the active one first, then the rest by name.</summary>
    private void ShowPersonas()
    {
        var activePersonaId = ActivePersonaId ?? DefaultPersonaId;
        List<StoredDocument<Persona>> shown =
        [
            .. KnownPersonas
                .OrderByDescending(stored => stored.Id == activePersonaId)
                .ThenBy(static stored => stored.Document.Name, StringComparer.CurrentCultureIgnoreCase)
        ];

        SyncCardRows(PersonaRows, shown, Pictures.PersonaThumbnailOf, _tagStyles, _tagColors, activePersonaId);
        PersonasEmpty = new UIPhrase(KnownPersonas.Count == 0 ? "chatai.chats.no-personas" : "chatai.chats.no-match");
    }

    /// <summary>The worlds, the active one first, then the rest by name.</summary>
    private void ShowWorlds()
    {
        List<StoredDocument<World>> shown =
        [
            .. KnownWorlds
                .OrderByDescending(stored => stored.Id == ActiveWorldId)
                .ThenBy(static stored => stored.Document.Name, StringComparer.CurrentCultureIgnoreCase)
        ];

        SyncCardRows(WorldRows, shown, Pictures.WorldThumbnailOf, _tagStyles, _tagColors, ActiveWorldId);
        WorldsEmpty = new UIPhrase(KnownWorlds.Count == 0 ? "chatai.chats.no-worlds" : "chatai.chats.no-match");
    }

    /// <summary>The saved blueprint profiles, the active chat's one first, then the rest by name.</summary>
    private void ShowProfiles()
    {
        List<StoredDocument<CharacterProfile>> shown =
        [
            .. KnownProfiles
                .OrderByDescending(stored => stored.Id == ActiveProfileId)
                .ThenBy(static stored => stored.Document.Name, StringComparer.CurrentCultureIgnoreCase)
        ];

        SyncCardRows(ProfileRows, shown, Pictures.ProfileThumbnailOf, _tagStyles, _tagColors, ActiveProfileId);
        ProfilesEmpty = new UIPhrase(KnownProfiles.Count == 0 ? "chatai.chats.no-profiles" : "chatai.chats.no-match");
    }

    private void SyncActiveChat()
    {
        for (var i = 0; i < ChatEntries.Count; i++)
            ChatEntries[i].ActiveVisibility = ChatEntries[i].Id == OpenChatId ? UIVisibility.Visible : UIVisibility.Collapsed;
    }

    /// <summary>The panel's character or profile with its chats; a card gone, or none, and the panel shows the list instead.</summary>
    private void ShowPanelCharacter()
    {
        if (_panelProfileId is string profileId && KnownProfiles.FirstOrDefault(stored => stored.Id == profileId) is StoredDocument<CharacterProfile> profile)
        {
            var profileAvatar = Pictures.ProfileThumbnailOf(profileId);
            var panelKey = "profile:" + profileId;

            if (string.Equals(PanelCharacter.Id, panelKey, StringComparison.Ordinal))
            {
                PanelCharacter.Name = profile.Document.Name;
                PanelCharacter.Avatar = profileAvatar;
            }
            else
            {
                ChatSearch = string.Empty;
                PanelCharacter = new CardRow { Id = panelKey, Name = profile.Document.Name, Avatar = profileAvatar };
            }

            List<ChatSummary> profileChats = [.. _chats.Where(chat => chat.ProfileId == profileId)];
            SyncChatEntries(profileChats);
            ChatsPanes.ShowDetail();
            return;
        }

        _panelProfileId = null;

        if (_panelCharacterId is not string characterId || KnownCharacters.FirstOrDefault(stored => stored.Id == characterId) is not StoredDocument<Character> character)
        {
            if (ChatEntries.Count > 0)
                ChatEntries.Clear();

            _panelCharacterId = null;
            ChatSearch = string.Empty;
            ChatsPanes.ShowList();
            return;
        }

        var avatar = Pictures.CharacterThumbnailOf(characterId);

        if (string.Equals(PanelCharacter.Id, characterId, StringComparison.Ordinal))
        {
            PanelCharacter.Name = character.Document.Name;
            PanelCharacter.Avatar = avatar;
        }
        else
        {
            ChatSearch = string.Empty;
            PanelCharacter = new CardRow { Id = characterId, Name = character.Document.Name, Avatar = avatar };
        }

        List<ChatSummary> characterChats = [.. _chats.Where(chat => chat.CharacterId == characterId)];
        SyncChatEntries(characterChats);

        ChatsPanes.ShowDetail();
    }

    private void SyncChatEntries(List<ChatSummary> chats)
    {
        HashSet<string> kept = [with(StringComparer.Ordinal)];

        for (var i = 0; i < chats.Count; i++)
            _ = kept.Add(chats[i].Id);

        for (var i = ChatEntries.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(ChatEntries[i].Id))
                _ = ChatEntries.Remove(ChatEntries[i].Id);
        }

        Dictionary<string, ResolvedChatBlueprint?>? resolvedProfiles = null;

        for (var i = 0; i < chats.Count; i++)
        {
            ChatSummary chat = chats[i];
            UIPhrase title = EntryTitle(chat);
            var effectiveName = !string.IsNullOrWhiteSpace(chat.ProfileName) ? chat.ProfileName : chat.CharacterName;
            resolvedProfiles ??= chat.LastIsGreeting && chat.ProfileId is not null ? [with(StringComparer.Ordinal)] : null;
            var preview = Preview(chat.LastText, chat.LastIsGreeting, chat.CharacterId, chat.PersonaId, effectiveName, chat.ProfileId, resolvedProfiles);
            UIPhrase description = UIPhrase.Text(preview);
            UIVisibility descriptionVisibility = preview.Length > 0 ? UIVisibility.Visible : UIVisibility.Collapsed;
            UIVisibility activeVisibility = chat.Id == OpenChatId ? UIVisibility.Visible : UIVisibility.Collapsed;

            if (ChatEntries.TryGet(chat.Id, out ChatRow? existing))
            {
                existing.Title = title;
                existing.Description = description;
                existing.DescriptionVisibility = descriptionVisibility;
                existing.ActiveVisibility = activeVisibility;

                if (!string.Equals(ChatEntries[i].Id, chat.Id, StringComparison.Ordinal))
                    _ = ChatEntries.Move(chat.Id, i);
            }
            else
            {
                ChatEntries.Insert(i, new ChatRow
                {
                    Id = chat.Id,
                    Title = title,
                    Description = description,
                    DescriptionVisibility = descriptionVisibility,
                    ActiveVisibility = activeVisibility
                });
            }
        }
    }

    private static UIPhrase EntryTitle(ChatSummary chat)
    {
        if (!string.IsNullOrWhiteSpace(chat.Title))
            return UIPhrase.Text(chat.Title);

        return chat.LastAt == DateTimeOffset.MinValue
            ? UIPhrase.Text(chat.Name)
            : UIPhrase.Of("chatai.chats.at", ("at", new UIMoment(chat.LastAt, UITimestampFormat.Relative)));
    }

    /// <summary>The chat's last words on one line, with greeting macros expanded and inline markup taken off.</summary>
    private string Preview(string lastText, bool expandNames, string? characterId, string? chatPersonaId, string? fallbackCharacterName = null, string? profileId = null, Dictionary<string, ResolvedChatBlueprint?>? resolvedProfiles = null)
    {
        var expanded = expandNames ? ExpandPreviewNames(lastText, characterId, chatPersonaId, fallbackCharacterName, profileId, resolvedProfiles) : lastText;
        var text = UIInlineMarkup.ToPlainText(expanded).ReplaceLineEndings(" ").Trim();

        return text.Length <= PreviewLength ? text : string.Concat(text.AsSpan(0, PreviewLength), "…");
    }

    private string ExpandPreviewNames(string text, string? characterId, string? chatPersonaId, string? fallbackCharacterName, string? profileId, Dictionary<string, ResolvedChatBlueprint?>? resolvedProfiles = null)
    {
        if (!text.Contains("{{", StringComparison.Ordinal))
            return text;

        Character? character = characterId is null ? null : KnownCharacters.FirstOrDefault(stored => stored.Id == characterId)?.Document;
        ResolvedChatBlueprint? resolvedProfile = null;

        if (profileId is not null)
        {
            if (resolvedProfiles is not null && resolvedProfiles.TryGetValue(profileId, out ResolvedChatBlueprint? cached))
            {
                resolvedProfile = cached;
            }
            else
            {
                resolvedProfile = ResolveKnownProfile(profileId, !string.IsNullOrWhiteSpace(fallbackCharacterName) ? fallbackCharacterName : AppName);
                resolvedProfiles?[profileId] = resolvedProfile;
            }
        }

        var characterName = resolvedProfile is not null
            ? resolvedProfile.CharacterName
            : !string.IsNullOrWhiteSpace(fallbackCharacterName)
                ? fallbackCharacterName
                : !string.IsNullOrWhiteSpace(character?.Name) ? character.Name : AppName;
        var cardPersona = !string.IsNullOrWhiteSpace(character?.Persona) ? character.Persona : resolvedProfile?.Character?.Persona;
        var userName = ResolvePersonaUserName(chatPersonaId, cardPersona);

        return Macros.RenderText(text, characterName, userName, resolvedProfile?.Macros);
    }

    protected ResolvedChatBlueprint? ResolveKnownProfile(string? profileId, string fallbackName)
    {
        if (profileId is null || KnownProfiles.FirstOrDefault(stored => stored.Id == profileId)?.Document is not CharacterProfile profile)
            return null;

        (var blueprintId, Blueprint blueprint) = FindKnownBlueprint(profile.Blueprint);

        return BlueprintEngine.ResolveProfile(blueprintId is not null ? blueprint : null, profile, profileId, fallbackName, blueprintId);
    }

    protected string ResolvePersonaUserName(string? primaryPersonaId, string? fallbackPersonaId = null)
    {
        var effectivePersonaId = !string.IsNullOrWhiteSpace(primaryPersonaId)
            ? primaryPersonaId
            : !string.IsNullOrWhiteSpace(fallbackPersonaId) ? fallbackPersonaId : DefaultPersonaId;
        var personaName = effectivePersonaId is null
            ? null
            : KnownPersonas.FirstOrDefault(stored => stored.Id == effectivePersonaId)?.Document.Name;

        return string.IsNullOrWhiteSpace(personaName) ? DefaultUserName : personaName;
    }

    protected string? CharacterOfChat(string chatId)
        => _chats.FirstOrDefault(chat => chat.Id == chatId)?.CharacterId;

    protected string? ProfileOfChat(string chatId)
        => _chats.FirstOrDefault(chat => chat.Id == chatId)?.ProfileId;

    protected bool HasChatSummary(string chatId)
        => _chats.Any(chat => chat.Id == chatId);

    protected void FollowChatImmediate(string? characterId, string? profileId = null)
    {
        if (profileId is not null)
        {
            OpenCharacterId = null;
            ActiveProfileId = profileId;
            _panelCharacterId = null;
            _panelProfileId = profileId;
            _panelShowingList = false;

            if (PanelList != ProfilesList)
            {
                PanelList = ProfilesList;
                TagFilter = [];
                ShowTagFilter();
            }
        }
        else
        {
            OpenCharacterId = characterId;
            _panelProfileId = null;
            _panelCharacterId = characterId;
            _panelShowingList = false;

            if (characterId is not null && PanelList != CharactersList)
            {
                PanelList = CharactersList;
                TagFilter = [];
                ShowTagFilter();
            }
        }

        ShowCards();
        ShowPanelCharacter();
    }

    /// <summary>The page opened <paramref name="chatId"/>: the panel tracks its owning character or profile, reloading when newly created.</summary>
    protected async Task FollowChatAsync(string chatId, string? characterId, string? profileId, CancellationToken cancellationToken)
    {
        if (_chats.Any(chat => chat.Id == chatId))
        {
            FollowChatImmediate(characterId, profileId);
        }
        else
        {
            FollowChatImmediate(characterId, profileId);
            await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    protected void ShowLastWords(string chatId, string lastText, bool bumpToTop = false, bool lastIsGreeting = false, string? personaId = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ChatSummary? updatedSummary = UpdateChatSummary(chatId, lastText, bumpToTop, lastIsGreeting, now, personaId);

        if (!ChatEntries.TryGet(chatId, out ChatRow? entry))
            return;

        var effectivePreviewName = !string.IsNullOrWhiteSpace(updatedSummary?.ProfileName) ? updatedSummary.ProfileName : updatedSummary?.CharacterName;
        var preview = Preview(lastText, lastIsGreeting, updatedSummary?.CharacterId, updatedSummary?.PersonaId, effectivePreviewName, updatedSummary?.ProfileId);
        entry.Description = UIPhrase.Text(preview);
        entry.DescriptionVisibility = preview.Length > 0 ? UIVisibility.Visible : UIVisibility.Collapsed;

        if (bumpToTop)
        {
            if (string.IsNullOrWhiteSpace(updatedSummary?.Title))
                entry.Title = UIPhrase.Of("chatai.chats.at", ("at", new UIMoment(now, UITimestampFormat.Relative)));

            _ = ChatEntries.Move(chatId, 0);
        }
    }

    private ChatSummary? UpdateChatSummary(string chatId, string lastText, bool bumpToTop, bool lastIsGreeting, DateTimeOffset now, string? personaId = null)
    {
        var index = -1;

        for (var i = 0; i < _chats.Count; i++)
        {
            if (string.Equals(_chats[i].Id, chatId, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
            return null;

        ChatSummary current = _chats[index];
        var nextPersonaId = personaId ?? current.PersonaId;
        ChatSummary updated = bumpToTop
            ? current with { LastAt = now, LastText = lastText, LastIsGreeting = lastIsGreeting, PersonaId = nextPersonaId }
            : current with { LastText = lastText, LastIsGreeting = lastIsGreeting, PersonaId = nextPersonaId };

        List<ChatSummary> next = [.. _chats];

        if (bumpToTop && index > 0)
        {
            next.RemoveAt(index);
            next.Insert(0, updated);
        }
        else
        {
            next[index] = updated;
        }

        _chats = next;
        _chatsVersion++;
        return updated;
    }

    /// <summary>The chats panel opening reads the chats in the background without blocking row clicks, restoring the open chat's character or profile unless the reader stepped back to the list.</summary>
    [UICommand(ConcurrencyMode = UICommandConcurrencyMode.Background)]
    public Task LoadChatsPanelAsync(CancellationToken cancellationToken)
        => LoadChatsPanelCoreAsync(force: false, cancellationToken);

    protected Task ReloadChatsPanelAsync(CancellationToken cancellationToken)
        => LoadChatsPanelCoreAsync(force: true, cancellationToken);

    private async Task LoadChatsPanelCoreAsync(bool force, CancellationToken cancellationToken)
    {
        string? previousPanelCharacterId = null;
        string? previousPanelProfileId = null;
        var versionBefore = 0L;
        var upToDate = false;

        await Context.Runtime.InvokeAsync(() =>
        {
            previousPanelCharacterId = _panelCharacterId;
            previousPanelProfileId = _panelProfileId;
            versionBefore = _chatsVersion;

            if (!force && _loadedPanelVersion != 0 && _loadedPanelVersion == Data.PanelVersion)
            {
                RestorePanelSelection(previousPanelCharacterId, previousPanelProfileId);
                ShowPanelCharacter();
                upToDate = true;
            }
        }, cancellationToken).ConfigureAwait(false);

        if (upToDate)
            return;

        ChatsSnapshot snapshot = await ReadChatsSnapshotAsync(cancellationToken).ConfigureAwait(false);

        await Context.Runtime.InvokeAsync(() =>
        {
            RestorePanelSelection(previousPanelCharacterId, previousPanelProfileId);
            ApplyChatsSnapshot(snapshot, versionBefore);
        }, cancellationToken).ConfigureAwait(false);
    }

    private void RestorePanelSelection(string? previousPanelCharacterId, string? previousPanelProfileId)
    {
        if (_panelShowingList
            || !string.Equals(_panelCharacterId, previousPanelCharacterId, StringComparison.Ordinal)
            || !string.Equals(_panelProfileId, previousPanelProfileId, StringComparison.Ordinal))
        {
            return;
        }

        if (ActiveProfileId is not null)
        {
            _panelCharacterId = null;
            _panelProfileId = ActiveProfileId;
            PanelList = ProfilesList;
        }
        else
        {
            _panelProfileId = null;
            _panelCharacterId = OpenCharacterId;
        }
    }

    /// <summary>The panel turned to the characters, the personas or the worlds; the search and that list's tags narrow it.</summary>
    [UICommand]
    public void SwitchList(string list)
    {
        _panelShowingList = true;
        var next = list is PersonasList or WorldsList or ProfilesList ? list : CharactersList;

        if (PanelList != next)
        {
            PanelList = next;
            TagFilter = [];
        }

        ShowTagFilter();
    }

    [UICommand]
    public UICommandResult AskDeletePanelCard(string cardId)
        => AskDeleteCardByKind(PanelCardKindOf(PanelList), cardId);

    private UICommandResult AskDeleteCardByKind(CardKind kind, string cardId)
    {
        if (!Slug.IsValidId(cardId))
            return UICommandResult.Ok();

        if ((kind == CardKind.Character && (Activity.IsCharacterGenerating(cardId) || (IsGenerating && cardId == OpenCharacterId)))
            || (kind == CardKind.Profile && (Activity.IsProfileGenerating(cardId) || (IsGenerating && cardId == ActiveProfileId)))
            || (kind == CardKind.Persona && Activity.IsPersonaGenerating(cardId)))
        {
            return Notify("chatai.chat.busy", UIColorStyle.Info);
        }

        string? name;
        string questionKey;
        string dialogKey;
        string list;

        switch (kind)
        {
            case CardKind.Persona:
                name = KnownPersonas.FirstOrDefault(stored => stored.Id == cardId)?.Document.Name;
                questionKey = "chatai.persona.delete.question";
                dialogKey = DeletePersonaDialogKey;
                list = PersonasList;
                break;

            case CardKind.World:
                name = KnownWorlds.FirstOrDefault(stored => stored.Id == cardId)?.Document.Name;
                questionKey = "chatai.world.delete.question";
                dialogKey = DeleteWorldDialogKey;
                list = WorldsList;
                break;

            case CardKind.Profile:
                name = KnownProfiles.FirstOrDefault(stored => stored.Id == cardId)?.Document.Name;
                questionKey = "chatai.profile.delete.question";
                dialogKey = DeleteProfileDialogKey;
                list = ProfilesList;
                break;

            case CardKind.Character:
            default:
                name = KnownCharacters.FirstOrDefault(stored => stored.Id == cardId)?.Document.Name;
                questionKey = "chatai.character.delete.question";
                dialogKey = DeleteCharacterDialogKey;
                list = CharactersList;
                break;
        }

        if (name is null)
            return UICommandResult.Ok();

        _deletingCardId = cardId;
        _deletingCardList = list;
        DeleteCardQuestion = UIPhrase.Of(questionKey, ("name", name));

        return UICommandResult.Ok([new OpenDialogEffect(dialogKey)]);
    }

    /// <summary>Deletes the card asked about in the panel's list or editor dialog and refreshes the lists and the open page.</summary>
    [UICommand]
    public async Task<UICommandResult> DeletePanelCardAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var cardId = _deletingCardId;
        var list = _deletingCardList ?? PanelList;

        _deletingCardId = null;
        _deletingCardList = null;

        var dialogKey = list switch
        {
            PersonasList => DeletePersonaDialogKey,
            WorldsList => DeleteWorldDialogKey,
            ProfilesList => DeleteProfileDialogKey,
            _ => DeleteCharacterDialogKey
        };

        if (cardId is null || !Slug.IsValidId(cardId))
            return UICommandResult.Ok([new CloseDialogEffect(dialogKey)]);

        if ((list == CharactersList && (Activity.IsCharacterGenerating(cardId) || (IsGenerating && cardId == OpenCharacterId)))
            || (list == ProfilesList && (Activity.IsProfileGenerating(cardId) || (IsGenerating && cardId == ActiveProfileId)))
            || (list == PersonasList && Activity.IsPersonaGenerating(cardId)))
        {
            return UICommandResult.Ok([new CloseDialogEffect(dialogKey), new ShowNotificationEffect("chatai.chat.busy", UIColorStyle.Info)]);
        }

        List<ClientEffect> effects = [new CloseDialogEffect(dialogKey)];

        if (_editingCardId == cardId)
        {
            _editingCardId = null;
            effects.Add(new CloseDialogEffect(DialogKeyOf(_editingCardKind)));
        }

        switch (list)
        {
            case PersonasList:
                _ = Data.Personas.Delete(cardId);
                AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

                if (string.Equals(settings.Persona, cardId, StringComparison.Ordinal))
                    await Data.WriteSettingsAsync(settings with { Persona = null }, cancellationToken).ConfigureAwait(false);

                if (_editingCardPersona == cardId)
                    _editingCardPersona = null;

                foreach (StoredDocument<Character> stored in KnownCharacters)
                {
                    if (string.Equals(stored.Document.Persona, cardId, StringComparison.Ordinal))
                        await Data.Characters.WriteAsync(stored.Id, stored.Document with { Persona = null }, cancellationToken).ConfigureAwait(false);
                }

                foreach (StoredDocument<CharacterProfile> stored in KnownProfiles)
                {
                    if (string.Equals(stored.Document.Persona, cardId, StringComparison.Ordinal))
                        await Data.Profiles.WriteAsync(stored.Id, stored.Document with { Persona = null }, cancellationToken).ConfigureAwait(false);
                }

                break;

            case WorldsList:
                _ = Data.Worlds.Delete(cardId);

                if (_editingCardWorld == cardId)
                    _editingCardWorld = null;

                foreach (StoredDocument<Character> stored in KnownCharacters)
                {
                    if (string.Equals(stored.Document.World, cardId, StringComparison.Ordinal))
                        await Data.Characters.WriteAsync(stored.Id, stored.Document with { World = null }, cancellationToken).ConfigureAwait(false);
                }

                foreach (StoredDocument<Persona> stored in KnownPersonas)
                {
                    if (string.Equals(stored.Document.World, cardId, StringComparison.Ordinal))
                        await Data.Personas.WriteAsync(stored.Id, stored.Document with { World = null }, cancellationToken).ConfigureAwait(false);
                }

                foreach (StoredDocument<CharacterProfile> stored in KnownProfiles)
                {
                    if (string.Equals(stored.Document.World, cardId, StringComparison.Ordinal))
                        await Data.Profiles.WriteAsync(stored.Id, stored.Document with { World = null }, cancellationToken).ConfigureAwait(false);
                }

                break;

            case ProfilesList:
                _ = await Chats.DeleteProfileAsync(cardId, cancellationToken).ConfigureAwait(false);

                if (ActiveProfileId == cardId)
                    ActiveProfileId = null;

                break;

            default:
                _ = await Chats.DeleteCharacterAsync(cardId, cancellationToken).ConfigureAwait(false);

                if (OpenCharacterId == cardId)
                    OpenCharacterId = null;

                break;
        }

        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
        await OnCardChangedAsync(cancellationToken).ConfigureAwait(false);
        UICommandResult extra = await OnPanelCardDeletedAsync(list, cardId, cancellationToken).ConfigureAwait(false);
        effects.AddRange(extra.Effects);

        return UICommandResult.Ok(effects);
    }

    /// <summary>Lets the open page react when a card is deleted from the panel's list.</summary>
    protected virtual Task<UICommandResult> OnPanelCardDeletedAsync(string list, string cardId, CancellationToken cancellationToken)
        => Task.FromResult(UICommandResult.Ok());

    /// <summary>A character picked: the panel shows its chats and the last one opens; with none, a chat is started.</summary>
    [UICommand]
    public async Task<UICommandResult> OpenCharacterAsync(string characterId, CancellationToken cancellationToken)
    {
        if (IsGenerating && characterId != OpenCharacterId)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        _panelProfileId = null;
        _panelCharacterId = characterId;
        _panelShowingList = false;
        ShowPanelCharacter();

        if (_panelCharacterId is null)
            return Notify("chatai.chats.character-gone", UIColorStyle.Warning);

        if (ChatEntries.Count > 0)
        {
            var targetChatId = characterId == OpenCharacterId && OpenChatId is string current && ChatEntries.Any(entry => entry.Id == current)
                ? current
                : ChatEntries[0].Id;

            return await ShowChatAsync(targetChatId, cancellationToken).ConfigureAwait(false);
        }

        if (IsGenerating)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (await StartPanelChatAsync(cancellationToken).ConfigureAwait(false) is not string chatId)
            return Notify("chatai.chats.character-gone", UIColorStyle.Warning);

        await PrependCreatedChatAsync(chatId, characterId, profileId: null, cancellationToken).ConfigureAwait(false);
        ShowCards();
        ShowPanelCharacter();

        return await ShowChatAsync(chatId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A profile picked: the panel shows its chats and the last one opens; with none, a chat is started.</summary>
    [UICommand]
    public async Task<UICommandResult> OpenProfileAsync(string profileId, CancellationToken cancellationToken)
    {
        if (IsGenerating && profileId != ActiveProfileId)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        _panelCharacterId = null;
        _panelProfileId = profileId;
        _panelShowingList = false;
        ShowPanelCharacter();

        if (_panelProfileId is null)
            return Notify("chatai.chats.profile-gone", UIColorStyle.Warning);

        if (ChatEntries.Count > 0)
        {
            var targetChatId = profileId == ActiveProfileId && OpenChatId is string current && ChatEntries.Any(entry => entry.Id == current)
                ? current
                : ChatEntries[0].Id;

            return await ShowChatAsync(targetChatId, cancellationToken).ConfigureAwait(false);
        }

        if (IsGenerating)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (await StartPanelProfileChatAsync(cancellationToken).ConfigureAwait(false) is not string chatId)
            return Notify("chatai.chats.profile-gone", UIColorStyle.Warning);

        await PrependCreatedChatAsync(chatId, characterId: null, profileId, cancellationToken).ConfigureAwait(false);
        ShowCards();
        ShowPanelCharacter();

        return await ShowChatAsync(chatId, cancellationToken).ConfigureAwait(false);
    }

    private async Task PrependCreatedChatAsync(string chatId, string? characterId, string? profileId, CancellationToken cancellationToken)
    {
        if (await Chats.ReadAsync(chatId, cancellationToken).ConfigureAwait(false) is not Chat created)
            return;

        Character? character = characterId is null ? null : KnownCharacters.FirstOrDefault(stored => stored.Id == characterId)?.Document;
        CharacterProfile? profile = profileId is null ? null : KnownProfiles.FirstOrDefault(stored => stored.Id == profileId)?.Document;
        ChatSummary summary = ChatLibrary.Summarize(chatId, created, character, profile);
        List<ChatSummary> next = [with(_chats.Count + 1)];
        next.Add(summary);

        for (var i = 0; i < _chats.Count; i++)
        {
            if (!string.Equals(_chats[i].Id, chatId, StringComparison.Ordinal))
                next.Add(_chats[i]);
        }

        _chats = next;
        _chatsVersion++;
    }

    private async Task<string?> StartPanelChatAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_panelCharacterId is not string characterId)
            return null;

        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        Character? character = await Data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false);

        return await Chats.StartAsync(characterId, ChatLibrary.ResolvePersonaId(Data, chat: null, character, settings.Persona), cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> StartPanelProfileChatAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();

        if (_panelProfileId is not string profileId)
            return null;

        AppSettings settings = await Data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

        return await Chats.StartProfileAsync(profileId, settings.Persona, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A chat row clicked in the panel's chat list.</summary>
    [UICommand]
    public Task<UICommandResult> OpenPanelChatAsync(string chatId, CancellationToken cancellationToken)
        => ShowChatAsync(chatId, cancellationToken);

    /// <summary>A chat opened from the panel with the panel left open; a page that is not the chat goes to it.</summary>
    protected virtual Task<UICommandResult> ShowChatAsync(string chatId, CancellationToken cancellationToken)
        => Task.FromResult(UICommandResult.Ok([new NavigateEffect(AppRoutes.ChatOf(chatId))]));

    /// <summary>Opens the rename dialog for a chat in the panel's chat list.</summary>
    [UICommand]
    public UICommandResult AskRenameChat(string chatId)
    {
        if (!Slug.IsValidId(chatId) || _chats.FirstOrDefault(chat => chat.Id == chatId) is not ChatSummary summary)
            return UICommandResult.Ok();

        if (Activity.IsChatGenerating(chatId) || (IsGenerating && chatId == OpenChatId))
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        _renamingChatId = chatId;
        RenameChatTitle = summary.Title ?? string.Empty;

        return UICommandResult.Ok([new OpenDialogEffect(RenameChatDialogKey)]);
    }

    /// <summary>Saves or clears the custom title of a chat in the panel's chat list.</summary>
    [UICommand]
    public async Task<UICommandResult> RenamePanelChatAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var chatId = _renamingChatId;
        var rawTitle = RenameChatTitle.Trim();
        _renamingChatId = null;

        if (Activity.IsChatGenerating(chatId) || (IsGenerating && chatId == OpenChatId))
            return UICommandResult.Ok([new CloseDialogEffect(RenameChatDialogKey), new ShowNotificationEffect("chatai.chat.busy", UIColorStyle.Info)]);

        if (chatId is null || !Slug.IsValidId(chatId) || await Chats.ReadAsync(chatId, cancellationToken).ConfigureAwait(false) is not Chat chat)
            return UICommandResult.Ok([new CloseDialogEffect(RenameChatDialogKey)]);

        var title = rawTitle.Length == 0 ? null : rawTitle;
        await Chats.WriteAsync(chatId, chat with { Title = title }, cancellationToken).ConfigureAwait(false);
        await OnPanelChatRenamedAsync(chatId, title, cancellationToken).ConfigureAwait(false);
        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok([new CloseDialogEffect(RenameChatDialogKey)]);
    }

    protected virtual Task OnPanelChatRenamedAsync(string chatId, string? title, CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>Opens the confirmation dialog before deleting a chat from the panel's chat list.</summary>
    [UICommand]
    public UICommandResult AskDeleteChat(string chatId)
    {
        if (!Slug.IsValidId(chatId) || !_chats.Any(chat => chat.Id == chatId))
            return UICommandResult.Ok();

        if (Activity.IsChatGenerating(chatId) || (IsGenerating && chatId == OpenChatId))
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        _deletingChatId = chatId;

        return UICommandResult.Ok([new OpenDialogEffect(DeleteChatDialogKey)]);
    }

    /// <summary>Deletes the chat asked about in the panel's chat list and refreshes the list and the open chat.</summary>
    [UICommand]
    public async Task<UICommandResult> DeletePanelChatAsync(CancellationToken cancellationToken)
    {
        using IDisposable originScope = TrackWriteOrigin();
        var chatId = _deletingChatId;
        _deletingChatId = null;

        if (Activity.IsChatGenerating(chatId) || (IsGenerating && chatId == OpenChatId))
            return UICommandResult.Ok([new CloseDialogEffect(DeleteChatDialogKey), new ShowNotificationEffect("chatai.chat.busy", UIColorStyle.Info)]);

        if (chatId is null || !Chats.Delete(chatId))
            return UICommandResult.Ok([new CloseDialogEffect(DeleteChatDialogKey)]);

        await LoadChatsAsync(cancellationToken).ConfigureAwait(false);
        UICommandResult extra = await OnPanelChatDeletedAsync(chatId, cancellationToken).ConfigureAwait(false);

        return UICommandResult.Ok([new CloseDialogEffect(DeleteChatDialogKey), .. extra.Effects]);
    }

    protected virtual Task<UICommandResult> OnPanelChatDeletedAsync(string chatId, CancellationToken cancellationToken)
        => Task.FromResult(UICommandResult.Ok());

    [UICommand]
    public void ShowCharacterList()
    {
        _panelCharacterId = null;
        _panelProfileId = null;
        _panelShowingList = true;
        ShowPanelCharacter();
    }

    /// <summary>Starts a chat with the panel's character or profile and opens it.</summary>
    [UICommand]
    public async Task<UICommandResult> StartChatAsync(CancellationToken cancellationToken)
    {
        if (_panelProfileId is string profileId)
        {
            if (IsGenerating)
                return Notify("chatai.chat.busy", UIColorStyle.Info);

            if (await StartPanelProfileChatAsync(cancellationToken).ConfigureAwait(false) is not string profileChatId)
                return Notify("chatai.chats.profile-gone", UIColorStyle.Warning);

            await PrependCreatedChatAsync(profileChatId, characterId: null, profileId, cancellationToken).ConfigureAwait(false);
            ShowCards();
            ShowPanelCharacter();

            return await ShowChatAsync(profileChatId, cancellationToken).ConfigureAwait(false);
        }

        if (_panelCharacterId is null)
            return UICommandResult.Ok();

        if (IsGenerating)
            return Notify("chatai.chat.busy", UIColorStyle.Info);

        if (await StartPanelChatAsync(cancellationToken).ConfigureAwait(false) is not string chatId)
            return Notify("chatai.chats.character-gone", UIColorStyle.Warning);

        await PrependCreatedChatAsync(chatId, _panelCharacterId, profileId: null, cancellationToken).ConfigureAwait(false);
        ShowCards();
        ShowPanelCharacter();

        return await ShowChatAsync(chatId, cancellationToken).ConfigureAwait(false);
    }
}
