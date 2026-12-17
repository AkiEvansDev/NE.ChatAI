using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using NE.ChatAI.Characters;
using NE.ChatAI.Prompts;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Settings;

/// <summary>The application's own settings: one file, <c>settings.json</c>.</summary>
public sealed record AppSettings : Document
{
    /// <summary>How far a background picture is dimmed toward the theme's ground when the settings name no value yet.</summary>
    public const double DefaultBackgroundDim = 0.4;

    /// <summary>How far a background picture is blurred in CSS pixels when the settings name no value yet.</summary>
    public const double DefaultBackgroundBlur = 8;

    /// <summary>Upper bound for <see cref="BackgroundBlur"/> in CSS pixels.</summary>
    public const double MaxBackgroundBlur = 32;

    /// <summary>The connection a chat is generated with unless the chat says otherwise.</summary>
    public string? Connection { get; init; }

    public string? Persona { get; init; }

    /// <summary>The global author's note, added to the character's and the chat's.</summary>
    public string? AuthorsNote { get; init; }

    /// <summary>Where the author's notes, all three added together, stand in the prompt.</summary>
    public AuthorsNotePlacement AuthorsNotePlacement { get; init; } = new();

    /// <summary>The chat the home page opens when its address names none.</summary>
    public string? LastChat { get; init; }

    /// <summary>How far the picture behind the chat is dimmed toward the theme's ground, from 0 (none) to 1 (solid theme ground).</summary>
    public double BackgroundDim { get; init; } = DefaultBackgroundDim;

    /// <summary>How far the picture behind the chat is blurred in CSS pixels, from 0 (sharp) to <see cref="MaxBackgroundBlur"/>.</summary>
    public double BackgroundBlur { get; init; } = DefaultBackgroundBlur;

    /// <summary>The PIN's hash when one is set; none, and every browser on the network gets in.</summary>
    public string? PinHash { get; init; }

    /// <summary>The tags shared across characters, personas, worlds and profiles, each with the colour its badge is drawn in.</summary>
    public IReadOnlyList<TagStyle> Tags { get; init; } = [];

    /// <summary>Legacy per-persona tag styles merged into <see cref="Tags"/> on load.</summary>
    [JsonPropertyName("personaTags")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TagStyle>? LegacyPersonaTags { get; init; }

    /// <summary>Legacy per-world tag styles merged into <see cref="Tags"/> on load.</summary>
    [JsonPropertyName("worldTags")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TagStyle>? LegacyWorldTags { get; init; }

    /// <summary>Alias tags assigned to global gallery images (<c>imageId -&gt; tag</c>).</summary>
    public IReadOnlyDictionary<string, string> ImageTags { get; init; } = FrozenDictionary<string, string>.Empty;

    /// <summary>Returns settings with any legacy per-scope tag lists merged into <see cref="Tags"/> and cleared.</summary>
    public AppSettings NormalizeTags()
    {
        if (LegacyPersonaTags is null && LegacyWorldTags is null)
            return this;

        IReadOnlyList<TagStyle> merged = Tags;

        if (LegacyPersonaTags is { Count: > 0 })
            merged = TagCatalog.MergeStyles(merged, LegacyPersonaTags);

        if (LegacyWorldTags is { Count: > 0 })
            merged = TagCatalog.MergeStyles(merged, LegacyWorldTags);

        return this with
        {
            Tags = merged,
            LegacyPersonaTags = null,
            LegacyWorldTags = null
        };
    }
}

/// <summary>A tag and its colour, written as the UI writes a colour; none, and the badge takes the theme's quiet one.</summary>
public sealed record TagStyle(string Name, string? Color);
