using System;
using System.Collections.Generic;
using System.Text;

namespace NE.ChatAI.Characters;

public static partial class BlueprintEngine
{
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
