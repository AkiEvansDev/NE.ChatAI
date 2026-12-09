using System;
using System.Collections.Generic;
using System.Globalization;
using NE.ChatAI.Prompts;
using NE.ChatAI.Samplers;

namespace NE.ChatAI.Chats;

/// <summary>What role a recorded generation played in the chat.</summary>
public enum GenerationCallKind
{
    Reply,
    Continuation,
    Impersonate,
    Auxiliary
}

/// <summary>One non-zero share of a context window: a prompt block or the reply itself.</summary>
public sealed record BlockShare(string Block, int Tokens);

/// <summary>One recorded model call prepared for turn-by-turn charts.</summary>
public sealed record GenerationCallSummary
{
    public required GenerationRecord Record { get; init; }

    public int Index { get; init; }

    public GenerationCallKind Kind { get; init; }

    public string? MessageId { get; init; }

    public required string Label { get; init; }

    public int PromptTokens { get; init; }

    public int ReplyTokens { get; init; }

    public int TotalTokens => PromptTokens + ReplyTokens;

    public double? PromptSeconds { get; init; }

    public double GenerationSeconds { get; init; }

    public double? TokensPerSecond { get; init; }

    public double? PromptTokensPerSecond { get; init; }
}

/// <summary>A message variant's primary generation and its continuations combined for the message's Info view.</summary>
public sealed record MessageGenerationSummary
{
    public required GenerationRecord Primary { get; init; }

    public IReadOnlyList<GenerationRecord> Continuations { get; init; } = [];

    public int ContextLength { get; init; }

    public IReadOnlyList<BlockShare> Shares { get; init; } = [];

    public int PromptTokenCount { get; init; }

    public int ReplyTokens { get; init; }

    public int TotalTokens => PromptTokenCount + ReplyTokens;

    public TokenCounts Counts { get; init; }

    public double? PromptSeconds { get; init; }

    public double? GenerationSeconds { get; init; }

    public double Seconds { get; init; }

    public double? TokensPerSecond { get; init; }

    public double? PromptTokensPerSecond { get; init; }

    public long? Seed { get; init; }

    public string? Model { get; init; }

    public string? Connection { get; init; }

    public GenerationSamplers? Samplers { get; init; }
}

/// <summary>
/// Selects and aggregates <see cref="GenerationRecord"/>s for the chat's charts and a message's Info dialog: either the calls along the
/// active branch (chosen variants, their continuations, and auxiliary scenario runs on that timeline) or every recorded call.
/// </summary>
public static class ChatStatistics
{
    public const string ReplyBlock = "reply";
    public const string ExtraBlock = "extra";
    public const string SystemPartBlock = "systemPart";
    public const string ChatBlock = "chat";

    /// <summary>Maximum x-axis bars shown at once in interval-overview or per-turn window mode.</summary>
    public const int MaxChartPoints = 24;

    private const double MinSpeedWindowSeconds = 0.01;
    private const double MinPromptSpeedWindowSeconds = 0.004;

    /// <summary>The prompt blocks in the order <see cref="PromptBuilder"/> assembles them.</summary>
    public static IReadOnlyList<string> OrderedPromptBlocks { get; } =
    [
        PromptBlocks.System,
        PromptBlocks.Description,
        PromptBlocks.Personality,
        PromptBlocks.Scenario,
        PromptBlocks.Persona,
        PromptBlocks.Lore,
        PromptBlocks.Examples,
        PromptBlocks.Story,
        PromptBlocks.AuthorsNote,
        PromptBlocks.History,
        PromptBlocks.PostHistory,
        PromptBlocks.Instruction,
        PromptBlocks.Impersonate,
        PromptBlocks.Opening
    ];

    private static readonly HashSet<string> KnownBlockSet = new(OrderedPromptBlocks, StringComparer.Ordinal);

    /// <summary>The calls in scope — the active branch's or all of them — numbered and measured for the charts.</summary>
    public static IReadOnlyList<GenerationCallSummary> SelectCalls(Chat chat, bool allCalls, bool includeAuxiliary = true)
    {
        ArgumentNullException.ThrowIfNull(chat);

        if (chat.Generations.Count == 0)
            return [];

        HashSet<string> activeMessageIds = [with(StringComparer.Ordinal)];
        HashSet<string> activeIds = [];
        HashSet<string> activeRecordIds = [];
        HashSet<string> inactiveRecordIds = [];
        HashSet<string> continuationIds = [];
        Dictionary<string, string> messageByGeneration = [with(StringComparer.Ordinal)];

        for (var i = 0; i < chat.Messages.Count; i++)
            _ = activeMessageIds.Add(chat.Messages[i].Id);

        CollectActive(chat.Messages, activeIds, messageByGeneration);
        CollectAll(chat.Messages, continuationIds, messageByGeneration);
        CollectRecordGenerations(chat.Messages, chat.Records, activeRecordIds, inactiveRecordIds, messageByGeneration);
        CollectVisualGenerations(chat.Messages, chat.Visuals, activeRecordIds, inactiveRecordIds, messageByGeneration);

        var lastMessageGenIndex = -1;

        for (var i = 0; i < chat.Generations.Count; i++)
        {
            if (messageByGeneration.ContainsKey(chat.Generations[i].Id))
                lastMessageGenIndex = i;
        }

        List<GenerationCallSummary> selected = [with(chat.Generations.Count)];
        var lastTurnActive = true;

        for (var i = 0; i < chat.Generations.Count; i++)
        {
            GenerationRecord record = chat.Generations[i];
            GenerationCallKind kind = KindOf(record, continuationIds);
            var include = allCalls;

            if (kind == GenerationCallKind.Auxiliary)
            {
                if (!allCalls && !includeAuxiliary)
                    continue;

                var anchorSurvives = record.AnchorMessage is null || activeMessageIds.Contains(record.AnchorMessage);
                include |= activeRecordIds.Contains(record.Id) || (!inactiveRecordIds.Contains(record.Id) && lastTurnActive && anchorSurvives);
            }
            else if (kind == GenerationCallKind.Impersonate && !messageByGeneration.ContainsKey(record.Id) && i > lastMessageGenIndex)
            {
                var anchorSurvives = record.AnchorMessage is null || activeMessageIds.Contains(record.AnchorMessage);
                include |= lastTurnActive && anchorSurvives;
            }
            else
            {
                var isActive = activeIds.Contains(record.Id);
                lastTurnActive = isActive;
                include |= isActive;
            }

            if (!include)
                continue;

            var index = selected.Count + 1;
            if (!messageByGeneration.TryGetValue(record.Id, out var messageId) && record.AnchorMessage is string anchor && activeMessageIds.Contains(anchor))
                messageId = anchor;

            selected.Add(SummarizeCall(record, index, kind, messageId));
        }

        return selected;
    }

    private static void CollectActive(IReadOnlyList<ChatMessage> messages, HashSet<string> activeIds, Dictionary<string, string> messageByGeneration)
    {
        foreach (ChatMessage message in messages)
        {
            MessageVariant current = message.Current;

            if (current.Generation is string generationId)
            {
                _ = activeIds.Add(generationId);
                messageByGeneration[generationId] = message.Id;
            }

            if (current.Continuations is { Count: > 0 } continuations)
            {
                foreach (var continuationId in continuations)
                {
                    _ = activeIds.Add(continuationId);
                    messageByGeneration[continuationId] = message.Id;
                }
            }
        }
    }

    private static void CollectAll(IReadOnlyList<ChatMessage> messages, HashSet<string> continuationIds, Dictionary<string, string> messageByGeneration)
    {
        foreach (ChatMessage message in messages)
        {
            foreach (MessageVariant variant in message.Variants)
            {
                if (variant.Generation is string generationId)
                    _ = messageByGeneration.TryAdd(generationId, message.Id);

                if (variant.Continuations is { Count: > 0 } continuations)
                {
                    foreach (var continuationId in continuations)
                    {
                        _ = continuationIds.Add(continuationId);
                        _ = messageByGeneration.TryAdd(continuationId, message.Id);
                    }
                }

                if (variant.Tail is { Count: > 0 } tail)
                    CollectAll(tail, continuationIds, messageByGeneration);
            }
        }
    }

    private static void CollectRecordGenerations(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatRecord> records, HashSet<string> activeIds, HashSet<string> inactiveIds, Dictionary<string, string> messageByGeneration)
    {
        foreach (ChatRecord record in records)
        {
            if (record.Generation is not string generationId)
                continue;

            if (ChatRecords.AnchorMessageId(record, messages) is string anchorId)
            {
                _ = activeIds.Add(generationId);
                _ = messageByGeneration.TryAdd(generationId, anchorId);
            }
            else
            {
                _ = inactiveIds.Add(generationId);
            }
        }
    }

    private static void CollectVisualGenerations(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ChatVisual> visuals, HashSet<string> activeIds, HashSet<string> inactiveIds, Dictionary<string, string> messageByGeneration)
    {
        foreach (ChatVisual visual in visuals)
        {
            if (visual.Generation is not string generationId)
                continue;

            if (ChatVisuals.IsActive(visual, messages))
            {
                _ = activeIds.Add(generationId);

                if (visual.After is string anchorId)
                    _ = messageByGeneration.TryAdd(generationId, anchorId);
            }
            else
            {
                _ = inactiveIds.Add(generationId);
            }
        }
    }

    private static GenerationCallKind KindOf(GenerationRecord record, HashSet<string> continuationIds)
    {
        if (continuationIds.Contains(record.Id))
            return GenerationCallKind.Continuation;

        if (string.Equals(record.Purpose, GenerationPurpose.Impersonate, StringComparison.Ordinal))
            return GenerationCallKind.Impersonate;

        return string.IsNullOrWhiteSpace(record.Purpose) || string.Equals(record.Purpose, GenerationPurpose.Reply, StringComparison.Ordinal)
            ? GenerationCallKind.Reply
            : GenerationCallKind.Auxiliary;
    }

    private static GenerationCallSummary SummarizeCall(GenerationRecord record, int index, GenerationCallKind kind, string? messageId)
    {
        var promptTokens = record.PromptTokenCount;
        var replyTokens = Math.Max(0, record.ReplyTokens);
        var seconds = Math.Max(0, record.Seconds);
        double? promptSeconds = record.PromptSeconds is double ttft && ttft >= 0 ? ttft : null;
        var generationSeconds = promptSeconds is double prompt ? Math.Max(0, seconds - prompt) : seconds;

        return new GenerationCallSummary
        {
            Record = record,
            Index = index,
            Kind = kind,
            MessageId = messageId,
            Label = FormatLabel(index, kind, record.Purpose, record.Counts),
            PromptTokens = promptTokens,
            ReplyTokens = replyTokens,
            PromptSeconds = promptSeconds,
            GenerationSeconds = generationSeconds,
            TokensPerSecond = ComputeSpeed(replyTokens, generationSeconds, MinSpeedWindowSeconds),
            PromptTokensPerSecond = promptSeconds is double knownPrompt ? ComputeSpeed(promptTokens, knownPrompt, MinPromptSpeedWindowSeconds) : null
        };
    }

    private static string FormatLabel(int index, GenerationCallKind kind, string purpose, TokenCounts counts)
    {
        var mark = kind switch
        {
            GenerationCallKind.Continuation => "+",
            GenerationCallKind.Impersonate => "*",
            _ => string.Empty
        };
        var approx = counts == TokenCounts.Approximate ? "~" : string.Empty;
        var head = string.Create(CultureInfo.InvariantCulture, $"#{index}{mark}{approx}");

        return kind == GenerationCallKind.Auxiliary && !string.IsNullOrWhiteSpace(purpose)
            ? $"{head} · {purpose.Trim()}"
            : head;
    }

    private static double? ComputeSpeed(int tokens, double seconds, double minSeconds)
        => tokens > 0 && seconds >= minSeconds ? tokens / seconds : null;

    /// <summary>Collapses <paramref name="calls"/> into at most <paramref name="maxIntervals"/> chronological buckets averaged per call; returns <paramref name="calls"/> unchanged when within the limit.</summary>
    public static IReadOnlyList<GenerationCallSummary> CollapseIntoIntervals(IReadOnlyList<GenerationCallSummary> calls, int maxIntervals = MaxChartPoints)
    {
        ArgumentNullException.ThrowIfNull(calls);

        var limit = Math.Max(2, maxIntervals);

        if (calls.Count <= limit)
            return calls;

        var step = (calls.Count + limit - 1) / limit;
        var bucketCount = (calls.Count + step - 1) / step;
        List<GenerationCallSummary> collapsed = [with(bucketCount)];

        for (var start = 0; start < calls.Count; start += step)
        {
            var end = Math.Min(calls.Count, start + step);
            collapsed.Add(end - start == 1 ? calls[start] : SummarizeInterval(calls, start, end));
        }

        return collapsed;
    }

    private static GenerationCallSummary SummarizeInterval(IReadOnlyList<GenerationCallSummary> calls, int start, int end)
    {
        var count = end - start;
        GenerationCallSummary first = calls[start];
        GenerationCallSummary last = calls[end - 1];
        Dictionary<string, long> blockSums = [with(StringComparer.Ordinal)];
        var replySum = 0L;
        var speedTokens = 0L;
        var speedSeconds = 0d;
        var promptSecondsSum = 0d;
        var promptSecondsCount = 0;
        var generationSecondsSum = 0d;
        var promptSpeedTokens = 0L;
        var promptSpeedSeconds = 0d;
        TokenCounts counts = TokenCounts.Exact;

        for (var i = start; i < end; i++)
        {
            GenerationCallSummary call = calls[i];
            replySum += call.ReplyTokens;
            generationSecondsSum += call.GenerationSeconds;

            if (call.Record.Counts == TokenCounts.Approximate)
                counts = TokenCounts.Approximate;

            if (call.TokensPerSecond is not null)
            {
                speedTokens += call.ReplyTokens;
                speedSeconds += call.GenerationSeconds;
            }

            if (call.PromptSeconds is double ttft)
            {
                promptSecondsSum += ttft;
                promptSecondsCount++;

                if (call.PromptTokensPerSecond is not null)
                {
                    promptSpeedTokens += call.PromptTokens;
                    promptSpeedSeconds += ttft;
                }
            }

            foreach (KeyValuePair<string, int> pair in call.Record.PromptTokens)
            {
                if (pair.Value > 0)
                    blockSums[pair.Key] = blockSums.GetValueOrDefault(pair.Key) + pair.Value;
            }
        }

        Dictionary<string, int> meanBlocks = new(blockSums.Count, StringComparer.Ordinal);
        var meanPromptTokens = 0;

        foreach (KeyValuePair<string, long> pair in blockSums)
        {
            var mean = (int)Math.Round(pair.Value / (double)count);

            if (mean > 0)
            {
                meanBlocks[pair.Key] = mean;
                meanPromptTokens += mean;
            }
        }

        var meanReply = (int)Math.Round(replySum / (double)count);
        double? meanPromptSeconds = promptSecondsCount > 0 ? promptSecondsSum / promptSecondsCount : null;
        var meanGenSeconds = generationSecondsSum / count;
        var label = string.Create(CultureInfo.InvariantCulture, $"#{first.Index}–#{last.Index}");
        GenerationRecord synthetic = new()
        {
            Id = string.Create(CultureInfo.InvariantCulture, $"interval-{first.Index}-{last.Index}"),
            Purpose = GenerationPurpose.Reply,
            Connection = last.Record.Connection,
            Model = last.Record.Model,
            ContextLength = last.Record.ContextLength,
            PromptTokens = meanBlocks,
            ReplyTokens = meanReply,
            Counts = counts,
            Started = first.Record.Started,
            PromptSeconds = meanPromptSeconds,
            Seconds = (meanPromptSeconds ?? 0) + meanGenSeconds
        };

        return new GenerationCallSummary
        {
            Record = synthetic,
            Index = first.Index,
            Kind = GenerationCallKind.Reply,
            Label = label,
            PromptTokens = meanPromptTokens,
            ReplyTokens = meanReply,
            PromptSeconds = meanPromptSeconds,
            GenerationSeconds = meanGenSeconds,
            TokensPerSecond = speedTokens > 0 && speedSeconds >= MinSpeedWindowSeconds ? speedTokens / speedSeconds : null,
            PromptTokensPerSecond = promptSpeedTokens > 0 && promptSpeedSeconds >= MinPromptSpeedWindowSeconds ? promptSpeedTokens / promptSpeedSeconds : null
        };
    }

    /// <summary>Whether <paramref name="message"/>'s shown variant links to a generation record present in <paramref name="chat"/>.</summary>
    public static bool HasGeneration(Chat chat, ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(message);

        if (message.Current.Generation is not string generationId)
            return false;

        foreach (GenerationRecord record in chat.Generations)
        {
            if (string.Equals(record.Id, generationId, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>The shown variant's generation and continuations combined, or <c>null</c> when the message has no recorded generation.</summary>
    public static MessageGenerationSummary? ForMessage(Chat chat, string messageId)
    {
        ArgumentNullException.ThrowIfNull(chat);

        var at = ChatEditing.IndexOf(chat.Messages, messageId);

        return at < 0 ? null : ForVariant(chat.Messages[at].Current, chat.Generations);
    }

    /// <summary>Aggregates <paramref name="variant"/>'s primary generation and continuations from <paramref name="generations"/> without allocating a lookup map.</summary>
    public static MessageGenerationSummary? ForVariant(MessageVariant variant, IReadOnlyList<GenerationRecord> generations)
    {
        ArgumentNullException.ThrowIfNull(variant);
        ArgumentNullException.ThrowIfNull(generations);

        if (variant.Generation is not string primaryId || FindGenerationById(generations, primaryId) is not GenerationRecord primary)
            return null;

        List<GenerationRecord> continuations = [];

        if (variant.Continuations is { Count: > 0 } ids)
        {
            for (var i = 0; i < ids.Count; i++)
            {
                if (FindGenerationById(generations, ids[i]) is GenerationRecord continuation)
                    continuations.Add(continuation);
            }
        }

        var promptTokens = primary.PromptTokenCount;
        var replyTokens = Math.Max(0, primary.ReplyTokens);
        TokenCounts counts = primary.Counts;
        var seconds = Math.Max(0, primary.Seconds);
        var allHavePromptSeconds = primary.PromptSeconds is >= 0;
        var totalPromptSeconds = primary.PromptSeconds ?? 0;
        var contextLength = primary.ContextLength;
        var model = primary.Model;

        foreach (GenerationRecord continuation in continuations)
        {
            replyTokens += Math.Max(0, continuation.ReplyTokens);

            if (continuation.Counts == TokenCounts.Approximate)
                counts = TokenCounts.Approximate;

            seconds += Math.Max(0, continuation.Seconds);

            if (continuation.PromptSeconds is double contPrompt && contPrompt >= 0)
                totalPromptSeconds += contPrompt;
            else
                allHavePromptSeconds = false;

            if (continuation.ContextLength > 0)
                contextLength = continuation.ContextLength;

            if (!string.IsNullOrWhiteSpace(continuation.Model))
                model = continuation.Model;
        }

        double? promptSeconds = allHavePromptSeconds ? totalPromptSeconds : null;
        double? generationSeconds = promptSeconds is double known ? Math.Max(0, seconds - known) : null;
        var decodeWindow = generationSeconds ?? seconds;

        return new MessageGenerationSummary
        {
            Primary = primary,
            Continuations = continuations,
            ContextLength = contextLength,
            Shares = SharesOf(primary.PromptTokens, replyTokens),
            PromptTokenCount = promptTokens,
            ReplyTokens = replyTokens,
            Counts = counts,
            PromptSeconds = promptSeconds,
            GenerationSeconds = generationSeconds,
            Seconds = seconds,
            TokensPerSecond = ComputeSpeed(replyTokens, decodeWindow, MinSpeedWindowSeconds),
            PromptTokensPerSecond = continuations.Count == 0 && primary.PromptSeconds is double firstPrompt && firstPrompt >= 0
                ? ComputeSpeed(promptTokens, firstPrompt, MinPromptSpeedWindowSeconds)
                : null,
            Seed = variant.Seed ?? primary.Samplers?.Seed,
            Model = model,
            Connection = primary.Connection,
            Samplers = primary.Samplers
        };
    }

    private static GenerationRecord? FindGenerationById(IReadOnlyList<GenerationRecord> generations, string id)
    {
        for (var i = generations.Count - 1; i >= 0; i--)
        {
            if (string.Equals(generations[i].Id, id, StringComparison.Ordinal))
                return generations[i];
        }

        return null;
    }

    /// <summary>The non-zero parts of a context window, in prompt order, followed by any extra keys and the reply.</summary>
    public static IReadOnlyList<BlockShare> SharesOf(IReadOnlyDictionary<string, int> promptTokens, int replyTokens)
    {
        ArgumentNullException.ThrowIfNull(promptTokens);

        List<BlockShare> shares = [];

        foreach (var block in OrderedPromptBlocks)
        {
            if (promptTokens.TryGetValue(block, out var tokens) && tokens > 0)
                shares.Add(new BlockShare(block, tokens));
        }

        var extra = 0;

        foreach (KeyValuePair<string, int> pair in promptTokens)
        {
            if (pair.Value > 0 && !KnownBlockSet.Contains(pair.Key))
                extra += pair.Value;
        }

        if (extra > 0)
            shares.Add(new BlockShare(ExtraBlock, extra));

        if (replyTokens > 0)
            shares.Add(new BlockShare(ReplyBlock, replyTokens));

        return shares;
    }

    /// <summary>The latest non-auxiliary dialogue call in <paramref name="calls"/>, or <see langword="null"/> when only auxiliary calls exist.</summary>
    public static GenerationCallSummary? LatestDialogueCall(IReadOnlyList<GenerationCallSummary> calls)
    {
        ArgumentNullException.ThrowIfNull(calls);

        for (var i = calls.Count - 1; i >= 0; i--)
        {
            if (calls[i].Kind != GenerationCallKind.Auxiliary)
                return calls[i];
        }

        return null;
    }

    /// <summary>The compact two-part chat breakdown: system/card context plus the dialogue (<c>history + reply</c>).</summary>
    public static IReadOnlyList<BlockShare> CompactChatSharesOf(IReadOnlyDictionary<string, int> promptTokens, int replyTokens)
    {
        ArgumentNullException.ThrowIfNull(promptTokens);

        List<BlockShare> shares = [];
        var systemPart = SystemPartTokens(promptTokens);
        var chat = HistoryTokens(promptTokens) + Math.Max(0, replyTokens);

        if (systemPart > 0)
            shares.Add(new BlockShare(SystemPartBlock, systemPart));

        if (chat > 0)
            shares.Add(new BlockShare(ChatBlock, chat));

        return shares;
    }

    /// <summary>The compact three-part message breakdown: system/card context, history, and reply.</summary>
    public static IReadOnlyList<BlockShare> CompactMessageSharesOf(IReadOnlyDictionary<string, int> promptTokens, int replyTokens)
    {
        ArgumentNullException.ThrowIfNull(promptTokens);

        List<BlockShare> shares = [];
        var systemPart = SystemPartTokens(promptTokens);
        var history = HistoryTokens(promptTokens);

        if (systemPart > 0)
            shares.Add(new BlockShare(SystemPartBlock, systemPart));

        if (history > 0)
            shares.Add(new BlockShare(PromptBlocks.History, history));

        if (replyTokens > 0)
            shares.Add(new BlockShare(ReplyBlock, replyTokens));

        return shares;
    }

    /// <summary>All prompt tokens outside <see cref="PromptBlocks.History"/>.</summary>
    public static int SystemPartTokens(IReadOnlyDictionary<string, int> promptTokens)
    {
        ArgumentNullException.ThrowIfNull(promptTokens);

        var total = 0;

        foreach (KeyValuePair<string, int> pair in promptTokens)
        {
            if (pair.Value > 0 && !string.Equals(pair.Key, PromptBlocks.History, StringComparison.Ordinal))
                total += pair.Value;
        }

        return total;
    }

    /// <summary>The token count of <see cref="PromptBlocks.History"/> in <paramref name="promptTokens"/>.</summary>
    public static int HistoryTokens(IReadOnlyDictionary<string, int> promptTokens)
    {
        ArgumentNullException.ThrowIfNull(promptTokens);

        return promptTokens.TryGetValue(PromptBlocks.History, out var tokens) && tokens > 0 ? tokens : 0;
    }
}
