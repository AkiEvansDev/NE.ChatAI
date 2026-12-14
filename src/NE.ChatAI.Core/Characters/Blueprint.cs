using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Characters;

/// <summary>How a blueprint category collects values when assembling a character profile.</summary>
public enum BlueprintCategoryKind
{
    Value,
    [JsonStringEnumMemberName("single")]
    Variant,
    Multi
}

/// <summary>How selected items of a <see cref="BlueprintCategoryKind.Multi"/> category are joined in prompt text.</summary>
public enum BlueprintSeparator
{
    Newline,
    Blankline,
    Comma,
    Space
}

/// <summary>One selectable choice inside a <see cref="BlueprintCategoryKind.Variant"/> or <see cref="BlueprintCategoryKind.Multi"/> category.</summary>
public sealed record BlueprintOption
{
    private const string LegacyExposureKey = "exposure";

    private readonly Dictionary<string, string>? _parts;

    public string Id { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public string Text { get; init; } = string.Empty;

    /// <summary>Optional named sub-blocks (<c>partKey -&gt; text</c>) aggregated across active options into <c>{{&lt;partKey&gt;}}</c> macros.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Parts
    {
        get => _parts;
        init => _parts = NormalizeParts(value);
    }

    /// <summary>Legacy single-channel <c>exposure</c> field migrated on read into <see cref="Parts"/> under <c>"exposure"</c>.</summary>
    [JsonPropertyName(LegacyExposureKey)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyExposure
    {
        get => null;
        init => _parts = MergeLegacyExposure(_parts, TrimPartBody(value));
    }

    /// <summary>Optional filter expression referencing categories declared earlier.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? When { get; init; }

    /// <summary>Default fill for <c>{{value}}</c> when <see cref="Text"/> or any entry in <see cref="Parts"/> embeds a parameter input.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Default { get; init; }

    /// <summary>Resolved non-null view over <see cref="Parts"/>.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> EffectiveParts => Parts ?? FrozenDictionary<string, string>.Empty;

    /// <summary>Whether <see cref="Text"/> or any entry in <see cref="Parts"/> embeds a <c>{{value}}</c> parameter slot.</summary>
    [JsonIgnore]
    public bool HasValueInput
    {
        get
        {
            if (Text.Contains("{{value}}", StringComparison.OrdinalIgnoreCase))
                return true;

            if (Parts is not { Count: > 0 } parts)
                return false;

            foreach (var body in parts.Values)
            {
                if (body.Contains("{{value}}", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }

    /// <summary>Looks up a named sub-block in <see cref="Parts"/> case-insensitively.</summary>
    public string? GetPart(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || Parts is not { Count: > 0 } parts)
            return null;

        if (parts.TryGetValue(key, out var direct))
            return direct;

        foreach (KeyValuePair<string, string> pair in parts)
        {
            if (string.Equals(pair.Key, key.Trim(), StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        return null;
    }

    private static Dictionary<string, string>? NormalizeParts(IReadOnlyDictionary<string, string>? raw)
    {
        if (raw is not { Count: > 0 })
            return null;

        Dictionary<string, string> cleaned = [];

        foreach (KeyValuePair<string, string> pair in raw)
        {
            var key = BlueprintEngine.NormalizeKey(pair.Key);
            var body = TrimPartBody(pair.Value);

            if (key.Length > 0 && body is not null)
                cleaned[key] = body;
        }

        return cleaned.Count == 0 ? null : cleaned;
    }

    private static Dictionary<string, string>? MergeLegacyExposure(Dictionary<string, string>? parts, string? legacyExposure)
    {
        if (legacyExposure is null)
            return parts;

        if (parts is null || parts.Count == 0)
            return new Dictionary<string, string> { [LegacyExposureKey] = legacyExposure };

        foreach (var existingKey in parts.Keys)
        {
            if (string.Equals(existingKey, LegacyExposureKey, StringComparison.OrdinalIgnoreCase))
                return parts;
        }

        Dictionary<string, string> merged = [with(parts.Count + 1)];

        foreach (KeyValuePair<string, string> pair in parts)
            merged[pair.Key] = pair.Value;

        merged[LegacyExposureKey] = legacyExposure;

        return merged;
    }

    private static string? TrimPartBody(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim('\r', '\n');

        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }
}

/// <summary>One configurable slot of a <see cref="Blueprint"/> constructor.</summary>
public sealed record BlueprintCategory
{
    public string Key { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public BlueprintCategoryKind Kind { get; init; } = BlueprintCategoryKind.Variant;

    /// <summary>Optional visual section title grouping adjacent categories in the builder dialog.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Section { get; init; }

    /// <summary>Optional row-group key placing adjacent active categories on the same horizontal row in the builder dialog.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Group { get; init; }

    /// <summary>Optional filter expression referencing categories declared earlier.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? When { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Required { get; init; }

    /// <summary>Whether a <see cref="BlueprintCategoryKind.Variant"/> or <see cref="BlueprintCategoryKind.Multi"/> category exposes an extra free-text note line.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Custom { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Default { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Placeholder { get; init; }

    /// <summary>Optional wrapper with <c>{{value}}</c> around the input of a <see cref="BlueprintCategoryKind.Value"/> category.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Template { get; init; }

    /// <summary>Candidate values picked by randomization on a <see cref="BlueprintCategoryKind.Value"/> category.</summary>
    public IReadOnlyList<string> Random { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BlueprintSeparator Separator { get; init; }

    /// <summary>Minimum number of choices picked when randomizing a <see cref="BlueprintCategoryKind.Multi"/> category.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RandomMin { get; init; }

    /// <summary>Maximum number of choices picked when randomizing a <see cref="BlueprintCategoryKind.Multi"/> category.</summary>
    public int RandomMax { get; init; } = 2;

    public IReadOnlyList<BlueprintOption> Options { get; init; } = [];
}

/// <summary>A named character constructor (<c>blueprints/&lt;id&gt;/blueprint.json</c>): its base description, ordered categories, and Markdown sheet template.</summary>
public sealed record Blueprint : NamedDocument
{
    public const string DefaultName = "Blueprint";

    public Blueprint()
    {
        Name = DefaultName;
    }

    public string Description { get; init; } = string.Empty;

    /// <summary>An author's note of its own, added to the global one and the chat's.</summary>
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthorsNote { get; init; }

    [JsonPropertyOrder(1)]
    public string ExampleMessages { get; init; } = string.Empty;

    /// <summary>The messages a new chat under this blueprint opens with; more than one lets the reader swipe between them.</summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<string> FirstMessages { get; init; } = [];

    /// <summary>Instructions put after the history, just before the reply.</summary>
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PostHistoryInstructions { get; init; }

    /// <summary>Alias tags assigned to the blueprint's gallery images (<c>imageId -&gt; tag</c>).</summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyDictionary<string, string> ImageTags { get; init; } = FrozenDictionary<string, string>.Empty;

    [JsonPropertyOrder(2)]
    public IReadOnlyList<BlueprintCategory> Categories { get; init; } = [];

    [JsonPropertyOrder(2)]
    public string Template { get; init; } = string.Empty;

    /// <summary>Whether any category or assembly template has been defined.</summary>
    [JsonIgnore]
    public bool IsConfigured => Categories.Count > 0 || !string.IsNullOrWhiteSpace(Template);

    /// <summary>Whether this blueprint declares a <c>name</c> category that overrides <c>{{char}}</c> with the profile's name.</summary>
    [JsonIgnore]
    public bool HasNameCategory
    {
        get
        {
            for (var i = 0; i < Categories.Count; i++)
            {
                if (string.Equals(Categories[i].Key.Trim(), BlueprintEngine.NameKey, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }

    /// <summary>Projects this blueprint's base fields onto a <see cref="Character"/> instance for macro expansion and prompt assembly.</summary>
    public Character ToCharacter()
        => new()
        {
            Name = Name,
            Description = Description,
            AuthorsNote = AuthorsNote,
            ExampleMessages = ExampleMessages,
            FirstMessages = FirstMessages,
            PostHistoryInstructions = PostHistoryInstructions,
            ImageTags = ImageTags
        };
}

/// <summary>Selected option(s), option parameter inputs, and custom note stored for one <see cref="BlueprintCategory"/>.</summary>
public sealed record BlueprintSelection
{
    /// <summary>Raw input for <see cref="BlueprintCategoryKind.Value"/>, or the chosen option id for <see cref="BlueprintCategoryKind.Variant"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Value { get; init; }

    /// <summary>Chosen option ids for <see cref="BlueprintCategoryKind.Multi"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Selected { get; init; }

    /// <summary>Per-option <c>{{value}}</c> parameter overrides keyed by option id.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Inputs { get; init; }

    /// <summary>Optional custom free-text phrase appended when <see cref="BlueprintCategory.Custom"/> is enabled.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Custom { get; init; }
}

/// <summary>A saved profile assembled from a <see cref="Characters.Blueprint"/> (<c>profiles/&lt;id&gt;/profile.json</c>).</summary>
public sealed record CharacterProfile : Card
{
    /// <summary>The persona new chats with this profile are started as, overriding <see cref="Settings.AppSettings.Persona"/>; <c>null</c> uses the default persona.</summary>
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Persona { get; init; }

    /// <summary>Identifier of the <see cref="Characters.Blueprint"/> this profile was assembled from.</summary>
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Blueprint { get; init; }

    [JsonPropertyOrder(2)]
    public IReadOnlyDictionary<string, BlueprintSelection> Values { get; init; } = FrozenDictionary<string, BlueprintSelection>.Empty;
}

/// <summary>Legacy inline profile snapshot migrated on startup into a saved <see cref="CharacterProfile"/>.</summary>
public sealed record LegacyChatProfileSnapshot
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Blueprint { get; init; }

    public string Name { get; init; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Tags { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, BlueprintSelection>? Values { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Compiled { get; init; }
}
