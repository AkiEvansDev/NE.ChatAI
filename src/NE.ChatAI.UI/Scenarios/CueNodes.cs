using System;
using System.Collections.Generic;
using System.Text;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Prompts;

namespace NE.ChatAI.Scenarios;

/// <summary>Matches comma-separated World Info triggers (<c>word</c>, <c>stem*</c>, <c>-exclusion</c>) against wired text or recent chat turns.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Trigger match", Description = "Tests World Info trigger words, stems (*) and exclusions (-) on text or recent turns.", Icon = AppIcons.TriggerMatch, Color = ScenarioCatalog.InputColor, AlwaysRuns = true)]
internal sealed class TriggerMatchNode : IGraphNode
{
    public const string NodeKey = "chat.trigger-match";

    [GraphInput(Title = "Triggers", MaxLines = 2, Placeholder = "rain*, tavern, -combat", Description = "Comma-separated World Info triggers: whole word, prefix*, or -exclusion.")]
    public string Triggers { get; set; } = string.Empty;

    [GraphInput(Title = "Text", PinOnly = true, Description = "Optional text to test; when unwired, scans the latest chat messages.")]
    public string Text { get; set; } = string.Empty;

    [GraphInput(Title = "Scan depth", Min = 1, Max = 32, Step = 1, Description = "Recent messages scanned when Text is unwired.")]
    public int ScanDepth { get; set; } = 2;

    [GraphOutput(Title = "Matched")]
    public bool Matched { get; set; }

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);

        if (string.IsNullOrWhiteSpace(Triggers))
        {
            Matched = false;
            return;
        }

        if (scope.HasIncomingEdge(context.NodeId, nameof(Text)))
        {
            Matched = WorldInfo.Matches([Triggers], [Text]);
            return;
        }

        IReadOnlyList<PromptMessage> projected = ChatRecords.ProjectHistory(scope.Chat.Messages, scope.Chat.Records);
        var depth = Math.Max(1, ScanDepth);
        var start = Math.Max(0, projected.Count - depth);
        List<string> texts = [with(projected.Count - start + 1)];

        for (var i = start; i < projected.Count; i++)
            texts.Add(WorldInfo.ExpandMessageText(projected[i], scope.CharacterName, scope.UserName, scope.BlueprintMacros));

        if (scope.PendingOutgoingDraft is string pendingDraft)
            texts.Add(pendingDraft);

        Matched = WorldInfo.Matches([Triggers], texts);
    }
}

/// <summary>Defines one setting-agnostic narrative cue with its short classifier tag and situation description.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Cue", Description = "One narrative director cue: its tag, when it fits, and the prompt direction.", Icon = AppIcons.Cue, Color = ScenarioCatalog.CueColor)]
internal sealed class CueNode : IGraphNode
{
    public const string NodeKey = "chat.cue";

    [GraphInput(Title = "Tag", MaxLength = 64, Placeholder = "ambient-shift", Description = "Short identifier the classifier replies with to choose this cue.")]
    public string Tag { get; set; } = string.Empty;

    [GraphInput(Title = "When", MaxLines = 2, Placeholder = "the surroundings have faded into the background", Description = "Situation check shown in the classifier menu.")]
    public string When { get; set; } = string.Empty;

    [GraphInput(Title = "Cue", MaxLines = 4, Placeholder = "Let a concrete detail of the environment shift...", Description = "Direction injected into the prompt when this cue is picked.")]
    public string Cue { get; set; } = string.Empty;

    [GraphOutput(Title = "Cue")]
    public ScenarioCue? Result { get; set; }

    public void Execute(UINodeRunContext context)
    {
        var tag = Tag.Trim();
        var cue = Cue.Trim();

        Result = tag.Length == 0 || cue.Length == 0 ? null : new ScenarioCue(tag, When.Trim(), cue);
    }
}

/// <summary>Gathers connected <see cref="CueNode"/>s, optionally samples a subset while avoiding the previous cue, and formats a classifier menu.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Cue menu", Description = "Gathers Cue nodes, optionally samples a subset, and formats options for a classifier.", Icon = AppIcons.CueMenu, Color = ScenarioCatalog.CueColor, AlwaysRuns = true)]
internal sealed class CueMenuNode : IGraphNode
{
    public const string NodeKey = "chat.cue-menu";

    [GraphInput(Title = "Cues", Multiple = true, PinOnly = true, Description = "Connect any number of Cue nodes here.")]
    public ScenarioCue[] Cues { get; set; } = [];

    [GraphInput(Title = "Sample", Min = 0, Max = 32, Step = 1, Description = "Randomly offers up to this many cues per run; 0 offers every connected cue.")]
    public int Sample { get; set; }

    [GraphInput(Title = "Allow none", Description = "Appends '- none' so the model can pass when no cue fits.")]
    public bool AllowNone { get; set; } = true;

    [GraphInput(Title = "Avoid repeat", Description = "Omits the cue chosen on this scenario's previous run when other cues exist.")]
    public bool AvoidRepeat { get; set; } = true;

    [GraphOutput(Title = "Pool")]
    public ScenarioCuePool Pool { get; set; } = ScenarioCuePool.Empty;

    [GraphOutput(Title = "Options", Description = "Formatted '- tag: when' lines for the classifier prompt.")]
    public string Options { get; set; } = string.Empty;

    [GraphOutput(Title = "Count")]
    public int Count { get; set; }

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        List<ScenarioCue> candidates = [];
        HashSet<string> seenTags = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < Cues.Length; i++)
        {
            if (Cues[i] is not ScenarioCue cue || string.IsNullOrWhiteSpace(cue.Tag) || string.IsNullOrWhiteSpace(cue.Cue))
                continue;

            if (seenTags.Add(cue.Tag))
                candidates.Add(cue);
        }

        if (AvoidRepeat && candidates.Count > 1 && ChatRecords.LatestScenarioRecord(scope.Chat.Messages, scope.Chat.Records, scope.ScenarioId)?.Text is string lastText)
        {
            for (var i = candidates.Count - 1; i >= 0; i--)
            {
                if (candidates.Count > 1 && string.Equals(candidates[i].Cue, lastText, StringComparison.Ordinal))
                    candidates.RemoveAt(i);
            }
        }

        List<ScenarioCue> chosen = SelectSubset(scope, candidates, Math.Max(0, Sample));
        StringBuilder menu = new();

        for (var i = 0; i < chosen.Count; i++)
        {
            ScenarioCue item = chosen[i];

            if (menu.Length > 0)
                _ = menu.Append('\n');

            _ = string.IsNullOrWhiteSpace(item.When)
                ? menu.Append("- ").Append(item.Tag)
                : menu.Append("- ").Append(item.Tag).Append(": ").Append(item.When);
        }

        if (AllowNone)
        {
            if (menu.Length > 0)
                _ = menu.Append('\n');

            _ = menu.Append("- none: none of the above fit right now; let the scene unfold naturally");
        }

        Pool = new ScenarioCuePool(chosen);
        Options = menu.ToString();
        Count = chosen.Count;
    }

    private static List<ScenarioCue> SelectSubset(ScenarioRunScope scope, List<ScenarioCue> candidates, int sample)
    {
        if (sample <= 0 || sample >= candidates.Count)
            return candidates;

        var indices = new int[candidates.Count];

        for (var i = 0; i < indices.Length; i++)
            indices[i] = i;

        for (var i = 0; i < sample; i++)
        {
            var pick = i + scope.DrawRandomInt(indices.Length - i);
            (indices[i], indices[pick]) = (indices[pick], indices[i]);
        }

        Array.Sort(indices, 0, sample);
        List<ScenarioCue> picked = [with(sample)];

        for (var i = 0; i < sample; i++)
            picked.Add(candidates[indices[i]]);

        return picked;
    }
}

/// <summary>Resolves the classifier model's reply against a <see cref="ScenarioCuePool"/> and hands out the chosen cue text.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Cue pick", Description = "Extracts the chosen tag from a model reply and resolves its Cue text.", Icon = AppIcons.CuePick, Color = ScenarioCatalog.CueColor)]
internal sealed class CuePickNode : IGraphNode
{
    public const string NodeKey = "chat.cue-pick";

    private static readonly char[] TrimChars = [' ', '\t', '\r', '\n', '"', '\'', '`', '*', '_', '[', ']', '(', ')', '{', '}', '.', ',', ';', ':', '-', '!', '?'];

    [GraphInput(Title = "Pool", PinOnly = true, Required = true)]
    public ScenarioCuePool? Pool { get; set; }

    [GraphInput(Title = "Choice", PinOnly = true, Description = "Classifier output naming a cue tag or 'none'.")]
    public string Choice { get; set; } = string.Empty;

    [GraphOutput(Title = "Cue")]
    public string Cue { get; set; } = string.Empty;

    [GraphOutput(Title = "Tag")]
    public string Tag { get; set; } = string.Empty;

    [GraphOutput(Title = "Matched")]
    public bool Matched { get; set; }

    public void Execute(UINodeRunContext context)
    {
        if (Pool is null || Pool.Cues.Count == 0 || string.IsNullOrWhiteSpace(Choice))
        {
            Clear(context, "none");
            return;
        }

        ScenarioCue? matched = MatchChoice(Pool.Cues, Choice);

        if (matched is null)
        {
            Clear(context, Choice.Trim());
            return;
        }

        Cue = matched.Cue;
        Tag = matched.Tag;
        Matched = true;
        context.Log($"Picked cue '{matched.Tag}'.");
    }

    private void Clear(UINodeRunContext context, string raw)
    {
        Cue = string.Empty;
        Tag = string.Empty;
        Matched = false;
        context.Log(raw.Length == 0 || string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase) ? "No cue picked ('none')." : $"No cue matched '{raw}'.");
    }

    private static ScenarioCue? MatchChoice(IReadOnlyList<ScenarioCue> cues, string rawChoice)
    {
        var firstLine = FirstNonEmptyLine(rawChoice);
        var cleaned = StripLabelPrefix(firstLine).Trim(TrimChars);

        if (cleaned.Length == 0 || string.Equals(cleaned, "none", StringComparison.OrdinalIgnoreCase))
            return null;

        for (var i = 0; i < cues.Count; i++)
        {
            if (string.Equals(cues[i].Tag, cleaned, StringComparison.OrdinalIgnoreCase))
                return cues[i];
        }

        if (ContainsBoundedToken(firstLine, "none"))
            return null;

        ScenarioCue? best = null;

        for (var i = 0; i < cues.Count; i++)
        {
            ScenarioCue candidate = cues[i];

            if (ContainsBoundedToken(rawChoice, candidate.Tag) && (best is null || candidate.Tag.Length > best.Tag.Length))
                best = candidate;
        }

        return best;
    }

    private static string FirstNonEmptyLine(string text)
    {
        foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> trimmed = line.Trim();

            if (!trimmed.IsEmpty)
                return trimmed.ToString();
        }

        return string.Empty;
    }

    private static string StripLabelPrefix(string line)
    {
        foreach (var prefix in (string[])["tag:", "cue:", "choice:", "pick:"])
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return line[prefix.Length..].TrimStart();
        }

        return line;
    }

    private static bool ContainsBoundedToken(ReadOnlySpan<char> text, ReadOnlySpan<char> token)
    {
        if (token.IsEmpty || text.Length < token.Length)
            return false;

        var from = 0;

        while (from <= text.Length - token.Length)
        {
            var offset = text[from..].IndexOf(token, StringComparison.OrdinalIgnoreCase);

            if (offset < 0)
                return false;

            var pos = from + offset;
            from = pos + 1;

            var leftOk = pos == 0 || !IsTagChar(text[pos - 1]);
            var rightIndex = pos + token.Length;
            var rightOk = rightIndex >= text.Length || !IsTagChar(text[rightIndex]);

            if (leftOk && rightOk)
                return true;
        }

        return false;
    }

    private static bool IsTagChar(char ch)
        => char.IsLetterOrDigit(ch) || ch is '-' or '_';
}

/// <summary>Expands <c>{{char}}</c>, <c>{{user}}</c>, <c>{{card}}</c>, <c>{{blueprint}}</c>, and active blueprint category/section macros in arbitrary text.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Macros", Description = "Expands {{char}}, {{user}}, {{card}}, {{blueprint}}, and blueprint macros in text.", Icon = AppIcons.Prompt, Color = ScenarioCatalog.PromptColor)]
internal sealed class MacrosNode : IGraphNode
{
    public const string NodeKey = "chat.macros";

    [GraphInput(Title = "Template", MaxLines = 4, Placeholder = "{{char}} and {{user}}...", Description = "Text with {{char}}, {{user}}, {{card}}, {{blueprint}}, or blueprint macros.")]
    public string Template { get; set; } = string.Empty;

    [GraphOutput(Title = "Text")]
    public string Text { get; set; } = string.Empty;

    public void Execute(UINodeRunContext context)
        => Text = string.IsNullOrEmpty(Template) ? string.Empty : Macros.Render(Template, ScenarioRunScope.From(context).EffectiveMacros);
}

/// <summary>Assembles prompt blocks from whatever chat inputs and trailing instruction are wired into it.</summary>
[GraphNode(Key = NodeKey, Category = ScenarioCatalog.ChatCategory, Title = "Collector", Description = "Assembles prompt blocks from optional chat parts and a trailing instruction.", Icon = UIGlyphs.Merge, Color = ScenarioCatalog.PromptColor)]
internal sealed class CollectorNode : IGraphNode
{
    public const string NodeKey = "chat.collector";

    [GraphInput(Title = "Prompt", PinOnly = true)]
    public string Prompt { get; set; } = string.Empty;

    [GraphInput(Title = "Persona", PinOnly = true)]
    public PersonaCard? Persona { get; set; }

    [GraphInput(Title = "Character", PinOnly = true)]
    public CharacterCard? Character { get; set; }

    [GraphInput(Title = "World", PinOnly = true)]
    public WorldLore? World { get; set; }

    [GraphInput(Title = "Messages", PinOnly = true)]
    public MessageSlice? Messages { get; set; }

    [GraphInput(Title = "Instruction", MaxLines = 4)]
    public string Instruction { get; set; } = string.Empty;

    [GraphOutput(Title = "Prompt")]
    public CollectedPrompt Blocks { get; set; } = new(new PromptSpec());

    public void Execute(UINodeRunContext context)
    {
        ScenarioRunScope scope = ScenarioRunScope.From(context);
        Character? cleanCharacter = Character is null
            ? null
            : Character.Character with
            {
                AuthorsNote = null,
                ExampleMessages = string.Empty
            };

        PromptTurn? instructionTurn = string.IsNullOrWhiteSpace(Instruction)
            ? null
            : new PromptTurn(PromptRole.User, PromptBlocks.Instruction, Instruction.Trim());
        PromptPreset activePrompt = scope.ActiveProfile?.Prompt ?? new PromptPreset();
        var hasTopContent = Prompt.Length > 0 || cleanCharacter is not null || Persona?.Persona is not null || World is { Articles.Count: > 0 };

        Blocks = new CollectedPrompt(new PromptSpec
        {
            SystemPrompt = Prompt,
            Prompt = hasTopContent ? activePrompt : activePrompt with { ChatStart = string.Empty },
            Character = cleanCharacter,
            CharacterName = Character?.Name ?? scope.CharacterName,
            ExtraMacros = scope.BlueprintMacros,
            Persona = Persona?.Persona,
            UserName = Persona?.Name ?? scope.UserName,
            Lore = World?.Articles ?? [],
            History = Messages?.Messages ?? [],
            Instruction = instructionTurn,
            ReplySpeaker = string.Empty
        });
    }
}
