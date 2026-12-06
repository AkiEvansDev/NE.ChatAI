using System;
using System.Collections.Generic;
using System.Linq;

namespace NE.ChatAI.Chats;

/// <summary>Immutable operations over a chat's messages, variants, branch tails and generation history.</summary>
public static class ChatEditing
{
    /// <summary>Adds a message at the end, with the record of how it was made and the chat's seed after it.</summary>
    public static Chat Append(Chat chat, ChatMessage message, GenerationRecord? record, long? chatSeed)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(message);

        return chat with { Seed = chatSeed, Messages = [.. chat.Messages, message], Generations = Recorded(chat, record) };
    }

    private static IReadOnlyList<GenerationRecord> Recorded(Chat chat, GenerationRecord? record)
        => record is null ? chat.Generations : [.. chat.Generations, record];

    /// <summary>Switches <paramref name="messageId"/> to the variant at <paramref name="index"/>, swapping downstream messages with that variant's <see cref="MessageVariant.Tail"/>.</summary>
    public static Chat Choose(Chat chat, string messageId, int index)
    {
        ArgumentNullException.ThrowIfNull(chat);

        var at = IndexOf(chat.Messages, messageId);

        if (at < 0)
            return chat;

        ChatMessage message = chat.Messages[at];
        var shown = Shown(message);
        var chosen = Math.Clamp(index, 0, Math.Max(0, message.Variants.Count - 1));

        if (chosen == shown)
            return chat;

        List<MessageVariant> variants = [.. message.Variants];
        MessageRole nextRole = variants[chosen].Role ?? message.Role;
        IReadOnlyList<ChatMessage> tail = variants[chosen].Tail ?? [];

        variants[shown] = variants[shown] with
        {
            Role = nextRole != message.Role ? (variants[shown].Role ?? message.Role) : variants[shown].Role,
            Tail = After(chat, at)
        };
        variants[chosen] = variants[chosen] with { Tail = null };

        return chat with
        {
            Messages = [.. chat.Messages.Take(at), message with { Role = nextRole, Variants = variants, Chosen = chosen }, .. tail],
            Records = ChatRecords.PinVariantRecords(chat.Records, message.Id, shown),
            Visuals = ChatVisuals.PinVariantVisuals(chat.Visuals, message.Id, shown)
        };
    }

    /// <summary>Where the message stands among <paramref name="messages"/>; -1 for one they do not hold.</summary>
    public static int IndexOf(IReadOnlyList<ChatMessage> messages, string? messageId)
    {
        ArgumentNullException.ThrowIfNull(messages);

        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Id == messageId)
                return i;
        }

        return -1;
    }

    internal static int Shown(ChatMessage message)
        => Math.Clamp(message.Chosen, 0, Math.Max(0, message.Variants.Count - 1));

    private static List<ChatMessage>? After(Chat chat, int at)
        => at + 1 < chat.Messages.Count ? [.. chat.Messages.Skip(at + 1)] : null;

    /// <summary>Maps each message id in <paramref name="messages"/> to its zero-based position.</summary>
    public static Dictionary<string, int> IndexMap(IReadOnlyList<ChatMessage> messages)
    {
        Dictionary<string, int> map = new(messages.Count, StringComparer.Ordinal);

        for (var i = 0; i < messages.Count; i++)
            map[messages[i].Id] = i;

        return map;
    }

    internal static HashSet<string> CollectAllMessageIds(IReadOnlyList<ChatMessage> messages)
    {
        HashSet<string> ids = [with(StringComparer.Ordinal)];
        AddMessageIds(messages, ids);
        return ids;
    }

    private static void AddMessageIds(IReadOnlyList<ChatMessage> messages, HashSet<string> ids)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            ChatMessage message = messages[i];
            _ = ids.Add(message.Id);

            for (var j = 0; j < message.Variants.Count; j++)
            {
                if (message.Variants[j].Tail is { Count: > 0 } tail)
                    AddMessageIds(tail, ids);
            }
        }
    }

    internal static List<T> CopyPrefix<T>(IReadOnlyList<T> items, int count)
    {
        List<T> copy = [with(items.Count)];

        for (var i = 0; i < count; i++)
            copy.Add(items[i]);

        return copy;
    }

    /// <summary>Appends and selects <paramref name="variant"/> on <paramref name="messageId"/>, preserving the previous variant's downstream tail.</summary>
    public static Chat AddVariant(Chat chat, string messageId, MessageVariant variant, GenerationRecord? record)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(variant);

        var at = IndexOf(chat.Messages, messageId);

        if (at < 0)
            return chat;

        ChatMessage message = chat.Messages[at];
        var shown = Shown(message);
        List<MessageVariant> variants = [.. message.Variants];

        if (variants.Count > 0)
            variants[shown] = variants[shown] with { Tail = After(chat, at) };

        variants.Add(variant with { Tail = null });

        return chat with
        {
            Messages = [.. chat.Messages.Take(at), message with { Variants = variants, Chosen = variants.Count - 1 }],
            Records = variants.Count > 1 ? ChatRecords.PinVariantRecords(chat.Records, message.Id, shown) : chat.Records,
            Visuals = variants.Count > 1 ? ChatVisuals.PinVariantVisuals(chat.Visuals, message.Id, shown) : chat.Visuals,
            Generations = Recorded(chat, record)
        };
    }

    /// <summary>Appends and selects a multi-segment manual greeting variant on <c>Messages[0]</c>, storing the previous opening's tail.</summary>
    public static Chat AddGreetingVariant(Chat chat, IReadOnlyList<ChatDraftSegment> segments, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(segments);

        if (chat.Messages.Count == 0 || segments.Count == 0)
            return chat;

        ChatMessage root = chat.Messages[0];
        var shown = Shown(root);
        MessageRole nextRole = segments[0].Role;
        List<MessageVariant> variants = [.. root.Variants];
        var storeRoles = nextRole != root.Role || variants.Any(static v => v.Role is not null);

        if (variants.Count > 0)
        {
            variants[shown] = variants[shown] with
            {
                Role = storeRoles ? (variants[shown].Role ?? root.Role) : null,
                Tail = After(chat, 0)
            };
        }

        variants.Add(new MessageVariant
        {
            Text = segments[0].Text,
            Role = storeRoles ? nextRole : null
        });

        List<ChatMessage> tail = BuildGreetingTail(segments, at);

        return chat with
        {
            Messages = [root with { Role = nextRole, Greeting = true, Variants = variants, Chosen = variants.Count - 1 }, .. tail],
            Records = variants.Count > 1 ? ChatRecords.PinVariantRecords(chat.Records, root.Id, shown) : chat.Records,
            Visuals = variants.Count > 1 ? ChatVisuals.PinVariantVisuals(chat.Visuals, root.Id, shown) : chat.Visuals
        };
    }

    internal static List<ChatMessage> BuildGreetingTail(IReadOnlyList<ChatDraftSegment> segments, DateTimeOffset at)
    {
        List<ChatMessage> tail = [with(Math.Max(0, segments.Count - 1))];

        for (var i = 1; i < segments.Count; i++)
        {
            tail.Add(new ChatMessage
            {
                Id = ChatLibrary.NewMessageId(),
                Role = segments[i].Role,
                Greeting = true,
                Variants = [new MessageVariant { Text = segments[i].Text }],
                At = at
            });
        }

        return tail;
    }

    /// <summary>
    /// Returns the last message id when <paramref name="messages"/> still consists solely of an untouched opening greeting whose root has multiple variants;
    /// otherwise <c>null</c> so each message shows its own variants.
    /// </summary>
    public static string? GreetingSwipeHostId(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        if (messages.Count == 0 || messages[0].Variants.Count <= 1 || !IsRootGreeting(messages[0]))
            return null;

        for (var i = 1; i < messages.Count; i++)
        {
            ChatMessage message = messages[i];

            if (!message.Greeting || message.Variants.Count != 1 || message.Current.Generation is not null)
                return null;
        }

        return messages[^1].Id;
    }

    /// <summary>Whether <paramref name="firstMessage"/> is an ungenerated opening greeting at position 0.</summary>
    public static bool IsRootGreeting(ChatMessage firstMessage)
    {
        ArgumentNullException.ThrowIfNull(firstMessage);

        return firstMessage.Greeting || (firstMessage.Role == MessageRole.Character && firstMessage.Current.Generation is null && firstMessage.Current.Seed is null);
    }

    /// <summary>Puts a new variant in place of the one shown and drops the messages after the message: the message made again from there.</summary>
    public static Chat Remake(Chat chat, string messageId, MessageVariant variant, GenerationRecord? record)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(variant);

        var at = IndexOf(chat.Messages, messageId);

        if (at < 0)
            return chat;

        ChatMessage remade = WithCurrent(chat.Messages[at], variant with { Tail = null });
        IReadOnlyList<ChatMessage> after = [.. chat.Messages.Take(at), remade.Greeting ? remade with { Greeting = false } : remade];

        return chat with
        {
            Messages = after,
            Records = ChatRecords.OnRolledBack(chat.Messages, chat.Records, after, remadeAt: at),
            Visuals = ChatVisuals.OnRolledBack(chat.Messages, chat.Visuals, after, remadeAt: at),
            Generations = Recorded(chat, record)
        };
    }

    private static ChatMessage WithCurrent(ChatMessage message, MessageVariant variant)
    {
        if (message.Variants.Count == 0)
            return message with { Variants = [variant], Chosen = 0 };

        var chosen = Shown(message);

        return message with { Variants = [.. message.Variants.Select((kept, index) => index == chosen ? variant : kept)], Chosen = chosen };
    }

    /// <summary>Puts <paramref name="words"/> after the shown variant's own: the reply continued.</summary>
    public static Chat Extend(Chat chat, string messageId, string words, GenerationRecord? record)
    {
        ArgumentNullException.ThrowIfNull(words);

        Chat changed = Change(chat, messageId, message => WithCurrent(message, Extended(message.Current, words, record)));

        return ReferenceEquals(changed, chat) ? chat : changed with { Generations = Recorded(chat, record) };
    }

    private static Chat Change(Chat chat, string messageId, Func<ChatMessage, ChatMessage> change)
    {
        ArgumentNullException.ThrowIfNull(chat);

        var index = IndexOf(chat.Messages, messageId);

        if (index < 0)
            return chat;

        List<ChatMessage> messages = [.. chat.Messages];

        messages[index] = change(messages[index]);

        return chat with { Messages = messages };
    }

    private static MessageVariant Extended(MessageVariant current, string words, GenerationRecord? record)
    {
        // A reply stopped inside its thought had no spoken text yet; its continuation opens the speech without a leading blank.
        var text = current.Text.Length == 0 ? words.TrimStart() : current.Text + words;

        if (record is null)
            return current with { Text = text };

        return current.Generation is null
            ? current with { Text = text, Generation = record.Id }
            : current with { Text = text, Continuations = [.. current.Continuations ?? [], record.Id] };
    }

    /// <summary>Puts the reader's words in place of the shown variant's; its thought, seed and record stay with it.</summary>
    public static Chat Edit(Chat chat, string messageId, string text)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(text);

        var at = IndexOf(chat.Messages, messageId);

        if (at < 0 || string.Equals(chat.Messages[at].Current.Text, text, StringComparison.Ordinal))
            return chat;

        Chat changed = Change(chat, messageId, message => WithCurrent(message, message.Current with { Text = text }));

        return changed with { Records = ChatRecords.OnMessageEdited(chat.Messages, chat.Records, at) };
    }

    /// <summary>Removes <paramref name="messageId"/> while keeping later messages on the active timeline and preserving recorded generations.</summary>
    public static Chat Delete(Chat chat, string messageId)
    {
        ArgumentNullException.ThrowIfNull(chat);

        var at = IndexOf(chat.Messages, messageId);

        if (at < 0)
            return chat;

        IReadOnlyList<ChatMessage> after = [.. chat.Messages.Where(message => message.Id != messageId)];

        return chat with
        {
            Messages = after,
            Records = ChatRecords.OnMessageDeleted(chat.Messages, chat.Records, at, after),
            Visuals = ChatVisuals.OnMessageDeleted(chat.Messages, chat.Visuals, at, after)
        };
    }

    /// <summary>The chat up to and with a message, every message after it gone: what a branch into a new chat starts from.</summary>
    public static Chat UpTo(Chat chat, string messageId)
    {
        ArgumentNullException.ThrowIfNull(chat);

        var at = IndexOf(chat.Messages, messageId);

        if (at < 0)
            return chat;

        ChatMessage last = WithoutTails(chat.Messages[at]);
        IReadOnlyList<ChatMessage> kept = at == chat.Messages.Count - 1 && ReferenceEquals(last, chat.Messages[at])
            ? chat.Messages
            : [.. chat.Messages.Take(at), last];
        IReadOnlyList<ChatRecord> keptRecords = ChatRecords.OnBranchedUpTo(chat.Messages, chat.Records, at, kept);
        IReadOnlyList<ChatVisual> keptVisuals = ChatVisuals.OnBranchedUpTo(chat.Messages, chat.Visuals, at, kept);
        IReadOnlyList<GenerationRecord> keptGenerations = KeptGenerations(chat, at, kept, keptRecords, keptVisuals);

        return ReferenceEquals(kept, chat.Messages)
            && keptRecords.Count == chat.Records.Count
            && keptVisuals.Count == chat.Visuals.Count
            && keptGenerations.Count == chat.Generations.Count
            ? chat
            : chat with { Messages = kept, Records = keptRecords, Visuals = keptVisuals, Generations = keptGenerations };
    }

    private static ChatMessage WithoutTails(ChatMessage message)
    {
        if (message.Variants.All(static variant => variant.Tail is null))
            return message;

        return message with { Variants = [.. message.Variants.Select(static variant => variant.Tail is null ? variant : variant with { Tail = null })] };
    }

    private static IReadOnlyList<GenerationRecord> KeptGenerations(Chat chat, int at, IReadOnlyList<ChatMessage> kept, IReadOnlyList<ChatRecord> keptRecords, IReadOnlyList<ChatVisual> keptVisuals)
    {
        if (chat.Generations.Count == 0)
            return chat.Generations;

        HashSet<string> survivingMessageIds = CollectAllMessageIds(kept);
        HashSet<string> keptIds = [];
        CollectGenerations(kept, keptIds);

        HashSet<string> keptRecordIds = [];

        foreach (ChatRecord record in keptRecords)
        {
            _ = keptRecordIds.Add(record.Id);

            if (record.Generation is not null)
                _ = keptIds.Add(record.Generation);
        }

        HashSet<string> keptVisualIds = [];

        foreach (ChatVisual visual in keptVisuals)
        {
            _ = keptVisualIds.Add(visual.Id);

            if (visual.Generation is not null)
                _ = keptIds.Add(visual.Generation);
        }

        HashSet<string> droppedIds = [];
        DateTimeOffset earliestDropped = CollectDropped(chat, at, droppedIds);

        foreach (ChatRecord record in chat.Records)
        {
            if (!keptRecordIds.Contains(record.Id) && record.Generation is not null && !keptIds.Contains(record.Generation))
                _ = droppedIds.Add(record.Generation);
        }

        foreach (ChatVisual visual in chat.Visuals)
        {
            if (!keptVisualIds.Contains(visual.Id) && visual.Generation is not null && !keptIds.Contains(visual.Generation))
                _ = droppedIds.Add(visual.Generation);
        }

        foreach (GenerationRecord record in chat.Generations)
        {
            if (!keptIds.Contains(record.Id) && record.AnchorMessage is string anchor && !survivingMessageIds.Contains(anchor))
                _ = droppedIds.Add(record.Id);
        }

        var lastKeptIndex = -1;
        var firstDroppedIndex = chat.Generations.Count;

        for (var i = 0; i < chat.Generations.Count; i++)
        {
            GenerationRecord record = chat.Generations[i];

            if (keptIds.Contains(record.Id))
            {
                lastKeptIndex = i;
            }
            else if (droppedIds.Contains(record.Id))
            {
                if (i < firstDroppedIndex)
                    firstDroppedIndex = i;

                earliestDropped = Earlier(earliestDropped, record.Started);
            }
        }

        List<GenerationRecord> result = [with(chat.Generations.Count)];

        for (var i = 0; i < chat.Generations.Count; i++)
        {
            GenerationRecord record = chat.Generations[i];

            if (keptIds.Contains(record.Id))
                result.Add(record);
            else if (!droppedIds.Contains(record.Id) && i < firstDroppedIndex && KeptUnlinked(record, i, lastKeptIndex, earliestDropped))
                result.Add(record);
        }

        return result;
    }

    private static void CollectGenerations(IReadOnlyList<ChatMessage> messages, HashSet<string> ids)
    {
        foreach (ChatMessage message in messages)
        {
            foreach (MessageVariant variant in message.Variants)
            {
                if (variant.Generation is not null)
                    _ = ids.Add(variant.Generation);

                if (variant.Continuations is not null)
                {
                    foreach (var continuation in variant.Continuations)
                        _ = ids.Add(continuation);
                }

                if (variant.Tail is not null)
                    CollectGenerations(variant.Tail, ids);
            }
        }
    }

    private static DateTimeOffset CollectDropped(Chat chat, int at, HashSet<string> ids)
    {
        DateTimeOffset earliest = DateTimeOffset.MaxValue;

        foreach (MessageVariant variant in chat.Messages[at].Variants)
        {
            if (variant.Tail is not null)
            {
                CollectGenerations(variant.Tail, ids);
                earliest = Earlier(earliest, EarliestMessage(variant.Tail));
            }
        }

        for (var i = at + 1; i < chat.Messages.Count; i++)
        {
            ChatMessage message = chat.Messages[i];
            CollectGenerations([message], ids);
            earliest = Earlier(earliest, EarliestMessage([message]));
        }

        return earliest;
    }

    private static DateTimeOffset Earlier(DateTimeOffset current, DateTimeOffset candidate)
        => candidate > DateTimeOffset.MinValue && candidate < current ? candidate : current;

    private static DateTimeOffset EarliestMessage(IReadOnlyList<ChatMessage> messages)
    {
        DateTimeOffset earliest = DateTimeOffset.MaxValue;

        foreach (ChatMessage message in messages)
        {
            earliest = Earlier(earliest, message.At);

            foreach (MessageVariant variant in message.Variants)
            {
                if (variant.Tail is not null)
                    earliest = Earlier(earliest, EarliestMessage(variant.Tail));
            }
        }

        return earliest;
    }

    private static bool KeptUnlinked(GenerationRecord record, int index, int lastKeptIndex, DateTimeOffset earliestDropped)
        => earliestDropped < DateTimeOffset.MaxValue && record.Started > DateTimeOffset.MinValue
            ? record.Started < earliestDropped
            : index <= lastKeptIndex;

    /// <summary>Takes a message out of the chat with every message after it.</summary>
    public static Chat DeleteFrom(Chat chat, string messageId)
    {
        ArgumentNullException.ThrowIfNull(chat);

        var at = IndexOf(chat.Messages, messageId);

        if (at < 0)
            return chat;

        IReadOnlyList<ChatMessage> after = [.. chat.Messages.Take(at)];

        return chat with
        {
            Messages = after,
            Records = ChatRecords.OnRolledBack(chat.Messages, chat.Records, after),
            Visuals = ChatVisuals.OnRolledBack(chat.Messages, chat.Visuals, after)
        };
    }
}
