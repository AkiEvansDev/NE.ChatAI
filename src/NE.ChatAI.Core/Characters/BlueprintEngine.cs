using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Chats;
using NE.ChatAI.Prompts;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Characters;

/// <summary>Result of compiling a <see cref="Blueprint"/> against a set of selections.</summary>
public sealed record CompiledBlueprint(
    string Name,
    string Text,
    IReadOnlyDictionary<string, string> CategoryValues,
    IReadOnlySet<string> ActiveCategories,
    IReadOnlyDictionary<string, IReadOnlySet<string>> ActiveOptions,
    IReadOnlyDictionary<string, string>? PartValues = null)
{
    /// <summary>Resolved non-null view over aggregated option sub-blocks (<c>partKey -&gt; text</c>).</summary>
    public IReadOnlyDictionary<string, string> Parts => PartValues ?? FrozenDictionary<string, string>.Empty;

    /// <summary>Looks up an aggregated option sub-block by <paramref name="key"/> case-insensitively.</summary>
    public string GetPart(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || PartValues is not { Count: > 0 } parts)
            return string.Empty;

        if (parts.TryGetValue(key, out var direct))
            return direct;

        foreach (KeyValuePair<string, string> pair in parts)
        {
            if (string.Equals(pair.Key, key.Trim(), StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        return string.Empty;
    }
}

/// <summary>Effective character card, character name, linked profile id, blueprint id, and blueprint macros resolved for a chat.</summary>
public sealed record ResolvedChatBlueprint(Character? Character, string CharacterName, string? ProfileId, IReadOnlyDictionary<string, string> Macros, string? BlueprintId = null);

/// <summary>Evaluates <see cref="Blueprint"/> conditions, randomizes profiles, compiles Markdown character sheets, and applies them to cards.</summary>
public static class BlueprintEngine
{
    private enum ClauseOperator
    {
        None,
        Equals,
        NotEquals,
        GreaterOrEqual,
        LessOrEqual,
        Greater,
        Less
    }

    public const string NameKey = "name";
    public const string CardMacro = "card";
    public const string BlueprintMacro = "blueprint";
    private const string ValueToken = "{{value}}";

    private static readonly FrozenSet<string> ReservedKeys = new[]
    {
        "char",
        "user",
        CardMacro,
        BlueprintMacro,
        "value",
        "system",
        "original",
        "persona",
        "description",
        "personality",
        "scenario",
        "wiBefore",
        "wiAfter",
        "loreBefore",
        "loreAfter",
        "mesExamples",
        "mesExamplesRaw",
        "newline",
        "noop",
        "trim",
        "else"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="key"/> collides with a built-in prompt or directive macro name.</summary>
    public static bool IsReservedKey(string? key)
        => !string.IsNullOrWhiteSpace(key) && ReservedKeys.Contains(key.Trim());

    /// <summary>Normalizes a raw category, option, or section identifier into lowercase ASCII <c>snake_case</c>.</summary>
    public static string NormalizeKey(string? raw, bool allowLeadingDigit = false)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        StringBuilder builder = new(raw.Length);
        var lastUnderscore = false;

        foreach (var ch in raw.Trim())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                if (builder.Length == 0 && !allowLeadingDigit && ch is >= '0' and <= '9')
                    continue;

                _ = builder.Append(ch);
                lastUnderscore = false;
            }
            else if (ch is >= 'A' and <= 'Z')
            {
                _ = builder.Append((char)(ch + ('a' - 'A')));
                lastUnderscore = false;
            }
            else if ((ch is '_' or '-' or ' ') && builder.Length > 0 && !lastUnderscore)
            {
                _ = builder.Append('_');
                lastUnderscore = true;
            }
        }

        while (builder.Length > 0 && builder[^1] == '_')
            builder.Length--;

        return builder.ToString();
    }

    /// <summary>Lists distinct normalized option sub-block keys declared anywhere in <paramref name="blueprint"/> in declaration order.</summary>
    public static IReadOnlyList<string> CollectPartKeys(Blueprint? blueprint)
    {
        if (blueprint is null || blueprint.Categories.Count == 0)
            return [];

        List<string> ordered = [];
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            BlueprintCategory category = blueprint.Categories[i];

            if (category.Kind == BlueprintCategoryKind.Value)
                continue;

            for (var j = 0; j < category.Options.Count; j++)
            {
                foreach (KeyValuePair<string, string> part in category.Options[j].EffectiveParts)
                {
                    var key = NormalizeKey(part.Key);

                    if (key.Length > 0 && !IsReservedKey(key) && !string.Equals(key, NameKey, StringComparison.OrdinalIgnoreCase) && seen.Add(key))
                        ordered.Add(key);
                }
            }
        }

        return ordered;
    }

    /// <summary>Compiles <paramref name="blueprint"/> for <paramref name="name"/> and <paramref name="selections"/>, filtering categories and options top-to-bottom.</summary>
    public static CompiledBlueprint Compile(Blueprint? blueprint, string? name, IReadOnlyDictionary<string, BlueprintSelection>? selections, string? characterName = null)
    {
        var trimmedName = name?.Trim() ?? string.Empty;

        if (blueprint is null || (!blueprint.IsConfigured && selections is null))
        {
            return new CompiledBlueprint(
                trimmedName,
                trimmedName.Length > 0 && string.IsNullOrWhiteSpace(characterName) ? $"# {trimmedName}" : string.Empty,
                FrozenDictionary<string, string>.Empty,
                FrozenSet<string>.Empty,
                FrozenDictionary<string, IReadOnlySet<string>>.Empty,
                FrozenDictionary<string, string>.Empty
            );
        }

        var hasNameCategory = blueprint.HasNameCategory;
        Dictionary<string, IReadOnlyList<string>> activeTokens = [with(StringComparer.OrdinalIgnoreCase)];

        if (trimmedName.Length > 0)
            activeTokens[NameKey] = [trimmedName];
        else if (!hasNameCategory && !string.IsNullOrWhiteSpace(characterName))
            activeTokens[NameKey] = [characterName.Trim()];

        IReadOnlyList<string> declaredPartKeys = CollectPartKeys(blueprint);
        Dictionary<string, List<string>> partPieces = [with(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, int> lastPartInsertCount = [with(StringComparer.OrdinalIgnoreCase)];

        for (var p = 0; p < declaredPartKeys.Count; p++)
            partPieces[declaredPartKeys[p]] = [];

        Dictionary<string, string> categoryValues = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> activeCategories = [with(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, IReadOnlySet<string>> activeOptions = [with(StringComparer.OrdinalIgnoreCase)];
        List<string> orderedNonEmpty = [];

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            BlueprintCategory category = blueprint.Categories[i];
            var key = category.Key.Trim();

            if (key.Length == 0 || IsReservedKey(key))
                continue;

            if (!EvaluateWhen(category.When, activeTokens))
            {
                categoryValues[key] = string.Empty;
                activeTokens[key] = [];
                activeOptions[key] = FrozenSet<string>.Empty;
                continue;
            }

            _ = activeCategories.Add(key);
            BlueprintSelection? selection = LookupSelection(selections, key);

            if (string.Equals(key, NameKey, StringComparison.OrdinalIgnoreCase))
            {
                var renderedName = RenderValueText(trimmedName, category.Template);
                categoryValues[key] = renderedName;
                activeTokens[key] = trimmedName.Length > 0 ? [trimmedName] : [];
                activeOptions[key] = FrozenSet<string>.Empty;
                continue;
            }

            (var rendered, List<(string Key, string Text)> categoryParts, IReadOnlyList<string> tokens, IReadOnlySet<string> validOptionIds) = category.Kind switch
            {
                BlueprintCategoryKind.Value => CompileValueCategory(category, selection),
                BlueprintCategoryKind.Multi => CompileMultiCategory(category, selection, activeTokens),
                _ => CompileSingleCategory(category, selection, activeTokens)
            };

            categoryValues[key] = rendered;
            activeTokens[key] = tokens;
            activeOptions[key] = validOptionIds;

            if (rendered.Length > 0)
                orderedNonEmpty.Add(rendered);

            for (var p = 0; p < categoryParts.Count; p++)
            {
                (var partKey, var partBody) = categoryParts[p];

                if (partBody.Length == 0 || categoryValues.ContainsKey(partKey))
                    continue;

                if (!partPieces.TryGetValue(partKey, out List<string>? bucket))
                {
                    bucket = [];
                    partPieces[partKey] = bucket;
                }

                bucket.Add(partBody);
                lastPartInsertCount[partKey] = orderedNonEmpty.Count;
            }
        }

        Dictionary<string, string> compiledParts = [with(StringComparer.OrdinalIgnoreCase)];

        foreach (KeyValuePair<string, List<string>> pair in partPieces)
        {
            if (!categoryValues.ContainsKey(pair.Key))
                compiledParts[pair.Key] = pair.Value.Count == 0 ? string.Empty : string.Join('\n', pair.Value);
        }

        Dictionary<string, string> templateMacros = new(categoryValues, StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, string> part in compiledParts)
            _ = templateMacros.TryAdd(part.Key, part.Value);

        var effectiveCharMacro = hasNameCategory
            ? (trimmedName.Length > 0 ? trimmedName : characterName?.Trim() ?? string.Empty)
            : (!string.IsNullOrWhiteSpace(characterName) ? characterName.Trim() : trimmedName);

        if (!templateMacros.ContainsKey(NameKey))
            templateMacros[NameKey] = hasNameCategory ? trimmedName : effectiveCharMacro;

        if (effectiveCharMacro.Length > 0)
            templateMacros["char"] = effectiveCharMacro;

        var defaultHeadingName = hasNameCategory || string.IsNullOrWhiteSpace(characterName) ? trimmedName : string.Empty;
        var compiledText = !string.IsNullOrWhiteSpace(blueprint.Template)
            ? Macros.Render(blueprint.Template, templateMacros).Trim('\r', '\n')
            : AssembleDefaultText(defaultHeadingName, orderedNonEmpty, declaredPartKeys, compiledParts, lastPartInsertCount);

        return new CompiledBlueprint(trimmedName, compiledText, categoryValues, activeCategories, activeOptions, compiledParts);
    }

    /// <summary>Tests whether <paramref name="expression"/> holds against <paramref name="activeTokens"/> (<c>||</c> over <c>;</c>/<c>&amp;&amp;</c> clauses with <c>=</c>, <c>!=</c>, <c>&gt;=</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&lt;</c>).</summary>
    public static bool EvaluateWhen(string? expression, IReadOnlyDictionary<string, IReadOnlyList<string>> activeTokens)
    {
        ArgumentNullException.ThrowIfNull(activeTokens);

        if (string.IsNullOrWhiteSpace(expression))
            return true;

        ReadOnlySpan<char> remainingBranches = expression.AsSpan();
        var sawNonEmptyBranch = false;

        while (!remainingBranches.IsEmpty)
        {
            var orIndex = remainingBranches.IndexOf("||", StringComparison.Ordinal);
            ReadOnlySpan<char> branch = (orIndex >= 0 ? remainingBranches[..orIndex] : remainingBranches).Trim();
            remainingBranches = orIndex >= 0 ? remainingBranches[(orIndex + 2)..] : [];

            if (branch.IsEmpty)
                continue;

            sawNonEmptyBranch = true;

            if (EvaluateConjunction(branch, activeTokens))
                return true;
        }

        return !sawNonEmptyBranch;
    }

    private static bool EvaluateConjunction(ReadOnlySpan<char> branch, IReadOnlyDictionary<string, IReadOnlyList<string>> activeTokens)
    {
        ReadOnlySpan<char> remaining = branch;

        while (!remaining.IsEmpty)
        {
            ReadOnlySpan<char> clause = NextAndClause(ref remaining);

            if (!clause.IsEmpty && !EvaluateClause(clause, activeTokens))
                return false;
        }

        return true;
    }

    private static ReadOnlySpan<char> NextAndClause(ref ReadOnlySpan<char> span)
    {
        var semi = span.IndexOf(';');
        var amp = span.IndexOf("&&", StringComparison.Ordinal);

        if (semi < 0 && amp < 0)
        {
            ReadOnlySpan<char> tail = span.Trim();
            span = [];
            return tail;
        }

        if (semi >= 0 && (amp < 0 || semi < amp))
        {
            ReadOnlySpan<char> head = span[..semi].Trim();
            span = span[(semi + 1)..];
            return head;
        }

        ReadOnlySpan<char> ampHead = span[..amp].Trim();
        span = span[(amp + 2)..];
        return ampHead;
    }

    private static bool EvaluateClause(ReadOnlySpan<char> clause, IReadOnlyDictionary<string, IReadOnlyList<string>> activeTokens)
    {
        (ClauseOperator op, var operatorIndex, var operatorLength) = FindClauseOperator(clause);

        if (op == ClauseOperator.None || operatorIndex <= 0)
            return true;

        var key = clause[..operatorIndex].Trim().ToString();
        ReadOnlySpan<char> rhs = clause[(operatorIndex + operatorLength)..].Trim();
        IReadOnlyList<string> current = LookupTokens(activeTokens, key);

        if (op is ClauseOperator.GreaterOrEqual or ClauseOperator.LessOrEqual or ClauseOperator.Greater or ClauseOperator.Less)
            return EvaluateNumericClause(current, rhs, op);

        var negated = op == ClauseOperator.NotEquals;

        if (IsNonEmptyCheck(rhs, negated, out var mustBeNonEmpty))
            return mustBeNonEmpty ? current.Count > 0 : current.Count == 0;

        var matched = MatchesAnyValue(current, rhs);

        return negated ? !matched : matched;
    }

    private static (ClauseOperator Op, int Index, int Length) FindClauseOperator(ReadOnlySpan<char> clause)
    {
        for (var i = 0; i < clause.Length; i++)
        {
            var ch = clause[i];
            var next = i + 1 < clause.Length ? clause[i + 1] : '\0';

            if (ch == '!' && next == '=')
                return (ClauseOperator.NotEquals, i, 2);

            if (ch == '>' && next == '=')
                return (ClauseOperator.GreaterOrEqual, i, 2);

            if (ch == '<' && next == '=')
                return (ClauseOperator.LessOrEqual, i, 2);

            if (ch == '=')
                return (ClauseOperator.Equals, i, 1);

            if (ch == '>')
                return (ClauseOperator.Greater, i, 1);

            if (ch == '<')
                return (ClauseOperator.Less, i, 1);
        }

        return (ClauseOperator.None, -1, 0);
    }

    private static bool EvaluateNumericClause(IReadOnlyList<string> current, ReadOnlySpan<char> rhs, ClauseOperator op)
    {
        if (current.Count == 0 || !double.TryParse(Unquote(rhs), NumberStyles.Float, CultureInfo.InvariantCulture, out var bound) || double.IsNaN(bound))
            return false;

        for (var i = 0; i < current.Count; i++)
        {
            if (!double.TryParse(current[i].AsSpan().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var actual) || double.IsNaN(actual))
                continue;

            var matched = op switch
            {
                ClauseOperator.GreaterOrEqual => actual >= bound,
                ClauseOperator.LessOrEqual => actual <= bound,
                ClauseOperator.Greater => actual > bound,
                ClauseOperator.Less => actual < bound,
                _ => false
            };

            if (matched)
                return true;
        }

        return false;
    }

    private static IReadOnlyList<string> LookupTokens(IReadOnlyDictionary<string, IReadOnlyList<string>> activeTokens, string key)
    {
        if (activeTokens.TryGetValue(key, out IReadOnlyList<string>? direct))
            return direct;

        foreach (KeyValuePair<string, IReadOnlyList<string>> pair in activeTokens)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        return [];
    }

    private static bool IsNonEmptyCheck(ReadOnlySpan<char> rhs, bool negated, out bool mustBeNonEmpty)
    {
        if (rhs.SequenceEqual("*"))
        {
            mustBeNonEmpty = !negated;
            return true;
        }

        if (rhs.IsEmpty || rhs.SequenceEqual("\"\"") || rhs.SequenceEqual("''"))
        {
            mustBeNonEmpty = negated;
            return true;
        }

        mustBeNonEmpty = false;
        return false;
    }

    private static bool MatchesAnyValue(IReadOnlyList<string> current, ReadOnlySpan<char> rhs)
    {
        if (current.Count == 0)
            return false;

        ReadOnlySpan<char> rest = rhs;

        while (!rest.IsEmpty)
        {
            var pipe = rest.IndexOf('|');
            ReadOnlySpan<char> candidate = Unquote((pipe >= 0 ? rest[..pipe] : rest).Trim());
            rest = pipe >= 0 ? rest[(pipe + 1)..] : [];

            if (candidate.IsEmpty)
                continue;

            for (var i = 0; i < current.Count; i++)
            {
                if (candidate.Equals(current[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> Unquote(ReadOnlySpan<char> span)
        => span.Length >= 2 && ((span[0] == '"' && span[^1] == '"') || (span[0] == '\'' && span[^1] == '\''))
            ? span[1..^1]
            : span;

    private static BlueprintSelection? LookupSelection(IReadOnlyDictionary<string, BlueprintSelection>? selections, string key)
    {
        if (selections is null)
            return null;

        if (selections.TryGetValue(key, out BlueprintSelection? direct))
            return direct;

        foreach (KeyValuePair<string, BlueprintSelection> pair in selections)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        return null;
    }

    private static string RenderValueText(string trimmedInput, string? template)
        => trimmedInput.Length == 0
            ? string.Empty
            : string.IsNullOrWhiteSpace(template)
                ? trimmedInput
                : ReplaceValueToken(template.Trim(), trimmedInput);

    private static string ReplaceValueToken(string text, string replacement)
        => text.Replace(ValueToken, replacement, StringComparison.OrdinalIgnoreCase);

    private static (string Rendered, List<(string Key, string Text)> Parts, IReadOnlyList<string> Tokens, IReadOnlySet<string> ValidOptions) CompileValueCategory(BlueprintCategory category, BlueprintSelection? selection)
    {
        var raw = selection is not null ? selection.Value ?? string.Empty : category.Default ?? string.Empty;
        var trimmed = raw.Trim();
        var rendered = RenderValueText(trimmed, category.Template);

        return (rendered, [], trimmed.Length > 0 ? [trimmed] : [], FrozenSet<string>.Empty);
    }

    private static (string Rendered, List<(string Key, string Text)> Parts, IReadOnlyList<string> Tokens, IReadOnlySet<string> ValidOptions) CompileSingleCategory(BlueprintCategory category, BlueprintSelection? selection, Dictionary<string, IReadOnlyList<string>> activeTokens)
    {
        List<BlueprintOption> valid = ValidOptionsOf(category, activeTokens, out HashSet<string> validIds);
        BlueprintOption? chosen = null;

        if (!string.IsNullOrWhiteSpace(selection?.Value))
        {
            var wanted = selection.Value.Trim();
            chosen = valid.FirstOrDefault(option => string.Equals(option.Id, wanted, StringComparison.OrdinalIgnoreCase));
        }

        if (chosen is null && category.Required && valid.Count > 0)
            chosen = valid[0];

        var optionText = chosen is null ? string.Empty : RenderOptionPart(chosen.Text, chosen, selection);
        List<(string Key, string Text)> renderedParts = chosen is null ? [] : RenderOptionSubParts(chosen, selection);
        var rendered = AppendCustomNote(optionText, category.Custom ? selection?.Custom : null, separator: null);
        IReadOnlyList<string> tokens = chosen is not null ? [chosen.Id] : [];

        return (rendered, renderedParts, tokens, validIds);
    }

    private static List<(string Key, string Text)> RenderOptionSubParts(BlueprintOption option, BlueprintSelection? selection)
    {
        IReadOnlyDictionary<string, string> parts = option.EffectiveParts;

        if (parts.Count == 0)
            return [];

        List<(string Key, string Text)> result = [with(parts.Count)];

        foreach (KeyValuePair<string, string> pair in parts)
        {
            var key = NormalizeKey(pair.Key);

            if (key.Length == 0 || IsReservedKey(key) || string.Equals(key, NameKey, StringComparison.OrdinalIgnoreCase))
                continue;

            var rendered = RenderOptionPart(pair.Value, option, selection);

            if (rendered.Length > 0)
                result.Add((key, rendered));
        }

        return result;
    }

    private static List<BlueprintOption> ValidOptionsOf(BlueprintCategory category, Dictionary<string, IReadOnlyList<string>> activeTokens, out HashSet<string> validIds)
    {
        List<BlueprintOption> valid = [with(category.Options.Count)];
        validIds = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < category.Options.Count; i++)
        {
            BlueprintOption option = category.Options[i];

            if (option.Id.Length > 0 && EvaluateWhen(option.When, activeTokens) && validIds.Add(option.Id))
                valid.Add(option);
        }

        return valid;
    }

    private static string RenderOptionPart(string? rawPart, BlueprintOption option, BlueprintSelection? selection)
    {
        if (string.IsNullOrEmpty(rawPart))
            return string.Empty;

        var body = rawPart.Trim('\r', '\n');

        if (body.Length == 0 || !body.Contains(ValueToken, StringComparison.OrdinalIgnoreCase))
            return body;

        string? overrideValue = null;

        if (selection?.Inputs is not null)
        {
            if (!selection.Inputs.TryGetValue(option.Id, out overrideValue))
            {
                foreach (KeyValuePair<string, string> pair in selection.Inputs)
                {
                    if (string.Equals(pair.Key, option.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        overrideValue = pair.Value;
                        break;
                    }
                }
            }
        }

        var effective = !string.IsNullOrWhiteSpace(overrideValue) ? overrideValue.Trim() : option.Default?.Trim() ?? string.Empty;

        return ReplaceValueToken(body, effective);
    }

    private static string AppendCustomNote(string primary, string? customNote, string? separator)
    {
        var note = customNote?.Trim() ?? string.Empty;

        if (note.Length == 0)
            return primary;

        if (primary.Length == 0)
            return note;

        var glue = separator ?? (primary.Contains('\n', StringComparison.Ordinal) || primary[0] is '-' or '[' ? "\n" : ", ");

        return $"{primary}{glue}{note}";
    }

    private static (string Rendered, List<(string Key, string Text)> Parts, IReadOnlyList<string> Tokens, IReadOnlySet<string> ValidOptions) CompileMultiCategory(BlueprintCategory category, BlueprintSelection? selection, Dictionary<string, IReadOnlyList<string>> activeTokens)
    {
        List<BlueprintOption> valid = ValidOptionsOf(category, activeTokens, out HashSet<string> validIds);
        List<string> chosenIds = [];
        List<string> pieces = [];
        List<(string Key, List<string> Lines)> groupedParts = [];
        Dictionary<string, List<string>> partLookup = [with(StringComparer.OrdinalIgnoreCase)];

        if (selection?.Selected is { Count: > 0 } selected)
        {
            for (var i = 0; i < valid.Count; i++)
            {
                BlueprintOption option = valid[i];

                if (!selected.Any(id => string.Equals(id, option.Id, StringComparison.OrdinalIgnoreCase)))
                    continue;

                chosenIds.Add(option.Id);
                var text = RenderOptionPart(option.Text, option, selection);

                if (text.Length > 0)
                    pieces.Add(text);

                List<(string Key, string Text)> subParts = RenderOptionSubParts(option, selection);

                for (var p = 0; p < subParts.Count; p++)
                {
                    (var partKey, var partText) = subParts[p];

                    if (!partLookup.TryGetValue(partKey, out List<string>? list))
                    {
                        list = [];
                        partLookup[partKey] = list;
                        groupedParts.Add((partKey, list));
                    }

                    list.Add(partText);
                }
            }
        }

        var separator = SeparatorOf(category.Separator);
        var joined = pieces.Count == 0 ? string.Empty : string.Join(separator, pieces);
        var rendered = AppendCustomNote(joined, category.Custom ? selection?.Custom : null, separator);
        List<(string Key, string Text)> joinedParts = [with(groupedParts.Count)];

        for (var i = 0; i < groupedParts.Count; i++)
            joinedParts.Add((groupedParts[i].Key, string.Join('\n', groupedParts[i].Lines)));

        return (rendered, joinedParts, chosenIds, validIds);
    }

    private static string SeparatorOf(BlueprintSeparator separator)
        => separator switch
        {
            BlueprintSeparator.Blankline => "\n\n",
            BlueprintSeparator.Comma => ", ",
            BlueprintSeparator.Space => " ",
            _ => "\n"
        };

    private static string AssembleDefaultText(string headingName, List<string> sections, IReadOnlyList<string> partOrder, Dictionary<string, string> compiledParts, Dictionary<string, int> lastPartInsertCount)
    {
        StringBuilder builder = new();

        if (headingName.Length > 0)
            _ = builder.Append("# ").Append(headingName);

        AppendPartsAtPosition(builder, position: 0, sections.Count, partOrder, compiledParts, lastPartInsertCount);

        for (var i = 0; i < sections.Count; i++)
        {
            AppendDefaultSection(builder, sections[i]);
            AppendPartsAtPosition(builder, i + 1, sections.Count, partOrder, compiledParts, lastPartInsertCount);
        }

        return builder.ToString();
    }

    private static void AppendPartsAtPosition(StringBuilder builder, int position, int sectionCount, IReadOnlyList<string> partOrder, Dictionary<string, string> compiledParts, Dictionary<string, int> lastPartInsertCount)
    {
        for (var p = 0; p < partOrder.Count; p++)
        {
            var partKey = partOrder[p];

            if (!compiledParts.TryGetValue(partKey, out var body) || body.Length == 0)
                continue;

            var target = lastPartInsertCount.TryGetValue(partKey, out var recorded) ? Math.Clamp(recorded, 0, sectionCount) : sectionCount;

            if (target == position)
                AppendDefaultSection(builder, $"{BlueprintMarkdown.FormatPartHeader(partKey)}\n{body}");
        }
    }

    private static void AppendDefaultSection(StringBuilder builder, string section)
    {
        if (builder.Length > 0)
            _ = builder.Append("\n\n");

        _ = builder.Append(section);
    }

    /// <summary>Creates initial valid selections for a new profile form based on defaults and required flags.</summary>
    public static Dictionary<string, BlueprintSelection> CreateDefaultSelections(Blueprint? blueprint)
    {
        Dictionary<string, BlueprintSelection> selections = [with(StringComparer.OrdinalIgnoreCase)];

        if (blueprint is null)
            return selections;

        Dictionary<string, IReadOnlyList<string>> activeTokens = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            BlueprintCategory category = blueprint.Categories[i];
            var key = category.Key.Trim();

            if (key.Length == 0 || IsReservedKey(key) || string.Equals(key, NameKey, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!EvaluateWhen(category.When, activeTokens))
            {
                activeTokens[key] = [];
                continue;
            }

            if (category.Kind == BlueprintCategoryKind.Value)
            {
                var initial = category.Default?.Trim() ?? string.Empty;

                if (initial.Length > 0)
                    selections[key] = new BlueprintSelection { Value = initial };

                activeTokens[key] = initial.Length > 0 ? [initial] : [];
                continue;
            }

            List<BlueprintOption> valid = ValidOptionsOf(category, activeTokens, out _);

            if (category.Kind == BlueprintCategoryKind.Variant && category.Required && valid.Count > 0)
            {
                BlueprintOption first = valid[0];
                Dictionary<string, string>? inputs = first.HasValueInput && !string.IsNullOrWhiteSpace(first.Default)
                    ? new(StringComparer.OrdinalIgnoreCase) { [first.Id] = first.Default.Trim() }
                    : null;
                selections[key] = new BlueprintSelection { Value = first.Id, Inputs = inputs };
                activeTokens[key] = [first.Id];
                continue;
            }

            activeTokens[key] = [];
        }

        return selections;
    }

    /// <summary>Generates a coherent randomized profile respecting topological <c>when</c> conditions and <c>randomCount</c> bounds.</summary>
    public static (string Name, Dictionary<string, BlueprintSelection> Values) Randomize(Blueprint? blueprint, Func<int, int> nextInt, string? keepName = null)
    {
        ArgumentNullException.ThrowIfNull(nextInt);

        Dictionary<string, BlueprintSelection> selections = [with(StringComparer.OrdinalIgnoreCase)];
        var chosenName = keepName?.Trim() ?? string.Empty;

        if (blueprint is null)
            return (chosenName, selections);

        Dictionary<string, IReadOnlyList<string>> activeTokens = [with(StringComparer.OrdinalIgnoreCase)];

        if (chosenName.Length > 0)
            activeTokens[NameKey] = [chosenName];

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            BlueprintCategory category = blueprint.Categories[i];
            var key = category.Key.Trim();

            if (key.Length == 0 || IsReservedKey(key))
                continue;

            if (string.Equals(key, NameKey, StringComparison.OrdinalIgnoreCase))
            {
                if (chosenName.Length == 0)
                {
                    chosenName = category.Random.Count > 0
                        ? category.Random[ClampIndex(nextInt, category.Random.Count)].Trim()
                        : category.Default?.Trim() ?? string.Empty;
                }

                activeTokens[NameKey] = chosenName.Length > 0 ? [chosenName] : [];
                continue;
            }

            if (!EvaluateWhen(category.When, activeTokens))
            {
                activeTokens[key] = [];
                continue;
            }

            if (category.Kind == BlueprintCategoryKind.Value)
            {
                var picked = category.Random.Count > 0
                    ? category.Random[ClampIndex(nextInt, category.Random.Count)].Trim()
                    : category.Default?.Trim() ?? string.Empty;

                if (picked.Length > 0)
                    selections[key] = new BlueprintSelection { Value = picked };

                activeTokens[key] = picked.Length > 0 ? [picked] : [];
                continue;
            }

            List<BlueprintOption> valid = ValidOptionsOf(category, activeTokens, out _);

            if (valid.Count == 0)
            {
                activeTokens[key] = [];
                continue;
            }

            if (category.Kind == BlueprintCategoryKind.Variant)
            {
                if (!category.Required && ClampIndex(nextInt, 4) == 0)
                {
                    activeTokens[key] = [];
                    continue;
                }

                BlueprintOption option = valid[ClampIndex(nextInt, valid.Count)];
                Dictionary<string, string>? inputs = option.HasValueInput && !string.IsNullOrWhiteSpace(option.Default)
                    ? new(StringComparer.OrdinalIgnoreCase) { [option.Id] = option.Default.Trim() }
                    : null;
                selections[key] = new BlueprintSelection { Value = option.Id, Inputs = inputs };
                activeTokens[key] = [option.Id];
                continue;
            }

            var min = Math.Clamp(category.RandomMin, 0, valid.Count);
            var max = Math.Clamp(Math.Max(category.RandomMin, category.RandomMax), min, valid.Count);
            var targetCount = min + ClampIndex(nextInt, max - min + 1);

            if (targetCount == 0)
            {
                activeTokens[key] = [];
                continue;
            }

            int[] indices = [.. Enumerable.Range(0, valid.Count)];

            for (var p = 0; p < targetCount; p++)
            {
                var swap = p + ClampIndex(nextInt, valid.Count - p);
                (indices[p], indices[swap]) = (indices[swap], indices[p]);
            }

            HashSet<int> pickedIndices = [.. indices.Take(targetCount)];
            List<string> selectedIds = [with(targetCount)];
            Dictionary<string, string>? multiInputs = null;

            for (var v = 0; v < valid.Count; v++)
            {
                if (!pickedIndices.Contains(v))
                    continue;

                BlueprintOption option = valid[v];
                selectedIds.Add(option.Id);

                if (option.HasValueInput && !string.IsNullOrWhiteSpace(option.Default))
                {
                    multiInputs ??= [with(StringComparer.OrdinalIgnoreCase)];
                    multiInputs[option.Id] = option.Default.Trim();
                }
            }

            selections[key] = new BlueprintSelection { Selected = selectedIds, Inputs = multiInputs };
            activeTokens[key] = selectedIds;
        }

        return (chosenName, selections);
    }

    private static int ClampIndex(Func<int, int> nextInt, int upperExclusive)
        => upperExclusive <= 1 ? 0 : Math.Clamp(nextInt(upperExclusive), 0, upperExclusive - 1);

    /// <summary>Resolves a blueprint document by <paramref name="preferredId"/> from <paramref name="data"/>, falling back to the first stored or legacy blueprint when unset.</summary>
    public static async Task<(string? Id, Blueprint? Blueprint)> ResolveBlueprintAsync(DataFolder data, string? preferredId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (preferredId is not null && Slug.IsValidId(preferredId) && await data.Blueprints.ReadAsync(preferredId, cancellationToken).ConfigureAwait(false) is Blueprint direct)
            return (preferredId, direct);

        DocumentListing<Blueprint> listing = await data.Blueprints.ListAsync(cancellationToken).ConfigureAwait(false);

        if (listing.Items.Count > 0)
            return (listing.Items[0].Id, listing.Items[0].Document);

        Blueprint? legacy = await data.TryReadLegacyBlueprintFileAsync(cancellationToken).ConfigureAwait(false);

        return (null, legacy);
    }

    /// <summary>Loads any linked <see cref="CharacterProfile"/> and its <see cref="Blueprint"/> from <paramref name="data"/> and resolves the effective character card for <paramref name="chat"/>.</summary>
    public static async Task<ResolvedChatBlueprint> ResolveChatAsync(DataFolder data, Chat? chat, Character? character, string fallbackName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        var profileId = chat?.Profile is string candidate && Slug.IsValidId(candidate) ? candidate : null;
        CharacterProfile? liveProfile = profileId is not null ? await data.Profiles.ReadAsync(profileId, cancellationToken).ConfigureAwait(false) : null;

        if (liveProfile is null)
        {
            var standaloneName = !string.IsNullOrWhiteSpace(character?.Name) ? character.Name : fallbackName;

            return new ResolvedChatBlueprint(character, standaloneName, null, FrozenDictionary<string, string>.Empty);
        }

        (var resolvedBlueprintId, Blueprint? blueprint) = await ResolveBlueprintAsync(data, liveProfile.Blueprint, cancellationToken).ConfigureAwait(false);

        return ResolveProfile(blueprint, liveProfile, profileId, fallbackName, resolvedBlueprintId);
    }

    /// <summary>Applies an active <see cref="CharacterProfile"/> over its <see cref="Blueprint"/>'s base card.</summary>
    public static ResolvedChatBlueprint ResolveProfile(Blueprint? blueprint, CharacterProfile profile, string? profileId, string fallbackName, string? blueprintId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        Character? baseCard = blueprint?.ToCharacter();
        var cardName = !string.IsNullOrWhiteSpace(blueprint?.Name) ? blueprint.Name : fallbackName;
        var rawProfileName = profile.Name.Trim();
        var hasSchema = blueprint is { IsConfigured: true };
        var overridesCharName = !hasSchema || blueprint!.HasNameCategory;
        var effectiveName = overridesCharName && rawProfileName.Length > 0 ? rawProfileName : cardName;
        var compileName = hasSchema && blueprint!.HasNameCategory ? effectiveName : string.Empty;
        CompiledBlueprint compiled = hasSchema
            ? Compile(blueprint, compileName, profile.Values, cardName)
            : new CompiledBlueprint(effectiveName, profile.Description, FrozenDictionary<string, string>.Empty, FrozenSet<string>.Empty, FrozenDictionary<string, IReadOnlySet<string>>.Empty);
        var sheetText = compiled.Text;

        Dictionary<string, string> macros = [with(StringComparer.OrdinalIgnoreCase)];
        macros[CardMacro] = cardName;
        macros[BlueprintMacro] = sheetText;

        if (hasSchema && blueprint!.HasNameCategory)
            macros[NameKey] = effectiveName;

        foreach (KeyValuePair<string, string> part in compiled.Parts)
        {
            if (!IsReservedKey(part.Key))
                macros[part.Key] = part.Value;
        }

        foreach (KeyValuePair<string, string> pair in compiled.CategoryValues)
        {
            if (!IsReservedKey(pair.Key))
                macros[pair.Key] = pair.Value;
        }

        Character card = baseCard ?? new Character { Name = effectiveName };
        var placedExplicitly = false;
        void TrackUsage(string macro, string _)
        {
            if (string.Equals(macro, BlueprintMacro, StringComparison.OrdinalIgnoreCase))
                placedExplicitly = true;
        }

        var expandedDescription = Macros.Render(card.Description, macros, TrackUsage);
        var expandedExamples = card.ExampleMessages is { Length: > 0 } examples ? Macros.Render(examples, macros, TrackUsage) : card.ExampleMessages;
        var expandedPost = card.PostHistoryInstructions is { Length: > 0 } post ? Macros.Render(post, macros, TrackUsage) : card.PostHistoryInstructions;
        var expandedNote = card.AuthorsNote is { Length: > 0 } note ? Macros.Render(note, macros, TrackUsage) : card.AuthorsNote;

        if (!placedExplicitly && sheetText.Length > 0)
        {
            var trimmedVenue = expandedDescription.TrimEnd('\r', '\n');
            expandedDescription = trimmedVenue.Length == 0 ? sheetText : $"{trimmedVenue}\n\n{sheetText}";
        }

        Character effectiveCharacter = card with
        {
            Name = effectiveName,
            Description = expandedDescription,
            Personality = string.Empty,
            Scenario = string.Empty,
            Persona = profile.Persona,
            World = profile.World,
            ExampleMessages = expandedExamples,
            PostHistoryInstructions = expandedPost,
            AuthorsNote = expandedNote,
            Tags = [.. profile.Tags.Distinct(StringComparer.OrdinalIgnoreCase)]
        };

        return new ResolvedChatBlueprint(effectiveCharacter, effectiveName, profileId, macros, blueprintId);
    }

    /// <summary>Validates <paramref name="blueprint"/> for reserved or duplicate keys, forward or unknown <c>when</c> targets, stray metadata lines, and unsplit markers.</summary>
    public static IReadOnlyList<string> Validate(Blueprint? blueprint)
    {
        if (blueprint is null)
            return [];

        List<string> diagnostics = [];
        Dictionary<string, BlueprintCategory> priorCategories = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> seenKeys = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            var key = blueprint.Categories[i].Key.Trim();

            if (key.Length > 0 && !IsReservedKey(key))
                _ = seenKeys.Add(key);
        }

        HashSet<string> declaredThisPass = [with(StringComparer.OrdinalIgnoreCase)];

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            BlueprintCategory category = blueprint.Categories[i];
            var key = category.Key.Trim();
            var label = key.Length > 0 ? key : $"#{i + 1}";

            if (key.Length == 0)
                diagnostics.Add($"Category {label} has an empty key.");
            else if (IsReservedKey(key))
                diagnostics.Add($"Category '{key}' uses a reserved macro name.");
            else if (!declaredThisPass.Add(key))
                diagnostics.Add($"Duplicate category key '{key}'.");

            ValidateWhenExpression(category.When, $"Category '{label}'", priorCategories, diagnostics);

            if (category.Kind != BlueprintCategoryKind.Value)
            {
                HashSet<string> optionIds = [with(StringComparer.OrdinalIgnoreCase)];

                for (var j = 0; j < category.Options.Count; j++)
                {
                    BlueprintOption option = category.Options[j];
                    var optId = option.Id.Trim();
                    var optOwner = $"Option '{label}.{(optId.Length > 0 ? optId : $"#{j + 1}")}'";

                    if (optId.Length == 0)
                        diagnostics.Add($"Category '{label}' contains an option with an empty id.");
                    else if (!optionIds.Add(optId))
                        diagnostics.Add($"Category '{label}' contains duplicate option id '{optId}'.");

                    ValidateWhenExpression(option.When, optOwner, priorCategories, diagnostics);
                    ValidateOptionBody(option.Text, optOwner, partName: null, diagnostics);

                    foreach (KeyValuePair<string, string> part in option.EffectiveParts)
                    {
                        var partKey = NormalizeKey(part.Key);

                        if (partKey.Length == 0)
                            diagnostics.Add($"{optOwner} contains a section with an empty key.");
                        else if (IsReservedKey(partKey) || string.Equals(partKey, NameKey, StringComparison.OrdinalIgnoreCase))
                            diagnostics.Add($"{optOwner} section '[{partKey}]' uses a reserved macro name.");
                        else if (seenKeys.Contains(partKey))
                            diagnostics.Add($"{optOwner} section '[{partKey}]' collides with category '{partKey}'.");

                        if (!string.IsNullOrEmpty(part.Value))
                            ValidateOptionBody(part.Value, optOwner, partKey, diagnostics);
                    }
                }
            }

            if (key.Length > 0 && !IsReservedKey(key) && !priorCategories.ContainsKey(key))
                priorCategories[key] = category;
        }

        return diagnostics;
    }

    private static void ValidateWhenExpression(string? expression, string owner, Dictionary<string, BlueprintCategory> priorCategories, List<string> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return;

        ReadOnlySpan<char> remainingBranches = expression.AsSpan();

        while (!remainingBranches.IsEmpty)
        {
            var orIndex = remainingBranches.IndexOf("||", StringComparison.Ordinal);
            ReadOnlySpan<char> branch = (orIndex >= 0 ? remainingBranches[..orIndex] : remainingBranches).Trim();
            remainingBranches = orIndex >= 0 ? remainingBranches[(orIndex + 2)..] : [];

            ReadOnlySpan<char> remaining = branch;

            while (!remaining.IsEmpty)
            {
                ReadOnlySpan<char> clause = NextAndClause(ref remaining);

                if (!clause.IsEmpty)
                    ValidateWhenClause(clause, owner, priorCategories, diagnostics);
            }
        }
    }

    private static void ValidateWhenClause(ReadOnlySpan<char> clause, string owner, Dictionary<string, BlueprintCategory> priorCategories, List<string> diagnostics)
    {
        (ClauseOperator op, var operatorIndex, var operatorLength) = FindClauseOperator(clause);

        if (op == ClauseOperator.None || operatorIndex <= 0)
        {
            diagnostics.Add($"{owner} has malformed 'when' clause '{clause}'.");
            return;
        }

        var targetKey = clause[..operatorIndex].Trim().ToString();
        ReadOnlySpan<char> rhs = clause[(operatorIndex + operatorLength)..].Trim();

        if (!priorCategories.TryGetValue(targetKey, out BlueprintCategory? targetCategory))
        {
            if (string.Equals(targetKey, NameKey, StringComparison.OrdinalIgnoreCase))
            {
                if (op is ClauseOperator.GreaterOrEqual or ClauseOperator.LessOrEqual or ClauseOperator.Greater or ClauseOperator.Less
                    && (!double.TryParse(Unquote(rhs), NumberStyles.Float, CultureInfo.InvariantCulture, out var nameBound) || double.IsNaN(nameBound)))
                {
                    diagnostics.Add($"{owner} has non-numeric bound '{rhs}' in 'when' clause '{clause}'.");
                }

                return;
            }

            diagnostics.Add($"{owner} references undeclared or later category '{targetKey}' in 'when'.");
            return;
        }

        if (op is ClauseOperator.GreaterOrEqual or ClauseOperator.LessOrEqual or ClauseOperator.Greater or ClauseOperator.Less)
        {
            if (!double.TryParse(Unquote(rhs), NumberStyles.Float, CultureInfo.InvariantCulture, out var bound) || double.IsNaN(bound))
                diagnostics.Add($"{owner} has non-numeric bound '{rhs}' in 'when' clause '{clause}'.");

            return;
        }

        var negated = op == ClauseOperator.NotEquals;

        if (targetCategory.Kind == BlueprintCategoryKind.Value || IsNonEmptyCheck(rhs, negated, out _))
            return;

        ReadOnlySpan<char> rest = rhs;

        while (!rest.IsEmpty)
        {
            var pipe = rest.IndexOf('|');
            ReadOnlySpan<char> candidate = Unquote((pipe >= 0 ? rest[..pipe] : rest).Trim());
            rest = pipe >= 0 ? rest[(pipe + 1)..] : [];

            if (candidate.IsEmpty)
                continue;

            var wanted = candidate.ToString();
            var exists = false;

            for (var i = 0; i < targetCategory.Options.Count; i++)
            {
                if (string.Equals(targetCategory.Options[i].Id, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
                diagnostics.Add($"{owner} references unknown option '{wanted}' of category '{targetCategory.Key}' in 'when'.");
        }
    }

    private static void ValidateOptionBody(string body, string owner, string? partName, List<string> diagnostics)
    {
        var lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();

            if (trimmed.StartsWith("when:", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("default:", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add($"{owner} contains metadata line '{trimmed}' inside its body (remove blank lines between '###' and metadata).");
            }

            if (BlueprintMarkdown.TryParsePartHeader(trimmed, out var rawMarker, out _))
            {
                diagnostics.Add(partName is not null
                    ? $"{owner} contains unsplit section marker '[{rawMarker}]' inside '[{partName}]'."
                    : $"{owner} contains unsplit section marker '[{rawMarker}]' inside 'Text'.");
            }
        }
    }
}
