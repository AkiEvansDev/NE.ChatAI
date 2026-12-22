using System;
using System.Collections.Generic;
using System.Globalization;

namespace NE.ChatAI.Characters;

public static partial class BlueprintEngine
{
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
