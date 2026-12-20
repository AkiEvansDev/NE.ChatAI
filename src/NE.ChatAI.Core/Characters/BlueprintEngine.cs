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

        var trimmed = key.Trim();

        foreach (KeyValuePair<string, string> pair in parts)
        {
            if (string.Equals(pair.Key, trimmed, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        var normalized = BlueprintEngine.NormalizeKey(trimmed);

        if (normalized.Length > 0 && parts.TryGetValue(normalized, out var normalizedDirect))
            return normalizedDirect;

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

    /// <summary>Normalizes a raw category, option, or section identifier into lowercase ASCII <c>kebab-case</c>.</summary>
    public static string NormalizeKey(string? raw, bool allowLeadingDigit = false)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        StringBuilder builder = new(raw.Length);
        var lastSeparator = false;

        foreach (var ch in raw.Trim())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                if (builder.Length == 0 && !allowLeadingDigit && ch is >= '0' and <= '9')
                    continue;

                _ = builder.Append(ch);
                lastSeparator = false;
            }
            else if (ch is >= 'A' and <= 'Z')
            {
                _ = builder.Append((char)(ch + ('a' - 'A')));
                lastSeparator = false;
            }
            else if ((ch is '_' or '-' or ' ') && builder.Length > 0 && !lastSeparator)
            {
                _ = builder.Append('-');
                lastSeparator = true;
            }
        }

        while (builder.Length > 0 && builder[^1] == '-')
            builder.Length--;

        return builder.ToString();
    }

    /// <summary>Whether two category or part keys match directly or after <see cref="NormalizeKey"/> normalization.</summary>
    public static bool KeysMatch(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        if (string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;

        var normalizedLeft = NormalizeKey(left);

        return normalizedLeft.Length > 0 && string.Equals(normalizedLeft, NormalizeKey(right), StringComparison.Ordinal);
    }

    /// <summary>Whether two option identifiers match directly or after <see cref="NormalizeKey"/> normalization.</summary>
    public static bool OptionIdsMatch(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        if (string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;

        var normalizedLeft = NormalizeKey(left, allowLeadingDigit: true);

        return normalizedLeft.Length > 0 && string.Equals(normalizedLeft, NormalizeKey(right, allowLeadingDigit: true), StringComparison.Ordinal);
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

        var normalized = NormalizeKey(key);

        if (normalized.Length > 0)
        {
            foreach (KeyValuePair<string, BlueprintSelection> pair in selections)
            {
                if (string.Equals(NormalizeKey(pair.Key), normalized, StringComparison.Ordinal))
                    return pair.Value;
            }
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
            chosen = valid.FirstOrDefault(option => string.Equals(option.Id, wanted, StringComparison.OrdinalIgnoreCase))
                ?? valid.FirstOrDefault(option => OptionIdsMatch(option.Id, wanted));
        }

        if (chosen is null && category.Required && valid.Count > 0)
            chosen = valid[0];

        var optionText = chosen is null ? string.Empty : RenderOptionPart(chosen.Text, chosen, selection);
        List<(string Key, string Text)> renderedParts = chosen is null ? [] : RenderOptionSubParts(chosen, selection);
        var rendered = AppendCustomNote(optionText, category.Custom ? selection?.Custom : null, separator: null, IsBulletCategory(category, optionText));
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

                if (overrideValue is null)
                {
                    foreach (KeyValuePair<string, string> pair in selection.Inputs)
                    {
                        if (OptionIdsMatch(pair.Key, option.Id))
                        {
                            overrideValue = pair.Value;
                            break;
                        }
                    }
                }
            }
        }

        var effective = !string.IsNullOrWhiteSpace(overrideValue) ? overrideValue.Trim() : option.Default?.Trim() ?? string.Empty;

        return ReplaceValueToken(body, effective);
    }

    private static bool IsBulletCategory(BlueprintCategory category, string primary)
    {
        if (primary.Length > 0)
            return IsBulletBlock(primary);

        var hasNonEmpty = false;

        for (var i = 0; i < category.Options.Count; i++)
        {
            var body = category.Options[i].Text.Trim('\r', '\n');

            if (body.Length == 0)
                continue;

            hasNonEmpty = true;

            if (!IsBulletBlock(body))
                return false;
        }

        return hasNonEmpty;
    }

    private static bool IsBulletBlock(string text)
    {
        if (text.Contains("\n\n", StringComparison.Ordinal) || text.Contains("\r\n\r\n", StringComparison.Ordinal))
            return false;

        var lines = text.Split('\n');
        var hasLine = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim('\r');

            if (trimmed.Length == 0)
                continue;

            hasLine = true;

            if (!trimmed.StartsWith("- ", StringComparison.Ordinal))
                return false;
        }

        return hasLine;
    }

    private static string AppendCustomNote(string primary, string? customNote, string? separator, bool bulletItems)
    {
        var note = NormalizeCustomNote(customNote, bulletItems);

        if (note.Length == 0)
            return primary;

        if (primary.Length == 0)
            return note;

        var glue = separator ?? InferSingleSeparator(primary);

        return $"{primary}{glue}{note}";
    }

    private static string NormalizeCustomNote(string? customNote, bool bulletItems)
    {
        if (string.IsNullOrWhiteSpace(customNote))
            return string.Empty;

        var normalized = customNote.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();

        while (normalized.Contains("\n\n\n", StringComparison.Ordinal))
            normalized = normalized.Replace("\n\n\n", "\n\n", StringComparison.Ordinal);

        if (!bulletItems)
            return normalized;

        var lines = normalized.Split('\n');
        StringBuilder builder = new(normalized.Length + (lines.Length * 2));

        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                _ = builder.Append('\n');

            var trimmed = lines[i].Trim();

            if (trimmed.Length == 0)
                continue;

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal) || trimmed[0] is '[' or '#')
                _ = builder.Append(trimmed);
            else
                _ = builder.Append("- ").Append(trimmed);
        }

        return builder.ToString();
    }

    private static string InferSingleSeparator(string primary)
    {
        if (primary.Contains("\n\n", StringComparison.Ordinal) || primary.Contains("\r\n\r\n", StringComparison.Ordinal))
            return "\n\n";

        if (primary.Contains('\n', StringComparison.Ordinal) || primary[0] is '-' or '[' or '#')
            return "\n";

        if (primary.StartsWith("**", StringComparison.Ordinal) || primary[^1] is '.' or '!' or '?' or '"')
            return "\n\n";

        return ", ";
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

                if (!selected.Any(id => OptionIdsMatch(id, option.Id)))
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
        var bulletItems = category.Separator == BlueprintSeparator.Newline && IsBulletCategory(category, joined);
        var rendered = AppendCustomNote(joined, category.Custom ? selection?.Custom : null, separator, bulletItems);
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

    /// <summary>Migrates legacy <c>snake_case</c> category keys, option ids, <c>when</c> clauses, and macro references on <paramref name="blueprint"/> to <c>kebab-case</c>.</summary>
    public static (Blueprint Blueprint, bool Changed) MigrateLegacyKeys(Blueprint blueprint)
    {
        ArgumentNullException.ThrowIfNull(blueprint);

        if (blueprint.Categories.Count == 0)
            return (blueprint, false);

        Dictionary<string, string> categoryByNorm = [with(StringComparer.Ordinal)];
        Dictionary<string, Dictionary<string, string>> optionsByCategory = [with(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, string> macroMap = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> finalKeys = [with(StringComparer.OrdinalIgnoreCase)];
        var changed = false;

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            BlueprintCategory category = blueprint.Categories[i];
            var rawKey = category.Key.Trim();
            var nextKey = NormalizeKey(rawKey);

            if (nextKey.Length == 0)
                nextKey = rawKey;

            if (nextKey.Length > 0)
            {
                _ = finalKeys.Add(nextKey);
                _ = categoryByNorm.TryAdd(NormalizeKey(nextKey), nextKey);
            }

            if (!string.Equals(category.Key, nextKey, StringComparison.Ordinal))
            {
                changed = true;

                if (rawKey.Length > 0 && nextKey.Length > 0)
                    _ = macroMap.TryAdd(rawKey, nextKey);
            }

            if (category.Kind != BlueprintCategoryKind.Value && nextKey.Length > 0)
            {
                Dictionary<string, string> optMap = [with(StringComparer.Ordinal)];

                for (var j = 0; j < category.Options.Count; j++)
                {
                    BlueprintOption option = category.Options[j];
                    var rawId = option.Id.Trim();
                    var nextId = NormalizeKey(rawId, allowLeadingDigit: true);

                    if (nextId.Length == 0)
                        nextId = rawId;

                    if (nextId.Length > 0)
                        _ = optMap.TryAdd(NormalizeKey(nextId, allowLeadingDigit: true), nextId);

                    if (!string.Equals(option.Id, nextId, StringComparison.Ordinal))
                        changed = true;
                }

                optionsByCategory[nextKey] = optMap;
            }
        }

        IReadOnlyList<string> partKeys = CollectPartKeys(blueprint);

        for (var i = 0; i < partKeys.Count; i++)
            _ = finalKeys.Add(partKeys[i]);

        foreach (var finalKey in finalKeys)
        {
            if (!finalKey.Contains('-', StringComparison.Ordinal))
                continue;

            var legacyKey = finalKey.Replace('-', '_');

            if (!finalKeys.Contains(legacyKey))
                _ = macroMap.TryAdd(legacyKey, finalKey);
        }

        List<BlueprintCategory> updatedCategories = [with(blueprint.Categories.Count)];

        for (var i = 0; i < blueprint.Categories.Count; i++)
        {
            BlueprintCategory category = blueprint.Categories[i];
            var rawKey = category.Key.Trim();
            var nextKey = NormalizeKey(rawKey);

            if (nextKey.Length == 0)
                nextKey = rawKey;

            var nextWhen = RewriteWhenExpression(category.When, categoryByNorm, optionsByCategory);
            var categoryChanged = !string.Equals(category.Key, nextKey, StringComparison.Ordinal)
                || !string.Equals(category.When, nextWhen, StringComparison.Ordinal);
            IReadOnlyList<BlueprintOption> nextOptions = category.Options;

            if (category.Kind != BlueprintCategoryKind.Value && category.Options.Count > 0)
            {
                List<BlueprintOption> rebuiltOptions = [with(category.Options.Count)];
                var optionsChanged = false;

                for (var j = 0; j < category.Options.Count; j++)
                {
                    BlueprintOption option = category.Options[j];
                    var rawId = option.Id.Trim();
                    var nextId = NormalizeKey(rawId, allowLeadingDigit: true);

                    if (nextId.Length == 0)
                        nextId = rawId;

                    var nextOptWhen = RewriteWhenExpression(option.When, categoryByNorm, optionsByCategory);

                    if (!string.Equals(option.Id, nextId, StringComparison.Ordinal)
                        || !string.Equals(option.When, nextOptWhen, StringComparison.Ordinal))
                    {
                        optionsChanged = true;
                        rebuiltOptions.Add(option with { Id = nextId, When = nextOptWhen });
                    }
                    else
                    {
                        rebuiltOptions.Add(option);
                    }
                }

                if (optionsChanged)
                {
                    nextOptions = rebuiltOptions;
                    categoryChanged = true;
                }
            }

            if (categoryChanged)
            {
                changed = true;
                updatedCategories.Add(category with { Key = nextKey, When = nextWhen, Options = nextOptions });
            }
            else
            {
                updatedCategories.Add(category);
            }
        }

        var nextTemplate = RewriteMacros(blueprint.Template, macroMap, out var templateChanged);
        var nextDescription = RewriteMacros(blueprint.Description, macroMap, out var descriptionChanged);
        var nextExamples = RewriteMacros(blueprint.ExampleMessages, macroMap, out var examplesChanged);
        var noteModified = false;
        var nextNote = blueprint.AuthorsNote is not null
            ? RewriteMacros(blueprint.AuthorsNote, macroMap, out noteModified)
            : null;
        IReadOnlyList<string> nextFirstMessages = blueprint.FirstMessages;
        var greetingsChanged = false;

        if (blueprint.FirstMessages.Count > 0 && macroMap.Count > 0)
        {
            List<string> rebuiltGreetings = [with(blueprint.FirstMessages.Count)];

            for (var i = 0; i < blueprint.FirstMessages.Count; i++)
            {
                var updated = RewriteMacros(blueprint.FirstMessages[i], macroMap, out var itemChanged);
                rebuiltGreetings.Add(updated);

                if (itemChanged)
                    greetingsChanged = true;
            }

            if (greetingsChanged)
                nextFirstMessages = rebuiltGreetings;
        }

        if (!changed && !templateChanged && !descriptionChanged && !examplesChanged && !noteModified && !greetingsChanged)
            return (blueprint, false);

        return (
            blueprint with
            {
                Categories = updatedCategories,
                Template = nextTemplate,
                Description = nextDescription,
                ExampleMessages = nextExamples,
                AuthorsNote = nextNote,
                FirstMessages = nextFirstMessages
            },
            true
        );
    }

    private static string? RewriteWhenExpression(string? expression, Dictionary<string, string> categoryByNorm, Dictionary<string, Dictionary<string, string>> optionsByCategory)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return expression;

        StringBuilder builder = new(expression.Length);
        var changed = false;
        var pos = 0;

        while (pos < expression.Length)
        {
            var nextSep = FindNextWhenDelimiter(expression, pos, out var sepLen);
            var segEnd = nextSep >= 0 ? nextSep : expression.Length;
            var rewritten = RewriteWhenClause(expression.AsSpan(pos, segEnd - pos), categoryByNorm, optionsByCategory, out var clauseChanged);

            if (clauseChanged)
                changed = true;

            _ = builder.Append(rewritten);

            if (nextSep >= 0)
            {
                _ = builder.Append(expression, nextSep, sepLen);
                pos = nextSep + sepLen;
            }
            else
            {
                pos = expression.Length;
            }
        }

        return changed ? builder.ToString() : expression;
    }

    private static int FindNextWhenDelimiter(string expression, int startIndex, out int length)
    {
        for (var i = startIndex; i < expression.Length; i++)
        {
            var ch = expression[i];

            if (ch == ';')
            {
                length = 1;
                return i;
            }

            if (i + 1 < expression.Length && ((ch == '|' && expression[i + 1] == '|') || (ch == '&' && expression[i + 1] == '&')))
            {
                length = 2;
                return i;
            }
        }

        length = 0;
        return -1;
    }

    private static string RewriteWhenClause(ReadOnlySpan<char> rawClause, Dictionary<string, string> categoryByNorm, Dictionary<string, Dictionary<string, string>> optionsByCategory, out bool changed)
    {
        changed = false;
        (ClauseOperator op, var opIndex, var opLength) = FindClauseOperator(rawClause);

        if (op == ClauseOperator.None || opIndex <= 0)
            return rawClause.ToString();

        ReadOnlySpan<char> lhsSpan = rawClause[..opIndex];
        var lhsTrimStart = 0;

        while (lhsTrimStart < lhsSpan.Length && char.IsWhiteSpace(lhsSpan[lhsTrimStart]))
            lhsTrimStart++;

        var lhsTrimEnd = lhsSpan.Length;

        while (lhsTrimEnd > lhsTrimStart && char.IsWhiteSpace(lhsSpan[lhsTrimEnd - 1]))
            lhsTrimEnd--;

        var rawTarget = lhsSpan[lhsTrimStart..lhsTrimEnd].ToString();
        var normTarget = NormalizeKey(rawTarget);
        var resolvedTarget = normTarget.Length > 0 && categoryByNorm.TryGetValue(normTarget, out var mappedTarget) ? mappedTarget : rawTarget;
        var lhsChanged = !string.Equals(rawTarget, resolvedTarget, StringComparison.Ordinal);

        ReadOnlySpan<char> rhsSpan = rawClause[(opIndex + opLength)..];
        var rhsText = rhsSpan.ToString();
        var rhsChanged = false;

        if (op is ClauseOperator.Equals or ClauseOperator.NotEquals && optionsByCategory.TryGetValue(resolvedTarget, out Dictionary<string, string>? optMap) && optMap.Count > 0)
            rhsText = RewriteWhenRhs(rhsSpan, optMap, out rhsChanged);

        if (!lhsChanged && !rhsChanged)
            return rawClause.ToString();

        changed = true;
        StringBuilder builder = new(rawClause.Length);
        _ = builder.Append(lhsSpan[..lhsTrimStart]);
        _ = builder.Append(resolvedTarget);
        _ = builder.Append(lhsSpan[lhsTrimEnd..]);
        _ = builder.Append(rawClause.Slice(opIndex, opLength));
        _ = builder.Append(rhsText);

        return builder.ToString();
    }

    private static string RewriteWhenRhs(ReadOnlySpan<char> rhsSpan, Dictionary<string, string> optMap, out bool changed)
    {
        changed = false;
        StringBuilder builder = new(rhsSpan.Length);
        var pos = 0;

        while (pos < rhsSpan.Length)
        {
            var pipe = rhsSpan[pos..].IndexOf('|');
            var segEnd = pipe >= 0 ? pos + pipe : rhsSpan.Length;
            ReadOnlySpan<char> piece = rhsSpan[pos..segEnd];
            var trimStart = 0;

            while (trimStart < piece.Length && char.IsWhiteSpace(piece[trimStart]))
                trimStart++;

            var trimEnd = piece.Length;

            while (trimEnd > trimStart && char.IsWhiteSpace(piece[trimEnd - 1]))
                trimEnd--;

            ReadOnlySpan<char> token = piece[trimStart..trimEnd];
            var hasQuotes = token.Length >= 2 && ((token[0] == '"' && token[^1] == '"') || (token[0] == '\'' && token[^1] == '\''));
            ReadOnlySpan<char> unquoted = hasQuotes ? token[1..^1] : token;
            var norm = NormalizeKey(unquoted.ToString(), allowLeadingDigit: true);

            if (norm.Length > 0 && optMap.TryGetValue(norm, out var mappedId) && !unquoted.Equals(mappedId.AsSpan(), StringComparison.Ordinal))
            {
                changed = true;
                _ = builder.Append(piece[..trimStart]);

                if (hasQuotes)
                    _ = builder.Append(token[0]).Append(mappedId).Append(token[^1]);
                else
                    _ = builder.Append(mappedId);

                _ = builder.Append(piece[trimEnd..]);
            }
            else
            {
                _ = builder.Append(piece);
            }

            if (pipe >= 0)
            {
                _ = builder.Append('|');
                pos = segEnd + 1;
            }
            else
            {
                pos = rhsSpan.Length;
            }
        }

        return builder.ToString();
    }

    private static string RewriteMacros(string text, Dictionary<string, string> macroMap, out bool changed)
    {
        changed = false;

        if (macroMap.Count == 0 || text.Length == 0 || !text.Contains("{{", StringComparison.Ordinal))
            return text;

        StringBuilder output = new(text.Length);
        var pos = 0;

        while (pos < text.Length)
        {
            var open = text.IndexOf("{{", pos, StringComparison.Ordinal);
            var close = open < 0 ? -1 : text.IndexOf("}}", open + 2, StringComparison.Ordinal);

            if (open < 0 || close < 0)
            {
                _ = output.Append(text, pos, text.Length - pos);
                break;
            }

            while (true)
            {
                var nestedOpen = text.IndexOf("{{", open + 2, StringComparison.Ordinal);

                if (nestedOpen < 0 || nestedOpen >= close)
                    break;

                open = nestedOpen;
            }

            _ = output.Append(text, pos, open - pos);
            var inner = text[(open + 2)..close];
            var trimmed = inner.Trim();
            pos = close + 2;

            if (trimmed.Length > 3 && trimmed.StartsWith("#if", StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(trimmed[3]))
            {
                var condName = trimmed[3..].Trim();

                if (macroMap.TryGetValue(condName, out var mappedCond) && !string.Equals(condName, mappedCond, StringComparison.Ordinal))
                {
                    changed = true;
                    _ = output.Append("{{").Append(trimmed[..3]).Append(' ').Append(mappedCond).Append("}}");
                    continue;
                }
            }
            else if (macroMap.TryGetValue(trimmed, out var mappedMacro) && !string.Equals(trimmed, mappedMacro, StringComparison.Ordinal))
            {
                changed = true;
                _ = output.Append("{{").Append(mappedMacro).Append("}}");
                continue;
            }

            _ = output.Append(text, open, close + 2 - open);
        }

        return changed ? output.ToString() : text;
    }

    /// <summary>Migrates legacy <c>snake_case</c> category keys and option ids in <paramref name="values"/> to match <paramref name="blueprint"/>'s <c>kebab-case</c> schema.</summary>
    public static (IReadOnlyDictionary<string, BlueprintSelection> Values, bool Changed) MigrateProfileSelections(Blueprint? blueprint, IReadOnlyDictionary<string, BlueprintSelection> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        if (values.Count == 0)
            return (values, false);

        Dictionary<string, BlueprintCategory> categoriesByNorm = [with(StringComparer.Ordinal)];

        if (blueprint is not null)
        {
            for (var i = 0; i < blueprint.Categories.Count; i++)
            {
                BlueprintCategory cat = blueprint.Categories[i];
                var norm = NormalizeKey(cat.Key);

                if (norm.Length > 0)
                    _ = categoriesByNorm.TryAdd(norm, cat);
            }
        }

        Dictionary<string, BlueprintSelection> rebuilt = [with(values.Count, StringComparer.OrdinalIgnoreCase)];
        var changed = false;

        foreach (KeyValuePair<string, BlueprintSelection> pair in values)
        {
            var rawKey = pair.Key;
            var normKey = NormalizeKey(rawKey);
            BlueprintCategory? category = normKey.Length > 0 && categoriesByNorm.TryGetValue(normKey, out BlueprintCategory? foundCat) ? foundCat : null;
            var targetKey = category?.Key is { Length: > 0 } catKey ? catKey : normKey.Length > 0 ? normKey : rawKey;

            if (!string.Equals(rawKey, targetKey, StringComparison.Ordinal))
                changed = true;

            BlueprintSelection selection = pair.Value;

            if (category is not null && category.Kind != BlueprintCategoryKind.Value)
            {
                Dictionary<string, string> optByNorm = [with(StringComparer.Ordinal)];

                for (var j = 0; j < category.Options.Count; j++)
                {
                    var optId = category.Options[j].Id;
                    var normOpt = NormalizeKey(optId, allowLeadingDigit: true);

                    if (normOpt.Length > 0)
                        _ = optByNorm.TryAdd(normOpt, optId);
                }

                var nextValue = selection.Value;
                var selectionChanged = false;

                if (category.Kind == BlueprintCategoryKind.Variant && !string.IsNullOrWhiteSpace(selection.Value))
                {
                    var normVal = NormalizeKey(selection.Value, allowLeadingDigit: true);

                    if (normVal.Length > 0 && optByNorm.TryGetValue(normVal, out var mappedVal) && !string.Equals(selection.Value, mappedVal, StringComparison.Ordinal))
                    {
                        nextValue = mappedVal;
                        selectionChanged = true;
                    }
                }

                IReadOnlyList<string>? nextSelected = selection.Selected;

                if (category.Kind == BlueprintCategoryKind.Multi && selection.Selected is { Count: > 0 } selected)
                {
                    List<string> mappedSelected = [with(selected.Count)];
                    var selectedChanged = false;

                    for (var s = 0; s < selected.Count; s++)
                    {
                        var normSel = NormalizeKey(selected[s], allowLeadingDigit: true);

                        if (normSel.Length > 0 && optByNorm.TryGetValue(normSel, out var mappedSel) && !string.Equals(selected[s], mappedSel, StringComparison.Ordinal))
                        {
                            mappedSelected.Add(mappedSel);
                            selectedChanged = true;
                        }
                        else
                        {
                            mappedSelected.Add(selected[s]);
                        }
                    }

                    if (selectedChanged)
                    {
                        nextSelected = mappedSelected;
                        selectionChanged = true;
                    }
                }

                IReadOnlyDictionary<string, string>? nextInputs = selection.Inputs;

                if (selection.Inputs is { Count: > 0 } inputs)
                {
                    Dictionary<string, string> mappedInputs = [with(inputs.Count, StringComparer.OrdinalIgnoreCase)];
                    var inputsChanged = false;

                    foreach (KeyValuePair<string, string> inputPair in inputs)
                    {
                        var normIn = NormalizeKey(inputPair.Key, allowLeadingDigit: true);
                        var targetOptKey = normIn.Length > 0 && optByNorm.TryGetValue(normIn, out var mappedIn) ? mappedIn : inputPair.Key;

                        if (!string.Equals(inputPair.Key, targetOptKey, StringComparison.Ordinal))
                            inputsChanged = true;

                        mappedInputs[targetOptKey] = inputPair.Value;
                    }

                    if (inputsChanged)
                    {
                        nextInputs = mappedInputs;
                        selectionChanged = true;
                    }
                }

                if (selectionChanged)
                {
                    selection = selection with { Value = nextValue, Selected = nextSelected, Inputs = nextInputs };
                    changed = true;
                }
            }

            rebuilt[targetKey] = selection;
        }

        return changed ? (rebuilt, true) : (values, false);
    }
}
