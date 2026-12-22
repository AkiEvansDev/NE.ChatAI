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
}
