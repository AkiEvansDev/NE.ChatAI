using System;
using System.Collections.Generic;
using System.Linq;

namespace NE.ChatAI.Characters;

public static partial class BlueprintEngine
{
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
}
