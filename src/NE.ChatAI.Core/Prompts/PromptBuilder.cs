using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;

namespace NE.ChatAI.Prompts;

/// <summary>A message of the history as the prompt reads it: who wrote it, its words, the thought before them, whether macros expand, whether replacement summaries stay pinned ahead of head trimming, and optional side-character routing.</summary>
public sealed record PromptMessage(MessageRole Role, string Text, string? Thought = null, bool ExpandMacros = false, bool Pinned = false, bool Npc = false, string? Speaker = null);

/// <summary>One logical turn of an assembled prompt: its role, the block it counts under, its words, and who speaks it.</summary>
public sealed record PromptTurn(PromptRole Role, string Block, string Text, string? Speaker = null);

/// <summary>Model-independent inputs for assembling a chat, impersonation or scenario prompt.</summary>
public sealed record PromptSpec
{
    /// <summary>The system prompt's words, <c>{{system}}</c> in the story string; a character's own wraps them as <c>{{original}}</c>.</summary>
    public string SystemPrompt { get; init; } = string.Empty;

    public PromptPreset Prompt { get; init; } = new();

    public Character? Character { get; init; }

    public Persona? Persona { get; init; }

    /// <summary>The character's name, <c>{{char}}</c>; falls back to <see cref="Character"/> when empty.</summary>
    public string CharacterName { get; init; } = string.Empty;

    /// <summary>The reader's name, <c>{{user}}</c>; falls back to <see cref="Persona"/> when empty.</summary>
    public string UserName { get; init; } = string.Empty;

    /// <summary>Additional macro values (<c>{{card}}</c>, <c>{{blueprint}}</c>, category keys) merged beneath <c>{{char}}</c> and <c>{{user}}</c>.</summary>
    public IReadOnlyDictionary<string, string>? ExtraMacros { get; init; }

    /// <summary>The articles of the world the chat is played in (<see cref="WorldInfo"/>).</summary>
    public IReadOnlyList<WorldArticle> Lore { get; init; } = [];

    /// <summary>The author's notes in order — the global one, the character's, the chat's — added together.</summary>
    public IReadOnlyList<string?> AuthorsNotes { get; init; } = [];

    /// <summary>Where the notes stand in the history: the global note's setting.</summary>
    public AuthorsNotePlacement NotePlacement { get; init; } = new();

    public IReadOnlyList<PromptMessage> History { get; init; } = [];

    /// <summary>An optional trailing turn placed right before the reply's opening — a scenario's instruction or an impersonation cue.</summary>
    public PromptTurn? Instruction { get; init; }

    /// <summary>Who speaks the reply's opening turn; <c>null</c> defaults to the character's name.</summary>
    public string? ReplySpeaker { get; init; }

    /// <summary>Role of the reply's opening or continuation turn in chat-completion mode; defaults to <see cref="PromptRole.Model"/>.</summary>
    public PromptRole ReplyRole { get; init; } = PromptRole.Model;

    /// <summary>A reply being continued, its words so far: the reply's turn opens with them, and the model goes on from there.</summary>
    public string? Continuation { get; init; }

    /// <summary>Separates the rendered text opening from the main chat prompt so KV-cache slot managers swap slots instead of truncating the main chat cache.</summary>
    public bool IsolateTextPrefix { get; init; }
}

/// <summary>The names the prompt's blocks are counted under — what the charts show.</summary>
public static class PromptBlocks
{
    public const string System = "system";
    public const string Description = "description";
    public const string Personality = "personality";
    public const string Scenario = "scenario";
    public const string Persona = "persona";
    public const string Lore = "lore";
    public const string Examples = "examples";

    /// <summary>The story string's own words and the turn markers around it — what is left of the top once its macros are counted.</summary>
    public const string Story = "story";

    public const string AuthorsNote = "authorsNote";
    public const string History = "history";
    public const string Instruction = "instruction";
    public const string Impersonate = "impersonate";

    /// <summary>The opening of the reply's turn.</summary>
    public const string Opening = "opening";
}

/// <summary>A prompt made: its rendered text (empty without a <see cref="ModelFormat"/>), its logical turns, its tokens by block and in all, and how much of the history it could hold.</summary>
public sealed record BuiltPrompt(string Text, IReadOnlyList<PromptTurn> Turns, IReadOnlyDictionary<string, int> Blocks, int Tokens, int MessagesSent, int MessagesDropped, TokenCounts Counts);

/// <summary>Builds a <see cref="PromptSpec"/> into counted blocks, logical turns and formatted text trimmed to fit the context window.</summary>
public static class PromptBuilder
{
    private const string ExampleStart = "<START>";

    private static readonly Dictionary<string, string> BlockOfMacro = new(StringComparer.OrdinalIgnoreCase)
    {
        ["system"] = PromptBlocks.System,
        ["description"] = PromptBlocks.Description,
        ["personality"] = PromptBlocks.Personality,
        ["scenario"] = PromptBlocks.Scenario,
        ["persona"] = PromptBlocks.Persona,
        ["wiBefore"] = PromptBlocks.Lore,
        ["wiAfter"] = PromptBlocks.Lore,
        ["loreBefore"] = PromptBlocks.Lore,
        ["loreAfter"] = PromptBlocks.Lore,
        ["mesExamples"] = PromptBlocks.Examples,
        ["mesExamplesRaw"] = PromptBlocks.Examples
    };

    /// <summary>Assembles <paramref name="spec"/> within the trimmed context budget and counts each block through <paramref name="counter"/>.</summary>
    public static async Task<BuiltPrompt> BuildAsync(PromptSpec spec, ModelFormat? format, int contextLength, int replyLength, ITokenCounter counter, CancellationToken cancellationToken, int trimPercent = 100, int trimBatch = 1)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(counter);

        var characterName = spec.CharacterName.Length > 0 ? spec.CharacterName : spec.Character?.Name ?? string.Empty;
        var userName = spec.UserName.Length > 0 ? spec.UserName : spec.Persona?.Name ?? string.Empty;
        var replySpeaker = spec.ReplySpeaker ?? characterName;
        var customReplySpeaker = !string.IsNullOrEmpty(spec.ReplySpeaker) && !string.Equals(spec.ReplySpeaker, characterName, StringComparison.Ordinal);
        Dictionary<string, string> names = BuildNames(characterName, userName, spec.ExtraMacros);
        var separator = RenderMultiline(spec.Prompt.ExampleSeparator, names);
        Dictionary<string, string> values = Values(spec, names, separator);
        Dictionary<string, StringBuilder> contributions = [with(StringComparer.Ordinal)];

        var story = Macros.Render(spec.Prompt.StoryString, values, (macro, value) => Contribute(contributions, macro, value));
        var examplesInStory = contributions.ContainsKey(PromptBlocks.Examples);
        var appendedExamples = !examplesInStory && values["mesExamples"].Length > 0
            ? (separator.Length > 0 ? $"{separator}\n{values["mesExamples"]}" : values["mesExamples"])
            : string.Empty;
        var top = Top(spec, names, story, appendedExamples);

        if (appendedExamples.Length > 0)
            Contribute(contributions, "mesExamples", appendedExamples);

        var historyLore = LoreText(spec, LorePosition.InHistory, names);
        var notes = Notes(spec, names);
        PromptTurn? instruction = RenderInstruction(spec.Instruction, names, spec.ReplySpeaker, spec.Continuation);
        ModelFormat? effectiveFormat = format is not null && spec.Prompt.IncludeNames && format.NamesBehavior != NamesBehavior.Always
            ? format with { NamesBehavior = NamesBehavior.Always }
            : format;
        var includeNames = spec.Prompt.IncludeNames || effectiveFormat?.NamesBehavior == NamesBehavior.Always;
        PromptTurn? formattedInstruction = instruction is null ? null : instruction with { Text = TurnText(includeNames, instruction.Role, instruction.Text, instruction.Speaker) };

        var isolate = spec.IsolateTextPrefix && effectiveFormat is not null;
        var isolatedTop = isolate && top.Length > 0 ? $"\n{top}" : top;
        var system = effectiveFormat is null ? isolatedTop : effectiveFormat.SystemText(isolatedTop);
        var topTurn = system.Length == 0 ? string.Empty : effectiveFormat is null ? system : effectiveFormat.Turn(PromptRole.System, system);
        var loreTurn = historyLore.Length == 0 ? string.Empty : effectiveFormat is null ? historyLore : effectiveFormat.Turn(PromptRole.System, historyLore);
        var noteTurn = notes.Length == 0 ? string.Empty : effectiveFormat is null ? notes : effectiveFormat.Turn(spec.NotePlacement.Role, notes);
        var instructionTurn = formattedInstruction is null ? string.Empty : effectiveFormat is null ? formattedInstruction.Text : effectiveFormat.Turn(formattedInstruction.Role, formattedInstruction.Text);

        var includeReplySpeaker = includeNames || (customReplySpeaker && (effectiveFormat is null || effectiveFormat.NamesBehavior != NamesBehavior.None));
        var continuationTurn = spec.Continuation is { Length: > 0 } continuationWords
            ? TurnText(includeReplySpeaker, spec.ReplyRole, continuationWords, replySpeaker)
            : string.Empty;
        var bareOpening = effectiveFormat is null ? string.Empty : effectiveFormat.Opening(replySpeaker, customReplySpeaker);
        var opening = effectiveFormat is null
            ? continuationTurn
            : spec.Continuation is string words ? effectiveFormat.Continuing(replySpeaker, words, customReplySpeaker) : bareOpening;

        Dictionary<string, int> blocks = [with(StringComparer.Ordinal)];
        var topTokens = await counter.CountAsync(topTurn, cancellationToken).ConfigureAwait(false);
        var loreTokens = await counter.CountAsync(loreTurn, cancellationToken).ConfigureAwait(false);
        var noteTokens = await counter.CountAsync(noteTurn, cancellationToken).ConfigureAwait(false);
        var instructionTokens = await counter.CountAsync(instructionTurn, cancellationToken).ConfigureAwait(false);
        var openingTokens = await counter.CountAsync(opening, cancellationToken).ConfigureAwait(false);
        var bareOpeningTokens = effectiveFormat is null ? 0 : spec.Continuation is null ? openingTokens : await counter.CountAsync(bareOpening, cancellationToken).ConfigureAwait(false);
        // A continuation puts the message's words so far into the opening turn, yet those words belong to history on the chart.
        var continuationTokens = Math.Max(0, openingTokens - bareOpeningTokens);
        var openingMarkerTokens = Math.Min(openingTokens, bareOpeningTokens);

        var clampedPercent = Math.Clamp(trimPercent, 10, 100);
        var promptCeiling = Math.Min(contextLength - replyLength, (int)((long)contextLength * clampedPercent / 100));
        var room = promptCeiling - topTokens - loreTokens - noteTokens - instructionTokens - openingTokens;
        (List<KeptMessage> kept, var historyTokens) = await SelectHistoryAsync(spec, effectiveFormat, includeNames, characterName, userName, names, room, Math.Clamp(trimBatch, 1, 256), counter, cancellationToken).ConfigureAwait(false);

        var noteAt = NoteInsertionIndex(kept.Count, spec.NotePlacement.Depth);
        IReadOnlyList<PromptTurn> turns = AssembleTurns(top, kept, historyLore, notes, spec.NotePlacement.Role, noteAt, formattedInstruction, continuationTurn, spec.ReplyRole, replySpeaker);
        var text = effectiveFormat is null ? string.Empty : AssembleText(effectiveFormat, isolate, topTurn, kept, historyLore, notes, spec.NotePlacement.Role, noteAt, formattedInstruction, opening);

        await CountContributionsAsync(blocks, contributions, counter, cancellationToken).ConfigureAwait(false);

        Add(blocks, PromptBlocks.Story, Math.Max(0, topTokens - blocks.Values.Sum()));
        Add(blocks, PromptBlocks.Lore, loreTokens);
        Add(blocks, PromptBlocks.AuthorsNote, noteTokens);
        Add(blocks, PromptBlocks.History, historyTokens + continuationTokens);

        if (formattedInstruction is not null)
            Add(blocks, formattedInstruction.Block, instructionTokens);

        Add(blocks, PromptBlocks.Opening, openingMarkerTokens);

        var total = format is null
            ? topTokens + historyTokens + loreTokens + noteTokens + instructionTokens + openingTokens
            : await counter.CountAsync(text, cancellationToken).ConfigureAwait(false);

        return new BuiltPrompt(text, turns, blocks, total, kept.Count, spec.History.Count - kept.Count, counter.Kind);
    }

    private static Dictionary<string, string> BuildNames(string characterName, string userName, IReadOnlyDictionary<string, string>? extraMacros)
    {
        Dictionary<string, string> names = Macros.BuildNames(characterName, userName, extraMacros);
        _ = names.Remove("original");

        foreach (var blockKey in BlockOfMacro.Keys)
            _ = names.Remove(blockKey);

        return names;
    }

    private static string RenderMultiline(string template, IReadOnlyDictionary<string, string> names)
        => Macros.Render(template, names).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static Dictionary<string, string> Values(PromptSpec spec, Dictionary<string, string> names, string separator)
    {
        Character? character = spec.Character;
        var system = Macros.Render(spec.SystemPrompt, names).TrimEnd('\r', '\n');
        var before = LoreText(spec, LorePosition.BeforeStory, names);
        var after = LoreText(spec, LorePosition.AfterStory, names);
        var examplesRaw = Macros.Render(character?.ExampleMessages ?? string.Empty, names).Trim();

        return new Dictionary<string, string>(names, StringComparer.OrdinalIgnoreCase)
        {
            ["system"] = system,
            ["description"] = Macros.Render(character?.Description ?? string.Empty, names).TrimEnd('\r', '\n'),
            ["personality"] = Macros.Render(character?.Personality ?? string.Empty, names).TrimEnd('\r', '\n'),
            ["scenario"] = Macros.Render(character?.Scenario ?? string.Empty, names).TrimEnd('\r', '\n'),
            ["persona"] = Macros.Render(spec.Persona?.Description ?? string.Empty, names).TrimEnd('\r', '\n'),
            ["wiBefore"] = before,
            ["wiAfter"] = after,
            ["loreBefore"] = before,
            ["loreAfter"] = after,
            ["mesExamples"] = Examples(examplesRaw, separator),
            ["mesExamplesRaw"] = examplesRaw
        };
    }

    private static string LoreText(PromptSpec spec, LorePosition position, Dictionary<string, string> names)
        => string.Join('\n', spec.Lore.Where(entry => entry.Enabled && entry.Position == position && entry.Text.Length > 0).Select(entry => Macros.Render(entry.Text, names).Trim()));

    private static string Examples(string examples, string separator)
    {
        if (examples.Length == 0)
            return string.Empty;

        var dialogues = examples.Split(ExampleStart, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return separator.Length == 0
            ? string.Join("\n\n", dialogues)
            : string.Join($"\n{separator}\n", dialogues);
    }

    private static void Contribute(Dictionary<string, StringBuilder> contributions, string macro, string value)
    {
        if (!BlockOfMacro.TryGetValue(macro, out var block) || value.Length == 0)
            return;

        if (!contributions.TryGetValue(block, out StringBuilder? text))
            contributions[block] = text = new StringBuilder();

        _ = text.Append(value);
    }

    private static string Top(PromptSpec spec, Dictionary<string, string> names, string story, string appendedExamples)
    {
        var top = story.Trim('\r', '\n');

        if (appendedExamples.Length > 0)
            top = Join(top, appendedExamples);

        return spec.Prompt.ChatStart.Length > 0 ? Join(top, RenderMultiline(spec.Prompt.ChatStart, names)) : top;
    }

    private static string Join(string first, string second)
        => first.Length == 0 ? second : second.Length == 0 ? first : $"{first}\n{second}";

    private static string Notes(PromptSpec spec, Dictionary<string, string> names)
        => string.Join('\n', spec.AuthorsNotes.Where(static note => !string.IsNullOrWhiteSpace(note)).Select(note => Macros.Render(note!, names).Trim()));

    private static PromptTurn? RenderInstruction(PromptTurn? rawInstruction, Dictionary<string, string> names, string? replySpeaker, string? continuation)
    {
        if (rawInstruction is not { Text.Length: > 0 })
            return null;

        Dictionary<string, string> instructionNames = new(names, StringComparer.OrdinalIgnoreCase)
        {
            ["npc"] = replySpeaker ?? string.Empty,
            ["continue"] = !string.IsNullOrEmpty(continuation) ? "true" : string.Empty
        };
        var rendered = Macros.Render(rawInstruction.Text, instructionNames).TrimEnd('\r', '\n');

        return string.IsNullOrWhiteSpace(rendered) ? null : rawInstruction with { Text = rendered };
    }

    private static string TurnText(bool includeNames, PromptRole role, string text, string? speaker)
        => includeNames && role != PromptRole.System && !string.IsNullOrEmpty(speaker)
            ? $"{speaker}: {text.TrimStart(' ')}"
            : text;

    private static async Task<(List<KeptMessage> Kept, int Tokens)> SelectHistoryAsync(PromptSpec spec, ModelFormat? effectiveFormat, bool includeNames, string characterName, string userName, Dictionary<string, string> names, int room, int trimBatch, ITokenCounter counter, CancellationToken cancellationToken)
    {
        if (room <= 0 || spec.History.Count == 0)
            return ([], 0);

        List<IndexedTurn> pinned = [];
        var pinnedTokens = 0;
        var totalUnpinned = 0;

        for (var i = spec.History.Count - 1; i >= 0; i--)
        {
            if (!spec.History[i].Pinned)
            {
                totalUnpinned++;
                continue;
            }

            (KeptMessage formatted, var tokens) = await MeasureHistoryMessageAsync(spec, effectiveFormat, includeNames, characterName, userName, names, spec.History[i], counter, cancellationToken).ConfigureAwait(false);

            if (pinnedTokens + tokens > room)
                break;

            pinned.Add(new IndexedTurn(i, formatted, tokens));
            pinnedTokens += tokens;
        }

        List<IndexedTurn> unpinned = [];
        var unpinnedTokens = 0;
        var remainingRoom = room - pinnedTokens;

        for (var i = spec.History.Count - 1; i >= 0; i--)
        {
            if (spec.History[i].Pinned)
                continue;

            (KeptMessage formatted, var tokens) = await MeasureHistoryMessageAsync(spec, effectiveFormat, includeNames, characterName, userName, names, spec.History[i], counter, cancellationToken).ConfigureAwait(false);

            if (unpinnedTokens + tokens > remainingRoom)
                break;

            unpinned.Add(new IndexedTurn(i, formatted, tokens));
            unpinnedTokens += tokens;
        }

        // Never let an oversized old summary starve out the very latest message of the chat.
        if (pinned.Count > 0 && totalUnpinned > 0 && unpinned.Count == 0)
            return await SelectTailWithoutPinsAsync(spec, effectiveFormat, includeNames, characterName, userName, names, room, trimBatch, counter, cancellationToken).ConfigureAwait(false);

        var firstFitUnpinned = totalUnpinned - unpinned.Count;

        if (firstFitUnpinned > 0 && trimBatch > 1)
        {
            var snapped = (firstFitUnpinned + trimBatch - 1) / trimBatch * trimBatch;

            if (snapped < totalUnpinned)
            {
                var targetKept = totalUnpinned - snapped;

                while (unpinned.Count > targetKept)
                {
                    var last = unpinned.Count - 1;
                    unpinnedTokens -= unpinned[last].Tokens;
                    unpinned.RemoveAt(last);
                }
            }
        }

        if (pinned.Count == 0)
        {
            List<KeptMessage> ordered = [with(unpinned.Count)];

            for (var i = unpinned.Count - 1; i >= 0; i--)
                ordered.Add(unpinned[i].Message);

            return (ordered, unpinnedTokens);
        }

        List<IndexedTurn> combined = [with(pinned.Count + unpinned.Count)];
        combined.AddRange(pinned);
        combined.AddRange(unpinned);
        combined.Sort(static (left, right) => left.Index.CompareTo(right.Index));

        List<KeptMessage> merged = [with(combined.Count)];

        for (var i = 0; i < combined.Count; i++)
            merged.Add(combined[i].Message);

        return (merged, pinnedTokens + unpinnedTokens);
    }

    private static async Task<(KeptMessage Message, int Tokens)> MeasureHistoryMessageAsync(PromptSpec spec, ModelFormat? effectiveFormat, bool includeNames, string characterName, string userName, Dictionary<string, string> names, PromptMessage message, ITokenCounter counter, CancellationToken cancellationToken)
    {
        PromptRole role = RoleOf(message);
        (var speaker, var customSpeaker) = SpeakerOf(message, characterName, userName);
        var prefixSpeaker = includeNames || (customSpeaker && (effectiveFormat is null || effectiveFormat.NamesBehavior != NamesBehavior.None));
        var body = HistoryText(spec, effectiveFormat, message, names, prefixSpeaker ? speaker : null);
        var tokens = await counter.CountAsync(effectiveFormat is null ? body : effectiveFormat.Turn(role, body), cancellationToken).ConfigureAwait(false);

        return (new KeptMessage(role, speaker, body), tokens);
    }

    private static PromptRole RoleOf(PromptMessage message)
        => message.Role switch
        {
            MessageRole.User => PromptRole.User,
            MessageRole.Character => PromptRole.Model,
            _ => PromptRole.System
        };

    private static (string? Speaker, bool Custom) SpeakerOf(PromptMessage message, string characterName, string userName)
    {
        if (message.Role == MessageRole.Character && (message.Npc || !string.IsNullOrWhiteSpace(message.Speaker)))
        {
            var npcSpeaker = string.IsNullOrWhiteSpace(message.Speaker) ? null : message.Speaker.Trim();

            return (npcSpeaker, npcSpeaker is not null && !string.Equals(npcSpeaker, characterName, StringComparison.Ordinal));
        }

        var speaker = message.Role switch
        {
            MessageRole.User => userName,
            MessageRole.Character => characterName,
            _ => string.Empty
        };

        return (speaker.Length == 0 ? null : speaker, false);
    }

    private static string HistoryText(PromptSpec spec, ModelFormat? format, PromptMessage message, IReadOnlyDictionary<string, string> names, string? speaker)
    {
        var rawText = message.ExpandMacros ? Macros.Render(message.Text, names) : message.Text;
        var text = rawText.TrimEnd('\r', '\n');

        if (message.Role != MessageRole.System && !string.IsNullOrEmpty(speaker))
            text = $"{speaker}: {text.TrimStart(' ')}";

        if (message.Role != MessageRole.Character || !spec.Prompt.Thoughts.KeepInHistory || string.IsNullOrEmpty(message.Thought))
            return text;

        var thought = message.Thought.TrimEnd('\r', '\n');

        if (format is null)
            return $"<think>{thought}</think>{text}";

        return format.Thought.IsDefined ? $"{format.Thought.Prefix}{thought}{format.Thought.Suffix}{text}" : text;
    }

    private static async Task<(List<KeptMessage> Kept, int Tokens)> SelectTailWithoutPinsAsync(PromptSpec spec, ModelFormat? effectiveFormat, bool includeNames, string characterName, string userName, Dictionary<string, string> names, int room, int trimBatch, ITokenCounter counter, CancellationToken cancellationToken)
    {
        List<IndexedTurn> kept = [];
        var historyTokens = 0;

        for (var i = spec.History.Count - 1; i >= 0; i--)
        {
            (KeptMessage formatted, var tokens) = await MeasureHistoryMessageAsync(spec, effectiveFormat, includeNames, characterName, userName, names, spec.History[i], counter, cancellationToken).ConfigureAwait(false);

            if (historyTokens + tokens > room)
                break;

            kept.Add(new IndexedTurn(i, formatted, tokens));
            historyTokens += tokens;
        }

        var firstFit = spec.History.Count - kept.Count;

        if (firstFit > 0 && trimBatch > 1)
        {
            var snapped = (firstFit + trimBatch - 1) / trimBatch * trimBatch;

            if (snapped < spec.History.Count)
            {
                var targetKept = spec.History.Count - snapped;

                while (kept.Count > targetKept)
                {
                    var last = kept.Count - 1;
                    historyTokens -= kept[last].Tokens;
                    kept.RemoveAt(last);
                }
            }
        }

        List<KeptMessage> ordered = [with(kept.Count)];

        for (var i = kept.Count - 1; i >= 0; i--)
            ordered.Add(kept[i].Message);

        return (ordered, historyTokens);
    }

    private static int NoteInsertionIndex(int messageCount, int depth)
        => Math.Clamp(messageCount - Math.Max(0, depth), 0, messageCount);

    private static List<PromptTurn> AssembleTurns(string top, List<KeptMessage> kept, string historyLore, string notes, PromptRole noteRole, int noteAt, PromptTurn? instruction, string? continuation, PromptRole replyRole, string replySpeaker)
    {
        List<PromptTurn> turns = [];

        if (top.Length > 0)
            turns.Add(new PromptTurn(PromptRole.System, PromptBlocks.Story, top));

        for (var i = 0; i <= kept.Count; i++)
        {
            if (i == noteAt)
            {
                if (historyLore.Length > 0)
                    turns.Add(new PromptTurn(PromptRole.System, PromptBlocks.Lore, historyLore));

                if (notes.Length > 0)
                    turns.Add(new PromptTurn(noteRole, PromptBlocks.AuthorsNote, notes));
            }

            if (i < kept.Count)
            {
                KeptMessage message = kept[i];
                turns.Add(new PromptTurn(message.Role, PromptBlocks.History, message.Body, message.Speaker));
            }
        }

        if (instruction is not null)
            turns.Add(instruction);

        if (!string.IsNullOrEmpty(continuation))
            turns.Add(new PromptTurn(replyRole, PromptBlocks.History, continuation, replySpeaker.Length == 0 ? null : replySpeaker));

        return turns;
    }

    private static string AssembleText(ModelFormat format, bool isolateFirstTurn, string topTurn, List<KeptMessage> kept, string historyLore, string notes, PromptRole noteRole, int noteAt, PromptTurn? instruction, string opening)
    {
        StringBuilder prompt = new(topTurn);
        var needIsolation = isolateFirstTurn && topTurn.Length == 0;
        var firstOfModel = true;

        for (var i = 0; i <= kept.Count; i++)
        {
            if (i == noteAt)
            {
                AppendOptionalTurn(prompt, format, PromptRole.System, historyLore, ref needIsolation);
                AppendOptionalTurn(prompt, format, noteRole, notes, ref needIsolation);
            }

            if (i < kept.Count)
            {
                KeptMessage message = kept[i];
                var body = needIsolation ? $"\n{message.Body}" : message.Body;
                needIsolation = false;
                _ = prompt.Append(format.Turn(message.Role, body, firstOfModel && message.Role == PromptRole.Model));
                firstOfModel &= message.Role != PromptRole.Model;
            }
        }

        if (instruction is not null)
            AppendOptionalTurn(prompt, format, instruction.Role, instruction.Text, ref needIsolation);

        return prompt.Append(opening).ToString();
    }

    private static void AppendOptionalTurn(StringBuilder prompt, ModelFormat format, PromptRole role, string text, ref bool needIsolation)
    {
        if (text.Length == 0)
            return;

        var body = needIsolation ? $"\n{text}" : text;
        needIsolation = false;
        _ = prompt.Append(format.Turn(role, body));
    }

    private static async Task CountContributionsAsync(Dictionary<string, int> blocks, Dictionary<string, StringBuilder> contributions, ITokenCounter counter, CancellationToken cancellationToken)
    {
        foreach (KeyValuePair<string, StringBuilder> contribution in contributions)
            Add(blocks, contribution.Key, await counter.CountAsync(contribution.Value.ToString(), cancellationToken).ConfigureAwait(false));
    }

    private static void Add(Dictionary<string, int> blocks, string block, int tokens)
    {
        if (tokens > 0)
            blocks[block] = blocks.GetValueOrDefault(block) + tokens;
    }

    private readonly record struct KeptMessage(PromptRole Role, string? Speaker, string Body);

    private readonly record struct IndexedTurn(int Index, KeptMessage Message, int Tokens);
}
