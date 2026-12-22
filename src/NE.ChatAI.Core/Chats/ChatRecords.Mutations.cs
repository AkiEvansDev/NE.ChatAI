using System;
using System.Collections.Generic;

namespace NE.ChatAI.Chats;

public static partial class ChatRecords
{
    /// <summary>Commits <paramref name="written"/> records and <paramref name="generations"/> onto <paramref name="chat"/>, keeping the current and one previous active-branch record per tag.</summary>
    public static Chat PutMany(Chat chat, IReadOnlyList<ChatRecord> written, IReadOnlyList<GenerationRecord> generations)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(written);
        ArgumentNullException.ThrowIfNull(generations);

        if (written.Count == 0 && generations.Count == 0)
            return chat;

        List<ChatRecord> records = [.. chat.Records];
        Dictionary<string, int>? indexById = written.Count > 0 ? ChatEditing.IndexMap(chat.Messages) : null;

        for (var i = 0; i < written.Count; i++)
        {
            ChatRecord incoming = NormalizeRecord(written[i], chat.Messages);

            if (incoming.Tag is string tag && indexById is not null && TryResolveActiveAnchor(incoming, indexById, chat.Messages, out var incomingAnchor, out _))
            {
                // Replace any active record of the same tag at the same anchor in place so re-runs do not evict the previous turn's backup.
                for (var j = records.Count - 1; j >= 0; j--)
                {
                    if (string.Equals(records[j].Tag, tag, StringComparison.Ordinal)
                        && TryResolveActiveAnchor(records[j], indexById, chat.Messages, out var existingAnchor, out _)
                        && existingAnchor == incomingAnchor)
                    {
                        records.RemoveAt(j);
                    }
                }

                records.Add(incoming);
                TrimActiveTagHistory(records, tag, indexById, chat.Messages);
            }
            else
            {
                records.Add(incoming);
            }
        }

        IReadOnlyList<GenerationRecord> allGenerations = generations.Count == 0 ? chat.Generations : [.. chat.Generations, .. generations];

        return chat with { Records = records, Generations = allGenerations };
    }

    private static ChatRecord NormalizeRecord(ChatRecord record, IReadOnlyList<ChatMessage> messages)
    {
        var trimmed = string.IsNullOrWhiteSpace(record.Tag) ? null : record.Tag.Trim();
        var text = record.Text.TrimEnd('\r', '\n');
        var thought = record.Thought?.TrimEnd('\r', '\n');
        var variant = record.Variant;

        if (variant is null && record.Replaces is not { Count: >= 2 } && record.After is string afterId)
        {
            var at = ChatEditing.IndexOf(messages, afterId);

            if (at >= 0)
                variant = ChatEditing.Shown(messages[at]);
        }

        return string.Equals(record.Tag, trimmed, StringComparison.Ordinal)
            && string.Equals(record.Text, text, StringComparison.Ordinal)
            && string.Equals(record.Thought, thought, StringComparison.Ordinal)
            && record.Variant == variant
            ? record
            : record with { Tag = trimmed, Text = text, Thought = thought, Variant = variant };
    }

    private static void TrimActiveTagHistory(List<ChatRecord> records, string tag, Dictionary<string, int> indexById, IReadOnlyList<ChatMessage> messages)
    {
        List<(int ListIndex, int Anchor, int Span, bool Stale)> active = [];

        for (var i = 0; i < records.Count; i++)
        {
            if (string.Equals(records[i].Tag, tag, StringComparison.Ordinal)
                && TryResolveActiveAnchor(records[i], indexById, messages, out var anchor, out var span))
            {
                active.Add((i, anchor, span, records[i].Stale));
            }
        }

        if (active.Count <= MaxActivePerTag)
            return;

        active.Sort(static (left, right) =>
        {
            var byAnchor = left.Anchor.CompareTo(right.Anchor);

            if (byAnchor != 0)
                return byAnchor;

            var bySpan = left.Span.CompareTo(right.Span);

            return bySpan != 0 ? bySpan : left.ListIndex.CompareTo(right.ListIndex);
        });

        // Keep the newest active record at active[^1]; among older backups, evict stale ones before valid backups.
        var backupCount = active.Count - 1;
        active.Sort(0, backupCount, Comparer<(int ListIndex, int Anchor, int Span, bool Stale)>.Create(static (left, right) =>
        {
            var byStale = right.Stale.CompareTo(left.Stale);

            if (byStale != 0)
                return byStale;

            var byAnchor = left.Anchor.CompareTo(right.Anchor);

            if (byAnchor != 0)
                return byAnchor;

            var bySpan = left.Span.CompareTo(right.Span);

            return bySpan != 0 ? bySpan : left.ListIndex.CompareTo(right.ListIndex);
        }));

        var removeCount = active.Count - MaxActivePerTag;
        List<int> removeIndices = [with(removeCount)];

        for (var i = 0; i < removeCount; i++)
            removeIndices.Add(active[i].ListIndex);

        removeIndices.Sort();

        for (var i = removeIndices.Count - 1; i >= 0; i--)
            records.RemoveAt(removeIndices[i]);
    }

    internal static IReadOnlyList<ChatRecord> PinVariantRecords(IReadOnlyList<ChatRecord> records, string messageId, int variant)
    {
        if (records.Count == 0)
            return records;

        List<ChatRecord>? changed = null;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];

            if (record.Replaces is { Count: >= 2 } || record.Variant is not null || !string.Equals(record.After, messageId, StringComparison.Ordinal))
                continue;

            changed ??= [.. records];
            changed[i] = record with { Variant = variant };
        }

        return changed ?? records;
    }

    /// <summary>Updates a record's text and marks it current again.</summary>
    public static Chat Edit(Chat chat, string recordId, string text)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(text);

        var index = IndexOfRecord(chat.Records, recordId);

        if (index < 0)
            return chat;

        List<ChatRecord> records = [.. chat.Records];
        records[index] = records[index] with { Text = text.TrimEnd('\r', '\n'), Stale = false };

        return chat with { Records = records };
    }

    private static int IndexOfRecord(IReadOnlyList<ChatRecord> records, string? recordId)
    {
        for (var i = 0; i < records.Count; i++)
        {
            if (records[i].Id == recordId)
                return i;
        }

        return -1;
    }

    /// <summary>Removes one record from the chat (along with any active-branch backups sharing its tag); its generation record stays, as the model call was made.</summary>
    public static Chat Delete(Chat chat, string recordId)
    {
        ArgumentNullException.ThrowIfNull(chat);

        var index = IndexOfRecord(chat.Records, recordId);

        if (index < 0)
            return chat;

        ChatRecord target = chat.Records[index];
        List<ChatRecord> records = [.. chat.Records];
        records.RemoveAt(index);

        if (target.Tag is string tag && chat.Messages.Count > 0)
        {
            Dictionary<string, int> indexById = ChatEditing.IndexMap(chat.Messages);

            if (TryResolveActiveAnchor(target, indexById, chat.Messages, out _, out _))
            {
                for (var i = records.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(records[i].Tag, tag, StringComparison.Ordinal)
                        && TryResolveActiveAnchor(records[i], indexById, chat.Messages, out _, out _))
                    {
                        records.RemoveAt(i);
                    }
                }
            }
        }

        return chat with { Records = records };
    }

    internal static IReadOnlyList<ChatRecord> OnMessageEdited(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, int editedAt)
    {
        if (records.Count == 0)
            return records;

        Dictionary<string, int> indexById = ChatEditing.IndexMap(messages);
        List<ChatRecord>? changed = null;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];

            if (record.Stale)
                continue;

            var hit = TryResolveRange(record, indexById, out var first, out var last)
                && first <= editedAt
                && editedAt <= last;

            if (!hit)
                continue;

            changed ??= [.. records];
            changed[i] = record with { Stale = true };
        }

        return changed ?? records;
    }

    internal static IReadOnlyList<ChatRecord> OnMessageDeleted(IReadOnlyList<ChatMessage> before, IReadOnlyList<ChatRecord> records, int deletedAt, IReadOnlyList<ChatMessage> after)
    {
        if (records.Count == 0)
            return records;

        if (after.Count == 0)
            return [];

        Dictionary<string, int> indexById = ChatEditing.IndexMap(before);
        HashSet<string> survivingIds = ChatEditing.CollectAllMessageIds(after);
        List<ChatRecord>? changed = null;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];

            if (TryResolveRange(record, indexById, out var first, out var last))
            {
                if (first <= deletedAt && deletedAt <= last)
                {
                    changed ??= ChatEditing.CopyPrefix(records, i);

                    if (first == last)
                        continue;

                    var shrunkLast = deletedAt == last ? last - 1 : last;

                    if (HasIntactRangeBackup(records, indexById, record.Tag, shrunkLast))
                        continue;

                    var nextAfter = ClampReplacementAfter(record.After, survivingIds, after);
                    changed.Add(deletedAt == first
                        ? record with { Replaces = [before[first + 1].Id, before[last].Id], After = nextAfter, Stale = true }
                        : deletedAt == last
                            ? record with { Replaces = [before[first].Id, before[last - 1].Id], After = nextAfter, Stale = true }
                            : record with { After = nextAfter, Stale = true });
                }
                else if (record.After is string repAfterId && !survivingIds.Contains(repAfterId))
                {
                    changed ??= ChatEditing.CopyPrefix(records, i);
                    changed.Add(record with { After = after[^1].Id });
                }
                else
                {
                    changed?.Add(record);
                }
            }
            else if (record.After is string afterId && indexById.TryGetValue(afterId, out var afterIndex) && afterIndex == deletedAt)
            {
                changed ??= ChatEditing.CopyPrefix(records, i);
            }
            else if (!ReferencesSurvive(record, survivingIds))
            {
                changed ??= ChatEditing.CopyPrefix(records, i);
            }
            else
            {
                changed?.Add(record);
            }
        }

        return changed ?? records;
    }

    private static bool HasIntactRangeBackup(IReadOnlyList<ChatRecord> records, Dictionary<string, int> indexById, string? tag, int maxLast)
    {
        if (tag is null || maxLast < 0)
            return false;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord candidate = records[i];

            if (!candidate.Stale
                && string.Equals(candidate.Tag, tag, StringComparison.Ordinal)
                && TryResolveRange(candidate, indexById, out _, out var candidateLast)
                && candidateLast <= maxLast)
            {
                return true;
            }
        }

        return false;
    }

    private static string? ClampReplacementAfter(string? afterId, HashSet<string> survivingIds, IReadOnlyList<ChatMessage> after)
        => afterId is null ? null : survivingIds.Contains(afterId) ? afterId : after[^1].Id;

    private static bool ReferencesSurvive(ChatRecord record, HashSet<string> survivingIds)
    {
        if (record.Replaces is { Count: >= 2 } range)
            return survivingIds.Contains(range[0]) && survivingIds.Contains(range[^1]);

        return record.After is string afterId && survivingIds.Contains(afterId);
    }

    /// <summary>Removes insertion records (<see cref="ChatRecord.After"/>) anchored at or after <paramref name="fromAt"/> when a message is refreshed or continued.</summary>
    public static IReadOnlyList<ChatRecord> DropInsertionsFrom(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, int fromAt)
        => DropInsertions(messages, records, fromAt, includeFollowing: true);

    internal static IReadOnlyList<ChatRecord> DropInsertionsAt(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, int at)
        => DropInsertions(messages, records, at, includeFollowing: false);

    private static IReadOnlyList<ChatRecord> DropInsertions(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, int at, bool includeFollowing)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(records);

        if (records.Count == 0 || at < 0 || at >= messages.Count)
            return records;

        Dictionary<string, int>? indexById = includeFollowing ? ChatEditing.IndexMap(messages) : null;
        var targetId = messages[at].Id;
        List<ChatRecord>? kept = null;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];
            var drop = record.Replaces is not { Count: >= 2 }
                && record.After is string afterId
                && (includeFollowing
                    ? indexById!.TryGetValue(afterId, out var afterIndex) && (afterIndex > at || (afterIndex == at && IsVariantActive(record, messages[at])))
                    : string.Equals(afterId, targetId, StringComparison.Ordinal) && IsVariantActive(record, messages[at]));

            if (drop)
                kept ??= ChatEditing.CopyPrefix(records, i);
            else
                kept?.Add(record);
        }

        return kept ?? records;
    }

    internal static IReadOnlyList<ChatRecord> OnRolledBack(IReadOnlyList<ChatMessage> before, IReadOnlyList<ChatRecord> records, IReadOnlyList<ChatMessage> after, int? remadeAt = null)
    {
        if (records.Count == 0)
            return records;

        if (after.Count == 0)
            return [];

        Dictionary<string, int> indexById = ChatEditing.IndexMap(before);
        HashSet<string> survivingIds = ChatEditing.CollectAllMessageIds(after);
        var keptCount = after.Count;
        var cutoff = remadeAt ?? keptCount;
        List<ChatRecord>? changed = null;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];

            if (TryResolveRange(record, indexById, out var first, out var last))
            {
                if (last < cutoff)
                {
                    if (record.After is string repAfterId && !survivingIds.Contains(repAfterId))
                    {
                        changed ??= ChatEditing.CopyPrefix(records, i);
                        changed.Add(record with { After = after[^1].Id });
                    }
                    else
                    {
                        changed?.Add(record);
                    }

                    continue;
                }

                changed ??= ChatEditing.CopyPrefix(records, i);

                if (first < keptCount && !HasIntactRangeBackup(records, indexById, record.Tag, cutoff - 1))
                    changed.Add(record with { Replaces = [before[first].Id, after[Math.Min(last, keptCount - 1)].Id], After = ClampReplacementAfter(record.After, survivingIds, after), Stale = true });
            }
            else if (record.After is string afterId && indexById.TryGetValue(afterId, out var afterIndex))
            {
                if (afterIndex < cutoff || (afterIndex == cutoff && remadeAt is int remade && !IsVariantActive(record, before[remade])))
                {
                    changed?.Add(record);
                    continue;
                }

                changed ??= ChatEditing.CopyPrefix(records, i);
            }
            else if (!ReferencesSurvive(record, survivingIds))
            {
                changed ??= ChatEditing.CopyPrefix(records, i);
            }
            else
            {
                changed?.Add(record);
            }
        }

        return changed ?? records;
    }

    internal static IReadOnlyList<ChatRecord> OnBranchedUpTo(IReadOnlyList<ChatMessage> before, IReadOnlyList<ChatRecord> records, int upToAt, IReadOnlyList<ChatMessage> after)
    {
        if (records.Count == 0 || after.Count == 0)
            return [];

        Dictionary<string, int> indexById = ChatEditing.IndexMap(before);
        HashSet<string> survivingIds = ChatEditing.CollectAllMessageIds(after);
        var lastKeptId = after[^1].Id;
        List<ChatRecord> kept = [with(records.Count)];

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];

            if (TryResolveRange(record, indexById, out var first, out var last))
            {
                if (first > upToAt)
                    continue;

                if (last <= upToAt)
                    kept.Add(record.After is string repAfterId && !survivingIds.Contains(repAfterId) ? record with { After = lastKeptId } : record);
                else if (!HasIntactRangeBackup(records, indexById, record.Tag, upToAt))
                    kept.Add(record with { Replaces = [before[first].Id, lastKeptId], After = record.After is null ? null : lastKeptId, Stale = true });
            }
            else if (record.After is string afterId && indexById.TryGetValue(afterId, out var afterIndex))
            {
                if (afterIndex <= upToAt)
                    kept.Add(record);
            }
            else if (ReferencesSurvive(record, survivingIds))
            {
                kept.Add(record);
            }
        }

        return kept;
    }
}
