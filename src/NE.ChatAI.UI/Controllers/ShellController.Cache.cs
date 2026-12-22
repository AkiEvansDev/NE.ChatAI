using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Controllers;

internal abstract partial class ShellController
{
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
}
