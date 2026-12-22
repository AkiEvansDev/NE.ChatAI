using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Characters;

/// <summary>An image stored in the global gallery, a character's gallery, or a chat's media folder.</summary>
public sealed record GalleryImage(string Id, string Key, string FileName, string? Tag = null)
{
    /// <summary>The assigned tag when present, else the canonical <see cref="Key"/> (<c>&lt;scope&gt;.&lt;id&gt;</c>).</summary>
    public string CopyKey => !string.IsNullOrEmpty(Tag) ? Tag : Key;
}

/// <summary>Outcome of assigning or clearing a gallery image's alias tag.</summary>
public sealed record GalleryTagResult(string? Tag, bool Conflict, bool Invalid = false);

/// <summary>Manages global gallery images, per-character gallery images and scenario-generated chat media.</summary>
public static partial class GalleryPictures
{
    public const string GlobalScope = "global";
    public const string ImagesFolderName = "images";
    public const string ChatPrefix = "chat/";

    private const string ChatsFolderName = "chats";

    /// <summary>Lists every image in the global gallery (<c>global.&lt;id&gt;</c>), ordered by slug.</summary>
    public static IReadOnlyList<GalleryImage> ListGlobal(DataFolder data, IReadOnlyDictionary<string, string>? imageTags = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        return ListFolder(GlobalFolderOf(data), GlobalScope, imageTags);
    }

    private static List<GalleryImage> ListFolder(string folder, string scope, IReadOnlyDictionary<string, string>? imageTags)
    {
        if (!Directory.Exists(folder))
            return [];

        HashSet<string> ids = [with(StringComparer.Ordinal)];

        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var ext = Path.GetExtension(file);
            var id = Path.GetFileNameWithoutExtension(file);

            if (IsImageExtension(ext) && Slug.IsValidId(id))
                _ = ids.Add(id);
        }

        if (ids.Count == 0)
            return [];

        List<string> ordered = [.. ids];
        ordered.Sort(StringComparer.Ordinal);
        List<GalleryImage> items = [with(ordered.Count)];

        for (var i = 0; i < ordered.Count; i++)
        {
            var id = ordered[i];

            if (PictureFiles.Find(folder, id) is string chosen)
                items.Add(new GalleryImage(id, $"{scope}.{id}", Path.GetFileName(chosen), AssignedTagOf(imageTags, id)));
        }

        return items;
    }

    private static string? AssignedTagOf(IReadOnlyDictionary<string, string>? imageTags, string id)
        => imageTags is not null
            && imageTags.TryGetValue(id, out var assigned)
            && Slug.IsValidId(assigned)
            && !string.Equals(assigned, GlobalScope, StringComparison.OrdinalIgnoreCase)
            ? assigned
            : null;

    /// <summary>Lists every image in the global gallery together with its persisted alias tags.</summary>
    public static async Task<IReadOnlyList<GalleryImage>> ListGlobalAsync(DataFolder data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

        return ListGlobal(data, settings.ImageTags);
    }

    /// <summary>Whether <paramref name="extension"/> is one of the supported picture file extensions.</summary>
    public static bool IsImageExtension(string extension)
        => PictureFiles.IsExtension(extension);

    /// <summary>The global gallery directory (<c>data/images</c>).</summary>
    public static string GlobalFolderOf(DataFolder data)
    {
        ArgumentNullException.ThrowIfNull(data);

        return Path.Combine(data.Root, ImagesFolderName);
    }

    /// <summary>Lists every image in <paramref name="characterId"/>'s gallery (<c>&lt;char-id&gt;.&lt;id&gt;</c>), ordered by slug.</summary>
    public static IReadOnlyList<GalleryImage> ListCharacter(DataFolder data, string? characterId, IReadOnlyDictionary<string, string>? imageTags = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        return Slug.IsValidId(characterId) && data.Characters.Exists(characterId!)
            ? ListFolder(CharacterFolderOf(data, characterId!), characterId!, imageTags)
            : [];
    }

    /// <summary>Lists every image in <paramref name="characterId"/>'s gallery together with its persisted alias tags.</summary>
    public static async Task<IReadOnlyList<GalleryImage>> ListCharacterAsync(DataFolder data, string? characterId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(characterId))
            return [];

        Character? character = await data.Characters.ReadAsync(characterId!, cancellationToken).ConfigureAwait(false);

        return character is null
            ? []
            : ListFolder(CharacterFolderOf(data, characterId!), characterId!, character.ImageTags);
    }

    /// <summary>The character gallery directory (<c>data/characters/&lt;id&gt;/images</c>).</summary>
    public static string CharacterFolderOf(DataFolder data, string characterId)
    {
        ArgumentNullException.ThrowIfNull(data);

        return Path.Combine(data.Characters.FolderOf(characterId), ImagesFolderName);
    }

    /// <summary>Lists every image in <paramref name="blueprintId"/>'s gallery (<c>&lt;blueprint-id&gt;.&lt;id&gt;</c>), ordered by slug.</summary>
    public static IReadOnlyList<GalleryImage> ListBlueprint(DataFolder data, string? blueprintId, IReadOnlyDictionary<string, string>? imageTags = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        return Slug.IsValidId(blueprintId) && data.Blueprints.Exists(blueprintId!)
            ? ListFolder(BlueprintFolderOf(data, blueprintId!), blueprintId!, imageTags)
            : [];
    }

    /// <summary>Lists every image in <paramref name="blueprintId"/>'s gallery together with its persisted alias tags.</summary>
    public static async Task<IReadOnlyList<GalleryImage>> ListBlueprintAsync(DataFolder data, string? blueprintId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(blueprintId))
            return [];

        Blueprint? blueprint = await data.Blueprints.ReadAsync(blueprintId!, cancellationToken).ConfigureAwait(false);

        return blueprint is null
            ? []
            : ListFolder(BlueprintFolderOf(data, blueprintId!), blueprintId!, blueprint.ImageTags);
    }

    /// <summary>The blueprint gallery directory (<c>data/blueprints/&lt;id&gt;/images</c>).</summary>
    public static string BlueprintFolderOf(DataFolder data, string blueprintId)
    {
        ArgumentNullException.ThrowIfNull(data);

        return Path.Combine(data.Blueprints.FolderOf(blueprintId), ImagesFolderName);
    }

    /// <summary>The file path of <paramref name="imageId"/> in the global gallery, or <c>null</c> when absent.</summary>
    public static string? GlobalPathOf(DataFolder data, string? imageId)
    {
        ArgumentNullException.ThrowIfNull(data);

        return Slug.IsValidId(imageId) ? PictureFiles.Find(GlobalFolderOf(data), imageId!) : null;
    }

    /// <summary>The file path of <paramref name="imageId"/> in <paramref name="characterId"/>'s gallery, or <c>null</c> when absent.</summary>
    public static string? CharacterPathOf(DataFolder data, string? characterId, string? imageId)
    {
        ArgumentNullException.ThrowIfNull(data);

        return Slug.IsValidId(characterId) && Slug.IsValidId(imageId) && data.Characters.Exists(characterId!)
            ? PictureFiles.Find(CharacterFolderOf(data, characterId!), imageId!)
            : null;
    }

    /// <summary>The file path of <paramref name="imageId"/> in <paramref name="blueprintId"/>'s gallery, or <c>null</c> when absent.</summary>
    public static string? BlueprintPathOf(DataFolder data, string? blueprintId, string? imageId)
    {
        ArgumentNullException.ThrowIfNull(data);

        return Slug.IsValidId(blueprintId) && Slug.IsValidId(imageId) && data.Blueprints.Exists(blueprintId!)
            ? PictureFiles.Find(BlueprintFolderOf(data, blueprintId!), imageId!)
            : null;
    }

    /// <summary>The file path of <paramref name="imageId"/> in a character's or blueprint's gallery by <paramref name="scopeId"/>, or <c>null</c> when absent.</summary>
    public static string? ScopedPathOf(DataFolder data, string? scopeId, string? imageId)
        => CharacterPathOf(data, scopeId, imageId) ?? BlueprintPathOf(data, scopeId, imageId);

    /// <summary>Resolves <paramref name="rawKey"/> against persisted character/blueprint and global gallery tags and ids.</summary>
    public static async Task<(string Key, string Path)?> ResolveAsync(DataFolder data, string? rawKey, string? characterId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyDictionary<string, string>? ownerTags = null;

        if (Slug.IsValidId(characterId))
        {
            if (await data.Characters.ReadAsync(characterId!, cancellationToken).ConfigureAwait(false) is Character character)
                ownerTags = character.ImageTags;
            else if (await data.Blueprints.ReadAsync(characterId!, cancellationToken).ConfigureAwait(false) is Blueprint blueprint)
                ownerTags = blueprint.ImageTags;
        }

        return Resolve(data, rawKey, characterId, ownerTags, settings.ImageTags);
    }

    /// <summary>Resolves a scoped, chat-media or bare gallery key/tag to its canonical key and file path.</summary>
    public static (string Key, string Path)? Resolve(DataFolder data, string? rawKey, string? characterId, IReadOnlyDictionary<string, string>? characterTags = null, IReadOnlyDictionary<string, string>? globalTags = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (string.IsNullOrWhiteSpace(rawKey))
            return null;

        var cleaned = rawKey.Trim().Trim('"', '\'', '`', '.').Trim();

        if (cleaned.Length == 0)
            return null;

        if (TryParseChatMediaKey(cleaned, out var chatId, out var mediaId))
            return ChatMediaPathOf(data, chatId, mediaId) is string mediaPath ? ($"{ChatPrefix}{chatId}/{mediaId}", mediaPath) : null;

        var dot = cleaned.IndexOf('.', StringComparison.Ordinal);

        if (dot > 0 && dot < cleaned.Length - 1)
        {
            var rawScope = cleaned[..dot].Trim();
            var rawName = cleaned[(dot + 1)..].Trim();
            var candidate = NormalizeLookupId(rawName);

            if (!Slug.IsValidId(candidate))
                return null;

            if (string.Equals(rawScope, GlobalScope, StringComparison.OrdinalIgnoreCase))
            {
                if (GlobalPathOf(data, candidate) is string globalPath)
                    return ($"{GlobalScope}.{candidate}", globalPath);

                return FindImageIdByTag(globalTags, candidate) is string taggedGlobalId && GlobalPathOf(data, taggedGlobalId) is string taggedGlobalPath
                    ? ($"{GlobalScope}.{taggedGlobalId}", taggedGlobalPath)
                    : null;
            }

            var resolvedCharId = NormalizeLookupId(rawScope);

            if (ScopedPathOf(data, resolvedCharId, candidate) is string charPath)
                return ($"{resolvedCharId}.{candidate}", charPath);

            return string.Equals(resolvedCharId, characterId, StringComparison.Ordinal)
                && FindImageIdByTag(characterTags, candidate) is string taggedCharId
                && ScopedPathOf(data, resolvedCharId, taggedCharId) is string taggedCharPath
                ? ($"{resolvedCharId}.{taggedCharId}", taggedCharPath)
                : null;
        }

        var bareId = NormalizeLookupId(cleaned);

        if (!Slug.IsValidId(bareId))
            return null;

        if (ScopedPathOf(data, characterId, bareId) is string openCharPath)
            return ($"{characterId}.{bareId}", openCharPath);

        if (characterId is not null
            && FindImageIdByTag(characterTags, bareId) is string charTaggedId
            && ScopedPathOf(data, characterId, charTaggedId) is string charTaggedPath)
        {
            return ($"{characterId}.{charTaggedId}", charTaggedPath);
        }

        if (GlobalPathOf(data, bareId) is string fallbackGlobalPath)
            return ($"{GlobalScope}.{bareId}", fallbackGlobalPath);

        return FindImageIdByTag(globalTags, bareId) is string globalTaggedId && GlobalPathOf(data, globalTaggedId) is string globalTaggedPath
            ? ($"{GlobalScope}.{globalTaggedId}", globalTaggedPath)
            : null;
    }

    private static string NormalizeLookupId(string raw)
    {
        var lower = raw.ToLowerInvariant();

        return Slug.IsValidId(lower) ? lower : Slug.Of(raw);
    }

    private static string? FindImageIdByTag(IReadOnlyDictionary<string, string>? tags, string candidate)
    {
        if (tags is null || tags.Count == 0)
            return null;

        foreach ((var imageId, var tag) in tags)
        {
            if (string.Equals(tag, candidate, StringComparison.Ordinal) && Slug.IsValidId(imageId))
                return imageId;
        }

        return null;
    }
}
