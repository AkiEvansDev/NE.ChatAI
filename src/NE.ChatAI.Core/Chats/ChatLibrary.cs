using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Chats;

/// <summary>A chat as a list shows it: its name, optional custom title, character, persona override, character's tags, and last message.</summary>
public sealed record ChatSummary(string Id, string Name, string? Title, string? CharacterId, string? PersonaId, string CharacterName, IReadOnlyList<string> Tags, DateTimeOffset LastAt, string LastText, bool LastIsGreeting = false);

/// <summary>The chats in the data folder: listed newest first, started with a character, and their messages kept.</summary>
public sealed class ChatLibrary(DataFolder data, TimeProvider time)
{
    private sealed record CachedRawSummary(long LastWriteTicks, long Length, long ClearEpoch, long ItemEpoch, string Name, string? Title, string? CharacterId, string? PersonaId, DateTimeOffset LastAt, string LastText, bool LastIsGreeting);

    private readonly Lock _summaryLock = new();
    private readonly Dictionary<string, CachedRawSummary> _summaries = [with(StringComparer.Ordinal)];

    /// <summary>Every chat, the one last written to first, with its character's name and tags.</summary>
    public async Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken cancellationToken)
        => await ListAsync((await data.Characters.ListAsync(cancellationToken).ConfigureAwait(false)).Items, cancellationToken).ConfigureAwait(false);

    /// <summary>Every chat, the one last written to first, paired with an already-read character list.</summary>
    public async Task<IReadOnlyList<ChatSummary>> ListAsync(IReadOnlyList<StoredDocument<Character>> characters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(characters);

        Dictionary<string, Character> byId = characters.ToDictionary(static stored => stored.Id, static stored => stored.Document, StringComparer.Ordinal);
        List<ChatSummary> result = [];
        HashSet<string> seen = [with(StringComparer.Ordinal)];

        foreach (var id in data.Chats.ListIds())
        {
            _ = seen.Add(id);
            CachedRawSummary? raw = await ReadRawSummaryAsync(id, cancellationToken).ConfigureAwait(false);

            if (raw is null)
                continue;

            Character? character = raw.CharacterId is string charId ? byId.GetValueOrDefault(charId) : null;
            result.Add(new ChatSummary(id, raw.Name, raw.Title, raw.CharacterId, raw.PersonaId, character?.Name ?? string.Empty, character?.Tags ?? [], raw.LastAt, raw.LastText, raw.LastIsGreeting));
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
        CachedRawSummary fresh = new(ticks, length, postClearEpoch, postItemEpoch, summary.Name, summary.Title, summary.CharacterId, summary.PersonaId, summary.LastAt, summary.LastText, summary.LastIsGreeting);

        lock (_summaryLock)
        {
            if (postClearEpoch == clearEpoch && postItemEpoch == itemEpoch)
                _summaries[id] = fresh;
        }

        return fresh;
    }

    public static ChatSummary Summarize(string id, Chat chat, Character? character)
    {
        ArgumentNullException.ThrowIfNull(chat);

        ChatMessage? last = chat.Messages.Count == 0 ? null : chat.Messages[^1];
        DateTimeOffset lastAt = last is not null && chat.Created is DateTimeOffset created
            ? (last.At >= created ? last.At : created)
            : last?.At ?? chat.Created ?? DateTimeOffset.MinValue;

        return new ChatSummary(
            id,
            chat.Name,
            chat.Title,
            chat.Character,
            chat.Persona,
            character?.Name ?? string.Empty,
            character?.Tags ?? [],
            lastAt,
            last?.Current.Text ?? string.Empty,
            last?.Greeting == true
        );
    }

    /// <summary>Starts a new chat for <paramref name="characterId"/> seeded with the character's non-empty greetings (including multi-role <c>/scene</c>, <c>/user</c>, <c>/char</c> scripts) as variants.</summary>
    public async Task<string?> StartAsync(string characterId, string? personaId, CancellationToken cancellationToken)
    {
        if (!Slug.IsValidId(characterId) || await data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) is not Character character)
            return null;

        DateTimeOffset now = time.GetUtcNow();
        List<ChatMessage> messages = [];
        List<IReadOnlyList<ChatDraftSegment>> greetings =
        [
            .. character.FirstMessages
                .Select(static text => ChatComposer.Parse(text, MessageRole.Character))
                .Where(static segments => segments.Count > 0)
        ];

        if (greetings.Count > 0)
        {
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
        }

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

    /// <summary>Branches <paramref name="chat"/> up to <paramref name="messageId"/> into a new standalone chat document, copying its background and referenced media.</summary>
    public async Task<string?> BranchAsync(Chat chat, string messageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chat);

        if (!chat.Messages.Any(message => message.Id == messageId))
            return null;

        Character? character = chat.Character is string characterId && Slug.IsValidId(characterId) ? await data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) : null;
        DateTimeOffset now = time.GetUtcNow();
        var name = $"{character?.Name ?? chat.Name} {now.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
        Chat branched = ChatEditing.UpTo(chat, messageId) with { Name = name, Title = null, Background = null, Created = now };
        var branchedId = await data.Chats.CreateAsync(branched, cancellationToken).ConfigureAwait(false);
        var copiedBackground = ChatPictures.Copy(data, chat.Background, branchedId);
        IReadOnlyList<ChatVisual> copiedVisuals = GalleryPictures.CopyReferencedChatMedia(data, branched.Visuals, branchedId);

        if (copiedBackground is not null || !ReferenceEquals(copiedVisuals, branched.Visuals))
            await data.Chats.WriteAsync(branchedId, branched with { Background = copiedBackground, Visuals = copiedVisuals }, cancellationToken).ConfigureAwait(false);

        return branchedId;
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

        IReadOnlyList<ChatSummary> summaries = await ListAsync([], cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < summaries.Count; i++)
        {
            if (summaries[i].CharacterId == characterId)
                _ = Delete(summaries[i].Id);
        }

        return data.Characters.Delete(characterId);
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
