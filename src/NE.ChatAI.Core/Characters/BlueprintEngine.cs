using System;
using System.Collections.Frozen;
using System.Collections.Generic;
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
public static partial class BlueprintEngine
{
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
}
