using System;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Import;

/// <summary>Which parts of the data folder an export archive carries.</summary>
[Flags]
public enum DataArchiveScopes
{
    None = 0,
    Settings = 1 << 0,
    Content = 1 << 1,
    Chats = 1 << 2,
    All = Settings | Content | Chats
}

/// <summary>What an imported data archive wrote into the data folder.</summary>
public sealed record DataArchiveImportSummary(bool Settings, int Presets, int Characters, int Personas, int Worlds, int Chats, int Profiles = 0, int Blueprints = 0)
{
    public bool IsEmpty => !Settings && Presets == 0 && Characters == 0 && Personas == 0 && Worlds == 0 && Chats == 0 && Profiles == 0 && Blueprints == 0;
}

/// <summary>Packs selected parts of a <see cref="DataFolder"/> into a <c>.zip</c> archive and restores them back in place.</summary>
public static partial class DataArchive
{
    public const string ManifestFile = "chatai-export.json";

    private const int StreamBufferSize = 65536;
    private const string SettingsFile = "settings.json";
    private const string LegacyBlueprintFile = "blueprint.json";
    private const string BlueprintsFolder = "blueprints";
    private const string ConnectionsFolder = "connections";
    private const string FormatsFolder = "instruct";
    private const string SystemPromptsFolder = "sysprompts";
    private const string PromptsFolder = "prompts";
    private const string SamplersFolder = "samplers";
    private const string ScenariosFolder = "graphs";
    private const string ImagesFolder = "images";
    private const string CharactersFolder = "characters";
    private const string PersonasFolder = "personas";
    private const string WorldsFolder = "worlds";
    private const string ProfilesFolder = "profiles";
    private const string ChatsFolder = "chats";

    private static readonly Uri DefaultKoboldAddress = new("http://localhost:5001/");

    /// <summary>Whether <paramref name="content"/> starts with a ZIP local file or empty archive signature.</summary>
    public static bool IsZip(ReadOnlySpan<byte> content)
        => content.Length >= 4
            && content[0] == (byte)'P'
            && content[1] == (byte)'K'
            && ((content[2] == 3 && content[3] == 4) || (content[2] == 5 && content[3] == 6));

    private sealed record ArchiveManifest : Document
    {
        public bool Settings { get; init; }

        public bool Content { get; init; }

        public bool Chats { get; init; }
    }
}
