using System;
using System.Collections.Generic;
using NE.ChatAI.Prompts;

namespace NE.ChatAI.Chats;

/// <summary>One turn in the history as the prompt sees it, remembering the first and last chat message ids it stands for.</summary>
public sealed record ChatProjectedTurn(PromptMessage Message, string FirstMessageId, string LastMessageId, string? RecordId = null);

/// <summary>A slice of chat history handed to a scenario, with the underlying message range a replacement record covers.</summary>
public sealed record ChatHistorySlice(IReadOnlyList<PromptMessage> Messages, string? FirstMessageId, string? LastMessageId);

/// <summary>Projects, slices and maintains <see cref="Chat.Records"/> across scenario commits, edits, variant swipes and rollbacks.</summary>
public static partial class ChatRecords
{
    /// <summary>How many active-branch records sharing a tag are kept across distinct anchors: the current one and one previous backup.</summary>
    public const int MaxActivePerTag = 2;

    /// <summary>The history as the main prompt sends it: active non-stale replacements substituted and insertions placed after their message.</summary>
    public static IReadOnlyList<PromptMessage> ProjectHistory(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records)
    {
        IReadOnlyList<ChatProjectedTurn> projected = Project(messages, records);
        List<PromptMessage> history = [with(projected.Count)];

        for (var i = 0; i < projected.Count; i++)
            history.Add(projected[i].Message);

        return history;
    }

    /// <summary>Projects <paramref name="messages"/> with every active non-stale record whose covered messages stand in <paramref name="messages"/>.</summary>
    public static IReadOnlyList<ChatProjectedTurn> Project(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records)
        => ProjectCore(messages, records, ignoreTagsFromAnchor: null, beforeAnchorId: null);

    private static List<ChatProjectedTurn> ProjectCore(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, IReadOnlySet<string>? ignoreTagsFromAnchor, string? beforeAnchorId)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(records);

        if (messages.Count == 0)
            return [];

        if (records.Count == 0)
            return RawTurns(messages);

        Dictionary<string, int> indexById = ChatEditing.IndexMap(messages);
        var cutoff = -1;
        var hasCutoff = ignoreTagsFromAnchor is { Count: > 0 } && beforeAnchorId is not null && indexById.TryGetValue(beforeAnchorId, out cutoff);
        IReadOnlyList<ChatRecord> effectiveRecords = hasCutoff ? FilterBeforeAnchor(records, indexById, messages, ignoreTagsFromAnchor!, cutoff) : records;

        if (effectiveRecords.Count == 0)
            return RawTurns(messages);

        Dictionary<string, (int Anchor, int Span, int RecordIndex)>? latestByTag = SelectLatestActiveByTag(effectiveRecords, indexById, messages);
        List<(int First, int Last, int Order, ChatRecord Record)> replacements = [];
        Dictionary<int, List<ChatRecord>> insertions = [];

        for (var i = 0; i < effectiveRecords.Count; i++)
        {
            ChatRecord record = effectiveRecords[i];

            if (record.Stale || record.Cleared)
                continue;

            if (record.Tag is string tag && latestByTag is not null && latestByTag.TryGetValue(tag, out (int Anchor, int Span, int RecordIndex) latest) && latest.RecordIndex != i)
                continue;

            if (TryResolveRange(record, indexById, out var first, out var last))
            {
                replacements.Add((first, last, i, record));
            }
            else if (record.After is string afterId
                && indexById.TryGetValue(afterId, out var afterIndex)
                && IsVariantActive(record, messages[afterIndex])
                && (!record.OneTurn || afterIndex == messages.Count - 1))
            {
                if (!insertions.TryGetValue(afterIndex, out List<ChatRecord>? list))
                    insertions[afterIndex] = list = [];

                list.Add(record);
            }
        }

        if (replacements.Count == 0 && insertions.Count == 0)
            return RawTurns(messages);

        replacements.Sort(static (left, right) =>
        {
            var byStart = left.First.CompareTo(right.First);

            if (byStart != 0)
                return byStart;

            var byEnd = right.Last.CompareTo(left.Last);

            return byEnd != 0 ? byEnd : right.Order.CompareTo(left.Order);
        });

        List<ChatProjectedTurn> turns = [with(messages.Count + insertions.Count)];
        var repCursor = 0;

        for (var i = 0; i < messages.Count; i++)
        {
            while (repCursor < replacements.Count && replacements[repCursor].First < i)
                repCursor++;

            if (repCursor < replacements.Count && replacements[repCursor].First == i)
            {
                (var first, var last, _, ChatRecord record) = replacements[repCursor];
                turns.Add(new ChatProjectedTurn(new PromptMessage(record.Role, FormatRecordText(record), record.Thought, ExpandMacros: true, Pinned: true), messages[first].Id, messages[last].Id, record.Id));

                // Preserve active insertions anchored anywhere inside the summarized span rather than dropping interior anchors.
                for (var k = first; k <= last; k++)
                    AppendInsertions(turns, insertions, k, messages[last].Id);

                i = last;
                continue;
            }

            ChatMessage message = messages[i];
            turns.Add(new ChatProjectedTurn(ToPromptMessage(message), message.Id, message.Id));
            AppendInsertions(turns, insertions, i, message.Id);
        }

        return turns;
    }

    private static List<ChatProjectedTurn> RawTurns(IReadOnlyList<ChatMessage> messages)
    {
        List<ChatProjectedTurn> turns = [with(messages.Count)];

        for (var i = 0; i < messages.Count; i++)
        {
            ChatMessage message = messages[i];
            turns.Add(new ChatProjectedTurn(ToPromptMessage(message), message.Id, message.Id));
        }

        return turns;
    }

    private static PromptMessage ToPromptMessage(ChatMessage message)
        => new(
            message.Role,
            message.Current.Text,
            message.Current.Thought,
            ExpandMacros: message.Greeting,
            Npc: message.IsNpc,
            Speaker: string.IsNullOrWhiteSpace(message.Speaker) ? null : message.Speaker.Trim()
        );

    private static IReadOnlyList<ChatRecord> FilterBeforeAnchor(IReadOnlyList<ChatRecord> records, Dictionary<string, int> indexById, IReadOnlyList<ChatMessage> messages, IReadOnlySet<string> ignoreTags, int cutoff)
    {
        List<ChatRecord>? filtered = null;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];
            var omit = record.Tag is string tag
                && ignoreTags.Contains(tag)
                && TryResolveActiveAnchor(record, indexById, messages, out var anchor, out _)
                && anchor >= cutoff;

            if (omit)
                filtered ??= ChatEditing.CopyPrefix(records, i);
            else
                filtered?.Add(record);
        }

        return filtered ?? records;
    }

    private static Dictionary<string, (int Anchor, int Span, int RecordIndex)>? SelectLatestActiveByTag(IReadOnlyList<ChatRecord> records, Dictionary<string, int> indexById, IReadOnlyList<ChatMessage> messages)
    {
        Dictionary<string, (int Anchor, int Span, int RecordIndex)>? bestByTag = null;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];

            // Include stale records so a stale latest tag suppresses older backups instead of resurrecting outdated context.
            if (record.Tag is not string tag
                || !TryResolveActiveAnchor(record, indexById, messages, out var anchor, out var span)
                || (record.OneTurn && record.Replaces is not { Count: >= 2 } && anchor != messages.Count - 1))
            {
                continue;
            }

            bestByTag ??= [with(StringComparer.Ordinal)];

            if (!bestByTag.TryGetValue(tag, out (int Anchor, int Span, int RecordIndex) current)
                || anchor > current.Anchor
                || (anchor == current.Anchor && span >= current.Span))
            {
                bestByTag[tag] = (anchor, span, i);
            }
        }

        return bestByTag;
    }

    private static bool TryResolveActiveAnchor(ChatRecord record, Dictionary<string, int> indexById, IReadOnlyList<ChatMessage> messages, out int anchorIndex, out int span)
    {
        if (TryResolveRange(record, indexById, out var first, out var last))
        {
            anchorIndex = record.After is string repAfterId && indexById.TryGetValue(repAfterId, out var repAfterIndex) && repAfterIndex >= last
                ? repAfterIndex
                : last;
            span = last - first;
            return true;
        }

        if (record.After is string afterId && indexById.TryGetValue(afterId, out var afterIndex) && IsVariantActive(record, messages[afterIndex]))
        {
            anchorIndex = afterIndex;
            span = 0;
            return true;
        }

        anchorIndex = -1;
        span = 0;
        return false;
    }

    private static bool TryResolveRange(ChatRecord record, Dictionary<string, int> indexById, out int first, out int last)
    {
        first = -1;
        last = -1;

        if (record.Replaces is not { Count: >= 2 } range)
            return false;

        return indexById.TryGetValue(range[0], out first)
            && indexById.TryGetValue(range[^1], out last)
            && first <= last;
    }

    private static bool IsVariantActive(ChatRecord record, ChatMessage message)
        => record.Variant is not int variant || ChatEditing.Shown(message) == variant;

    private static string FormatRecordText(ChatRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.Template))
            return record.Text;

        return record.Template.Contains("{0}", StringComparison.Ordinal)
            ? record.Template.Replace("{0}", record.Text, StringComparison.Ordinal)
            : $"{record.Template}\n{record.Text}";
    }

    private static void AppendInsertions(List<ChatProjectedTurn> turns, Dictionary<int, List<ChatRecord>> insertions, int index, string messageId)
    {
        if (!insertions.TryGetValue(index, out List<ChatRecord>? list))
            return;

        for (var i = 0; i < list.Count; i++)
        {
            ChatRecord record = list[i];
            turns.Add(new ChatProjectedTurn(new PromptMessage(record.Role, FormatRecordText(record), record.Thought, ExpandMacros: true), messageId, messageId, record.Id));
        }
    }

    /// <summary>Takes a slice of the projected (or raw) history: skipping <paramref name="skipStart"/> and <paramref name="skipEnd"/>, then keeping the last <paramref name="last"/> turns when positive.</summary>
    public static ChatHistorySlice Slice(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, int skipStart, int skipEnd, int last, bool raw, IReadOnlySet<string>? ignoreTagsFromAnchor = null, string? beforeAnchorId = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(records);

        List<ChatProjectedTurn> source = raw ? RawTurns(messages) : ProjectCore(messages, records, ignoreTagsFromAnchor, beforeAnchorId);
        var start = Math.Clamp(Math.Max(0, skipStart), 0, source.Count);
        var end = Math.Clamp(source.Count - Math.Max(0, skipEnd), start, source.Count);

        if (last > 0 && end - start > last)
            start = end - last;

        if (start >= end)
            return new ChatHistorySlice([], null, null);

        List<PromptMessage> sliced = [with(end - start)];

        for (var i = start; i < end; i++)
            sliced.Add(source[i].Message);

        return new ChatHistorySlice(sliced, source[start].FirstMessageId, source[end - 1].LastMessageId);
    }

    /// <summary>The message id in <paramref name="messages"/> under which <paramref name="record"/>'s folded block stands, or <c>null</c> when inactive.</summary>
    public static string? AnchorMessageId(ChatRecord record, IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(messages);

        if (record.Replaces is { Count: >= 2 } range)
        {
            var first = ChatEditing.IndexOf(messages, range[0]);
            var last = ChatEditing.IndexOf(messages, range[^1]);

            if (first < 0 || last < first)
                return null;

            if (record.After is string repAfterId)
            {
                var repAfter = ChatEditing.IndexOf(messages, repAfterId);

                if (repAfter >= last)
                    return repAfterId;
            }

            return range[^1];
        }

        if (record.After is string afterId)
        {
            var at = ChatEditing.IndexOf(messages, afterId);

            return at >= 0 && IsVariantActive(record, messages[at]) ? afterId : null;
        }

        return null;
    }

    /// <summary>The message id under which <paramref name="record"/> renders its folded block in the feed, or <c>null</c> when inactive or superseded.</summary>
    public static string? VisibleAnchorMessageId(ChatRecord record, IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(records);

        return messages.Count == 0 ? null : VisibleAnchorMessageId(record, messages, records, ChatEditing.IndexMap(messages));
    }

    /// <summary>Resolves <paramref name="record"/>'s visible anchor message id using a precomputed message index map.</summary>
    public static string? VisibleAnchorMessageId(ChatRecord record, IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, Dictionary<string, int> indexById)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(indexById);

        if (record.Cleared || !TryResolveActiveAnchor(record, indexById, messages, out var ownAnchor, out var ownSpan))
            return null;

        var anchorId = messages[ownAnchor].Id;

        if (record.Tag is not string tag)
            return anchorId;

        var passedSelf = false;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord other = records[i];

            if (ReferenceEquals(other, record) || other.Id == record.Id)
            {
                passedSelf = true;
                continue;
            }

            if (!string.Equals(other.Tag, tag, StringComparison.Ordinal)
                || !TryResolveActiveAnchor(other, indexById, messages, out var otherAnchor, out var otherSpan))
            {
                continue;
            }

            if (otherAnchor > ownAnchor
                || (otherAnchor == ownAnchor && (otherSpan > ownSpan || (otherSpan == ownSpan && passedSelf))))
            {
                return null;
            }
        }

        return anchorId;
    }

    /// <summary>Finds the active timeline's latest record carrying <paramref name="tag"/> (optionally strictly before <paramref name="beforeAnchorId"/>); <c>null</c> when none matches.</summary>
    public static ChatRecord? FindByTag(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, string? tag, string? beforeAnchorId = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(records);

        if (string.IsNullOrWhiteSpace(tag) || records.Count == 0 || messages.Count == 0)
            return null;

        var trimmed = tag.Trim();
        Dictionary<string, int> indexById = ChatEditing.IndexMap(messages);
        var cutoff = -1;
        var hasCutoff = beforeAnchorId is not null && indexById.TryGetValue(beforeAnchorId, out cutoff);
        ChatRecord? best = null;
        var bestAnchor = -1;
        var bestSpan = -1;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];

            if (!string.Equals(record.Tag, trimmed, StringComparison.Ordinal)
                || !TryResolveActiveAnchor(record, indexById, messages, out var anchorIndex, out var span))
            {
                continue;
            }

            if (hasCutoff && anchorIndex >= cutoff)
                continue;

            if (best is null || anchorIndex > bestAnchor || (anchorIndex == bestAnchor && span >= bestSpan))
            {
                best = record;
                bestAnchor = anchorIndex;
                bestSpan = span;
            }
        }

        return best is { Cleared: true } ? null : best;
    }

    /// <summary>Counts how many player-submitted turns (<see cref="MessageRole.User"/> or standalone <see cref="MessageRole.System"/> scene turns) stand along <paramref name="messages"/>.</summary>
    public static int CountUserTurns(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        return CountPlayerTurnsRange(messages, 0);
    }

    private static int CountPlayerTurnsRange(IReadOnlyList<ChatMessage> messages, int startIndex)
    {
        var count = 0;

        for (var i = Math.Max(0, startIndex); i < messages.Count; i++)
        {
            MessageRole role = messages[i].Role;

            if (role == MessageRole.User || (role == MessageRole.System && (i + 1 >= messages.Count || messages[i + 1].Role != MessageRole.User)))
                count++;
        }

        return count;
    }

    /// <summary>Counts user turns elapsed strictly after the latest active-branch record or visual written by <paramref name="scenarioId"/>; <see langword="null"/> when none exists.</summary>
    public static int? TurnsSinceScenarioOutput(Chat chat, string? scenarioId)
    {
        ArgumentNullException.ThrowIfNull(chat);

        if (string.IsNullOrWhiteSpace(scenarioId) || (chat.Records.Count == 0 && chat.Visuals.Count == 0))
            return null;

        var trimmed = scenarioId.Trim();
        Dictionary<string, int>? indexById = chat.Messages.Count > 0 ? ChatEditing.IndexMap(chat.Messages) : null;
        var latestAnchor = int.MinValue;

        if (indexById is not null)
        {
            for (var i = 0; i < chat.Records.Count; i++)
            {
                ChatRecord record = chat.Records[i];

                if (record.Stale
                    || !string.Equals(record.Scenario, trimmed, StringComparison.Ordinal)
                    || !TryResolveActiveAnchor(record, indexById, chat.Messages, out var anchorIndex, out _))
                {
                    continue;
                }

                if (anchorIndex > latestAnchor)
                    latestAnchor = anchorIndex;
            }
        }

        for (var i = 0; i < chat.Visuals.Count; i++)
        {
            ChatVisual visual = chat.Visuals[i];

            if (!string.Equals(visual.Scenario, trimmed, StringComparison.Ordinal))
                continue;

            if (visual.After is null)
            {
                if (-1 > latestAnchor)
                    latestAnchor = -1;
            }
            else if (indexById is not null
                && indexById.TryGetValue(visual.After, out var visualIndex)
                && ChatVisuals.IsActive(visual, chat.Messages)
                && visualIndex > latestAnchor)
            {
                latestAnchor = visualIndex;
            }
        }

        if (latestAnchor == int.MinValue)
            return null;

        return CountPlayerTurnsRange(chat.Messages, latestAnchor + 1);
    }

    /// <summary>Determines whether <paramref name="scenarioId"/> already has a non-stale active-branch record or visual anchored at <paramref name="messageId"/>.</summary>
    public static bool HasScenarioOutputAt(Chat chat, string? scenarioId, string? messageId)
    {
        ArgumentNullException.ThrowIfNull(chat);

        if (string.IsNullOrWhiteSpace(scenarioId) || string.IsNullOrWhiteSpace(messageId) || chat.Messages.Count == 0 || (chat.Records.Count == 0 && chat.Visuals.Count == 0))
            return false;

        var trimmed = scenarioId.Trim();
        Dictionary<string, int> indexById = ChatEditing.IndexMap(chat.Messages);

        if (!indexById.TryGetValue(messageId, out var targetAnchor))
            return false;

        for (var i = 0; i < chat.Records.Count; i++)
        {
            ChatRecord record = chat.Records[i];

            if (!record.Stale
                && string.Equals(record.Scenario, trimmed, StringComparison.Ordinal)
                && TryResolveActiveAnchor(record, indexById, chat.Messages, out var anchorIndex, out _)
                && anchorIndex == targetAnchor)
            {
                return true;
            }
        }

        for (var i = 0; i < chat.Visuals.Count; i++)
        {
            ChatVisual visual = chat.Visuals[i];

            if (string.Equals(visual.Scenario, trimmed, StringComparison.Ordinal)
                && string.Equals(visual.After, messageId, StringComparison.Ordinal)
                && ChatVisuals.IsActive(visual, chat.Messages))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Finds the latest active-branch record written by <paramref name="scenarioId"/> along <paramref name="messages"/>, or <c>null</c> when none stands on the branch.</summary>
    public static ChatRecord? LatestScenarioRecord(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, string? scenarioId)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(records);

        if (string.IsNullOrWhiteSpace(scenarioId) || records.Count == 0 || messages.Count == 0)
            return null;

        var trimmed = scenarioId.Trim();
        Dictionary<string, int> indexById = ChatEditing.IndexMap(messages);
        ChatRecord? best = null;
        var bestAnchor = -1;
        var bestSpan = -1;

        for (var i = 0; i < records.Count; i++)
        {
            ChatRecord record = records[i];

            if (record.Stale
                || !string.Equals(record.Scenario, trimmed, StringComparison.Ordinal)
                || !TryResolveActiveAnchor(record, indexById, messages, out var anchorIndex, out var span))
            {
                continue;
            }

            if (best is null || anchorIndex > bestAnchor || (anchorIndex == bestAnchor && span >= bestSpan))
            {
                best = record;
                bestAnchor = anchorIndex;
                bestSpan = span;
            }
        }

        return best is { Cleared: true } ? null : best;
    }
}
