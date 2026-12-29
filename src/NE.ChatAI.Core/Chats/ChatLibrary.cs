using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Prompts;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Chats;

/// <summary>A chat as a list shows it: its name, optional custom title, character, persona override, character's tags, and last message.</summary>
public sealed record ChatSummary(string Id, string Name, string? Title, string? CharacterId, string? PersonaId, string CharacterName, IReadOnlyList<string> Tags, DateTimeOffset LastAt, string LastText, bool LastIsGreeting = false, string? ProfileId = null, string? ProfileName = null);

/// <summary>The chats in the data folder: listed newest first, started with a character, and their messages kept.</summary>
public sealed class ChatLibrary(DataFolder data, TimeProvider time)
{
    private sealed record CachedRawSummary(long LastWriteTicks, long Length, long ClearEpoch, long ItemEpoch, string Name, string? Title, string? CharacterId, string? PersonaId, string? ProfileId, string? ProfileName, DateTimeOffset LastAt, string LastText, bool LastIsGreeting);

    private readonly Lock _summaryLock = new();
    private readonly Dictionary<string, CachedRawSummary> _summaries = [with(StringComparer.Ordinal)];

    /// <summary>Every chat, the one last written to first, with its character's or profile's name and tags.</summary>
    public async Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken cancellationToken)
        => await ListAsync(
            (await data.Characters.ListAsync(cancellationToken).ConfigureAwait(false)).Items,
            (await data.Profiles.ListAsync(cancellationToken).ConfigureAwait(false)).Items,
            cancellationToken
        ).ConfigureAwait(false);

    /// <summary>Every chat, the one last written to first, paired with an already-read character list.</summary>
    public async Task<IReadOnlyList<ChatSummary>> ListAsync(IReadOnlyList<StoredDocument<Character>> characters, CancellationToken cancellationToken)
        => await ListAsync(
            characters,
            (await data.Profiles.ListAsync(cancellationToken).ConfigureAwait(false)).Items,
            cancellationToken
        ).ConfigureAwait(false);

    /// <summary>Every chat, the one last written to first, paired with already-read character and profile lists.</summary>
    public async Task<IReadOnlyList<ChatSummary>> ListAsync(IReadOnlyList<StoredDocument<Character>> characters, IReadOnlyList<StoredDocument<CharacterProfile>> profiles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(characters);
        ArgumentNullException.ThrowIfNull(profiles);

        Dictionary<string, Character> byId = characters.ToDictionary(static stored => stored.Id, static stored => stored.Document, StringComparer.Ordinal);
        Dictionary<string, CharacterProfile> profilesById = profiles.ToDictionary(static stored => stored.Id, static stored => stored.Document, StringComparer.Ordinal);
        List<ChatSummary> result = [];
        HashSet<string> seen = [with(StringComparer.Ordinal)];

        foreach (var id in data.Chats.ListIds())
        {
            _ = seen.Add(id);
            CachedRawSummary? raw = await ReadRawSummaryAsync(id, cancellationToken).ConfigureAwait(false);

            if (raw is null)
                continue;

            CharacterProfile? profile = raw.ProfileId is string profId ? profilesById.GetValueOrDefault(profId) : null;
            Character? character = raw.CharacterId is string charId ? byId.GetValueOrDefault(charId) : null;
            var ownerName = profile?.Name ?? character?.Name ?? string.Empty;
            IReadOnlyList<string> ownerTags = profile?.Tags ?? character?.Tags ?? [];
            result.Add(new ChatSummary(id, raw.Name, raw.Title, raw.CharacterId, raw.PersonaId, ownerName, ownerTags, raw.LastAt, raw.LastText, raw.LastIsGreeting, raw.ProfileId, profile?.Name ?? raw.ProfileName));
        }

        lock (_summaryLock)
        {
            if (_summaries.Count > seen.Count)
            {
                List<string> stale = [];

                foreach (var key in _summaries.Keys)
                {
                    if (!seen.Contains(key))
                        stale.Add(key);
                }

                for (var i = 0; i < stale.Count; i++)
                    _ = _summaries.Remove(stale[i]);
            }
        }

        result.Sort(static (left, right) =>
        {
            var byTime = right.LastAt.CompareTo(left.LastAt);

            return byTime != 0 ? byTime : string.CompareOrdinal(right.Id, left.Id);
        });

        return result;
    }

    private async Task<CachedRawSummary?> ReadRawSummaryAsync(string id, CancellationToken cancellationToken)
    {
        FileInfo info = new(data.Chats.FilePathOf(id));

        if (!info.Exists)
            return null;

        var ticks = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;
        (var clearEpoch, var itemEpoch) = data.Chats.EpochOf(id);

        lock (_summaryLock)
        {
            if (_summaries.TryGetValue(id, out CachedRawSummary? cached)
                && cached.LastWriteTicks == ticks
                && cached.Length == length
                && cached.ClearEpoch == clearEpoch
                && cached.ItemEpoch == itemEpoch)
            {
                return cached;
            }
        }

        Chat? chat;

        try
        {
            chat = await data.Chats.ReadAsync(id, cancellationToken).ConfigureAwait(false);
        }
        catch (DocumentFormatException)
        {
            return null;
        }

        if (chat is null)
            return null;

        (var postClearEpoch, var postItemEpoch) = data.Chats.EpochOf(id);
        ChatSummary summary = Summarize(id, chat, character: null);
        CachedRawSummary fresh = new(ticks, length, postClearEpoch, postItemEpoch, summary.Name, summary.Title, summary.CharacterId, summary.PersonaId, summary.ProfileId, summary.ProfileName, summary.LastAt, summary.LastText, summary.LastIsGreeting);

        lock (_summaryLock)
        {
            if (postClearEpoch == clearEpoch && postItemEpoch == itemEpoch)
                _summaries[id] = fresh;
        }

        return fresh;
    }

    public static ChatSummary Summarize(string id, Chat chat, Character? character, CharacterProfile? profile = null)
    {
        ArgumentNullException.ThrowIfNull(chat);

        ChatMessage? last = chat.Messages.Count == 0 ? null : chat.Messages[^1];
        DateTimeOffset lastAt = last is not null && chat.Created is DateTimeOffset created
            ? (last.At >= created ? last.At : created)
            : last?.At ?? chat.Created ?? DateTimeOffset.MinValue;
        var ownerName = profile?.Name ?? character?.Name ?? string.Empty;
        IReadOnlyList<string> ownerTags = profile?.Tags ?? character?.Tags ?? [];

        return new ChatSummary(
            id,
            chat.Name,
            chat.Title,
            chat.Character,
            chat.Persona,
            ownerName,
            ownerTags,
            lastAt,
            last?.Current.Text ?? string.Empty,
            last?.Greeting == true,
            chat.Profile,
            profile?.Name
        );
    }

    /// <summary>Starts a new chat for <paramref name="characterId"/> seeded with the character's non-empty greetings (including multi-role <c>/scene</c>, <c>/user</c>, <c>/char</c> scripts) as variants.</summary>
    public async Task<string?> StartAsync(string characterId, string? personaId, CancellationToken cancellationToken)
    {
        if (!Slug.IsValidId(characterId) || await data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) is not Character character)
            return null;

        DateTimeOffset now = time.GetUtcNow();
        List<ChatMessage> messages = BuildGreetingMessages(character.FirstMessages, now);
        Chat chat = new()
        {
            Name = $"{character.Name} {now.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}",
            Character = characterId,
            Persona = personaId,
            Created = now,
            Messages = messages
        };

        return await data.Chats.CreateAsync(chat, cancellationToken).ConfigureAwait(false);
    }

    private static List<ChatMessage> BuildGreetingMessages(IReadOnlyList<string> firstMessages, DateTimeOffset now)
    {
        List<ChatMessage> messages = [];
        List<IReadOnlyList<ChatDraftSegment>> greetings =
        [
            .. firstMessages
                .Select(static text => ChatComposer.Parse(text, MessageRole.Character))
                .Where(static segments => segments.Count > 0)
        ];

        if (greetings.Count == 0)
            return messages;

        MessageRole rootRole = greetings[0][0].Role;
        var mixedRoles = greetings.Any(segments => segments[0].Role != rootRole);
        List<MessageVariant> variants = [with(greetings.Count)];

        for (var i = 0; i < greetings.Count; i++)
        {
            IReadOnlyList<ChatDraftSegment> segments = greetings[i];
            List<ChatMessage>? tail = i > 0 && segments.Count > 1 ? ChatEditing.BuildGreetingTail(segments, now) : null;
            variants.Add(new MessageVariant
            {
                Text = segments[0].Text,
                Role = mixedRoles ? segments[0].Role : null,
                Tail = tail
            });
        }

        messages.Add(new ChatMessage
        {
            Id = NewMessageId(),
            Role = rootRole,
            Greeting = true,
            Variants = variants,
            At = now
        });

        if (greetings[0].Count > 1)
            messages.AddRange(ChatEditing.BuildGreetingTail(greetings[0], now));

        return messages;
    }

    /// <summary>Starts a new chat for saved <paramref name="profileId"/> seeded with its blueprint's non-empty greetings as variants.</summary>
    public async Task<string?> StartProfileAsync(string profileId, string? defaultPersonaId, CancellationToken cancellationToken)
    {
        if (!Slug.IsValidId(profileId) || await data.Profiles.ReadAsync(profileId, cancellationToken).ConfigureAwait(false) is not CharacterProfile profile)
            return null;

        (_, Blueprint? blueprint) = await BlueprintEngine.ResolveBlueprintAsync(data, profile.Blueprint, cancellationToken).ConfigureAwait(false);
        ResolvedChatBlueprint resolved = BlueprintEngine.ResolveProfile(blueprint, profile, profileId, profile.Name);
        var personaId = ResolvePersonaId(data, chat: null, resolved.Character, defaultPersonaId);
        DateTimeOffset now = time.GetUtcNow();
        IReadOnlyList<string> rawGreetings = blueprint?.FirstMessages ?? [];
        List<string> branchedGreetings = [with(rawGreetings.Count)];

        for (var i = 0; i < rawGreetings.Count; i++)
            branchedGreetings.Add(Macros.SelectBranches(rawGreetings[i], resolved.Macros));

        List<ChatMessage> messages = BuildGreetingMessages(branchedGreetings, now);
        Chat chat = new()
        {
            Name = $"{profile.Name} {now.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}",
            Persona = personaId,
            Profile = profileId,
            Created = now,
            Messages = messages
        };

        return await data.Chats.CreateAsync(chat, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Branches <paramref name="chat"/> up to <paramref name="messageId"/> into a new standalone chat document, copying its background and referenced media.</summary>
    public async Task<string?> BranchAsync(Chat chat, string messageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chat);

        if (!chat.Messages.Any(message => message.Id == messageId))
            return null;

        CharacterProfile? profile = chat.Profile is string profileId && Slug.IsValidId(profileId) ? await data.Profiles.ReadAsync(profileId, cancellationToken).ConfigureAwait(false) : null;
        Character? character = profile is null && chat.Character is string characterId && Slug.IsValidId(characterId) ? await data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) : null;
        DateTimeOffset now = time.GetUtcNow();
        var leadName = profile?.Name ?? character?.Name ?? chat.Name;
        var name = $"{leadName} {now.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
        Chat branched = ChatEditing.UpTo(chat, messageId) with { Name = name, Title = null, Background = null, Created = now };
        string? reservedId = null;

        try
        {
            return await data.Chats.CreateAsync(
                name,
                branchedId =>
                {
                    reservedId = branchedId;
                    var copiedBackground = ChatPictures.Copy(data, chat.Background, branchedId);
                    IReadOnlyList<ChatVisual> copiedVisuals = GalleryPictures.CopyReferencedChatMedia(data, branched.Visuals, branchedId);

                    return copiedBackground is not null || !ReferenceEquals(copiedVisuals, branched.Visuals)
                        ? branched with { Background = copiedBackground, Visuals = copiedVisuals }
                        : branched;
                },
                cancellationToken
            ).ConfigureAwait(false);
        }
        catch
        {
            if (reservedId is not null && !data.Chats.Exists(reservedId))
            {
                ChatPictures.Delete(data, reservedId);
                GalleryPictures.DeleteChatMedia(data, reservedId);
            }

            throw;
        }
    }

    public Task<Chat?> ReadAsync(string chatId, CancellationToken cancellationToken)
        => Slug.IsValidId(chatId) ? data.Chats.ReadAsync(chatId, cancellationToken) : Task.FromResult<Chat?>(null);

    public Task WriteAsync(string chatId, Chat chat, CancellationToken cancellationToken)
        => data.Chats.WriteAsync(chatId, chat, cancellationToken);

    /// <summary>Deletes a single chat by its id.</summary>
    public bool Delete(string chatId)
    {
        if (!Slug.IsValidId(chatId) || !data.Chats.Delete(chatId))
            return false;

        ChatPictures.Delete(data, chatId);
        GalleryPictures.DeleteChatMedia(data, chatId);
        return true;
    }

    /// <summary>Deletes the character and every chat with it: a chat without its character has no place in the list to be found by.</summary>
    public async Task<bool> DeleteCharacterAsync(string characterId, CancellationToken cancellationToken)
    {
        if (!Slug.IsValidId(characterId) || !data.Characters.Exists(characterId))
            return false;

        IReadOnlyList<ChatSummary> summaries = await ListAsync([], [], cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < summaries.Count; i++)
        {
            if (summaries[i].CharacterId == characterId)
                _ = Delete(summaries[i].Id);
        }

        return data.Characters.Delete(characterId);
    }

    /// <summary>Deletes a saved blueprint profile and every chat belonging to it.</summary>
    public async Task<bool> DeleteProfileAsync(string profileId, CancellationToken cancellationToken)
    {
        if (!Slug.IsValidId(profileId) || !data.Profiles.Exists(profileId))
            return false;

        IReadOnlyList<ChatSummary> summaries = await ListAsync([], [], cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < summaries.Count; i++)
        {
            if (summaries[i].ProfileId == profileId)
                _ = Delete(summaries[i].Id);
        }

        return data.Profiles.Delete(profileId);
    }

    /// <summary>Resolves the active persona id for <paramref name="chat"/> and <paramref name="character"/>: the chat's own, else the character's override, else <paramref name="defaultPersonaId"/>.</summary>
    public static string? ResolvePersonaId(DataFolder data, Chat? chat, Character? character, string? defaultPersonaId)
    {
        ArgumentNullException.ThrowIfNull(data);

        foreach (var candidate in (string?[])[chat?.Persona, character?.Persona, defaultPersonaId])
        {
            if (candidate is not null && Slug.IsValidId(candidate) && data.Personas.Exists(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>A message's id: sequential in time, so a chat's messages sort as they were written.</summary>
    public static string NewMessageId()
        => Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture);
}
