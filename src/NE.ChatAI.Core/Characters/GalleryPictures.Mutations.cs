using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Characters;

public static partial class GalleryPictures
{
    /// <summary>Stores a new picture in the global gallery under a collision-free slug derived from <paramref name="preferredName"/>.</summary>
    public static async Task<GalleryImage> WriteGlobalAsync(DataFolder data, string? preferredName, ReadOnlyMemory<byte> picture, string? contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        HashSet<string> reserved = await CollectReservedGlobalSlugsAsync(data, cancellationToken).ConfigureAwait(false);
        GalleryImage stored = await WriteGalleryAsync(GlobalFolderOf(data), GlobalScope, preferredName, picture, contentType, reserved, cancellationToken).ConfigureAwait(false);
        data.NotifyChanged(DataChangeKind.Settings);

        return stored;
    }

    private static async Task<HashSet<string>> CollectReservedGlobalSlugsAsync(DataFolder data, CancellationToken cancellationToken)
    {
        HashSet<string> reserved = [with(StringComparer.Ordinal), GlobalScope];
        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        AddTagValues(reserved, settings.ImageTags);
        DocumentListing<Character> characters = await data.Characters.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < characters.Items.Count; i++)
        {
            StoredDocument<Character> stored = characters.Items[i];
            AddTagValues(reserved, stored.Document.ImageTags);
            IReadOnlyList<GalleryImage> charImages = ListCharacter(data, stored.Id);

            for (var j = 0; j < charImages.Count; j++)
                _ = reserved.Add(charImages[j].Id);
        }

        DocumentListing<Blueprint> blueprints = await data.Blueprints.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < blueprints.Items.Count; i++)
        {
            StoredDocument<Blueprint> stored = blueprints.Items[i];
            AddTagValues(reserved, stored.Document.ImageTags);
            IReadOnlyList<GalleryImage> bpImages = ListBlueprint(data, stored.Id);

            for (var j = 0; j < bpImages.Count; j++)
                _ = reserved.Add(bpImages[j].Id);
        }

        return reserved;
    }

    private static void AddTagValues(HashSet<string> target, IReadOnlyDictionary<string, string> tags)
    {
        foreach ((_, var tag) in tags)
        {
            if (Slug.IsValidId(tag))
                _ = target.Add(tag);
        }
    }

    private static async Task<GalleryImage> WriteGalleryAsync(string folder, string scope, string? preferredName, ReadOnlyMemory<byte> picture, string? contentType, HashSet<string> reserved, CancellationToken cancellationToken)
    {
        var baseId = NormalizeId(preferredName, scope);
        var id = NextAvailableId(folder, baseId, reserved);
        _ = Directory.CreateDirectory(folder);
        await PictureFiles.WriteAsync(folder, id, picture, contentType, cancellationToken).ConfigureAwait(false);

        return new GalleryImage(id, $"{scope}.{id}", Path.GetFileName(PictureFiles.Find(folder, id)!));
    }

    private static string NormalizeId(string? rawName, string scope)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "image";

        var candidate = rawName.Trim();
        var ext = Path.GetExtension(candidate);

        if (ext.Length > 0 && IsImageExtension(ext))
            candidate = Path.GetFileNameWithoutExtension(candidate);

        return StripScopeAndSlug(candidate, scope) ?? "image";
    }

    private static string? StripScopeAndSlug(string rawCandidate, string scope)
    {
        var candidate = rawCandidate.Trim();
        var prefix = scope + ".";

        if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            candidate = candidate[prefix.Length..];

        var slug = Slug.Of(candidate);

        return slug.Length == 0 || string.Equals(slug, GlobalScope, StringComparison.OrdinalIgnoreCase) ? null : slug;
    }

    private static string NextAvailableId(string folder, string baseId, HashSet<string> reserved)
    {
        if (!reserved.Contains(baseId) && (!Directory.Exists(folder) || PictureFiles.Find(folder, baseId) is null))
            return baseId;

        for (var suffix = 2; ; suffix++)
        {
            var tag = "-" + suffix.ToString(CultureInfo.InvariantCulture);
            var trimmed = baseId.Length > 40 ? baseId[..40].TrimEnd('-') : baseId;
            var candidate = trimmed + tag;

            if (!reserved.Contains(candidate) && (!Directory.Exists(folder) || PictureFiles.Find(folder, candidate) is null))
                return candidate;
        }
    }

    /// <summary>Stores a new picture in <paramref name="characterId"/>'s gallery under a collision-free slug derived from <paramref name="preferredName"/>.</summary>
    public static async Task<GalleryImage> WriteCharacterAsync(DataFolder data, string characterId, string? preferredName, ReadOnlyMemory<byte> picture, string? contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(characterId) || !data.Characters.Exists(characterId))
            throw new ArgumentException($"'{characterId}' is not an existing character id.", nameof(characterId));

        HashSet<string> reserved = await CollectReservedCharacterSlugsAsync(data, characterId, cancellationToken).ConfigureAwait(false);
        GalleryImage stored = await WriteGalleryAsync(CharacterFolderOf(data, characterId), characterId, preferredName, picture, contentType, reserved, cancellationToken).ConfigureAwait(false);
        data.Characters.NotifyChanged(characterId);

        return stored;
    }

    private static async Task<HashSet<string>> CollectReservedCharacterSlugsAsync(DataFolder data, string characterId, CancellationToken cancellationToken)
    {
        HashSet<string> reserved = [with(StringComparer.Ordinal), GlobalScope];
        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        AddTagValues(reserved, settings.ImageTags);
        IReadOnlyList<GalleryImage> globalImages = ListGlobal(data);

        for (var i = 0; i < globalImages.Count; i++)
            _ = reserved.Add(globalImages[i].Id);

        if (await data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) is Character character)
            AddTagValues(reserved, character.ImageTags);

        return reserved;
    }

    /// <summary>Stores a new picture in <paramref name="blueprintId"/>'s gallery under a collision-free slug derived from <paramref name="preferredName"/>.</summary>
    public static async Task<GalleryImage> WriteBlueprintAsync(DataFolder data, string blueprintId, string? preferredName, ReadOnlyMemory<byte> picture, string? contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(blueprintId) || !data.Blueprints.Exists(blueprintId))
            throw new ArgumentException($"'{blueprintId}' is not an existing blueprint id.", nameof(blueprintId));

        HashSet<string> reserved = await CollectReservedBlueprintSlugsAsync(data, blueprintId, cancellationToken).ConfigureAwait(false);
        GalleryImage stored = await WriteGalleryAsync(BlueprintFolderOf(data, blueprintId), blueprintId, preferredName, picture, contentType, reserved, cancellationToken).ConfigureAwait(false);
        data.Blueprints.NotifyChanged(blueprintId);

        return stored;
    }

    private static async Task<HashSet<string>> CollectReservedBlueprintSlugsAsync(DataFolder data, string blueprintId, CancellationToken cancellationToken)
    {
        HashSet<string> reserved = [with(StringComparer.Ordinal), GlobalScope];
        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        AddTagValues(reserved, settings.ImageTags);
        IReadOnlyList<GalleryImage> globalImages = ListGlobal(data);

        for (var i = 0; i < globalImages.Count; i++)
            _ = reserved.Add(globalImages[i].Id);

        if (await data.Blueprints.ReadAsync(blueprintId, cancellationToken).ConfigureAwait(false) is Blueprint blueprint)
            AddTagValues(reserved, blueprint.ImageTags);

        return reserved;
    }

    /// <summary>Replaces the file of <paramref name="imageId"/> in the global gallery while keeping its slug id and assigned tag.</summary>
    public static async Task<GalleryImage?> ReplaceGlobalAsync(DataFolder data, string imageId, ReadOnlyMemory<byte> picture, string? contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        GalleryImage? replaced = await ReplaceInFolderAsync(GlobalFolderOf(data), GlobalScope, imageId, picture, contentType, settings.ImageTags, cancellationToken).ConfigureAwait(false);

        if (replaced is not null)
            data.NotifyChanged(DataChangeKind.Settings);

        return replaced;
    }

    private static async Task<GalleryImage?> ReplaceInFolderAsync(string folder, string scope, string imageId, ReadOnlyMemory<byte> picture, string? contentType, IReadOnlyDictionary<string, string>? imageTags, CancellationToken cancellationToken)
    {
        if (!Slug.IsValidId(imageId) || PictureFiles.Find(folder, imageId) is not string existingPath)
            return null;

        var previousTicks = File.GetLastWriteTimeUtc(existingPath).Ticks;
        await PictureFiles.WriteAsync(folder, imageId, picture, contentType, cancellationToken).ConfigureAwait(false);

        if (PictureFiles.Find(folder, imageId) is not string replacedPath)
            return null;

        // Guarantee a strictly newer write timestamp so versioned content URLs always invalidate client caches.
        var updatedTicks = File.GetLastWriteTimeUtc(replacedPath).Ticks;

        if (updatedTicks <= previousTicks)
            File.SetLastWriteTimeUtc(replacedPath, new DateTime(previousTicks + 1, DateTimeKind.Utc));

        return new GalleryImage(imageId, $"{scope}.{imageId}", Path.GetFileName(replacedPath), AssignedTagOf(imageTags, imageId));
    }

    /// <summary>Replaces the file of <paramref name="imageId"/> in <paramref name="characterId"/>'s gallery while keeping its slug id and assigned tag.</summary>
    public static async Task<GalleryImage?> ReplaceCharacterAsync(DataFolder data, string characterId, string imageId, ReadOnlyMemory<byte> picture, string? contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(characterId) || await data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) is not Character character)
            return null;

        GalleryImage? replaced = await ReplaceInFolderAsync(CharacterFolderOf(data, characterId), characterId, imageId, picture, contentType, character.ImageTags, cancellationToken).ConfigureAwait(false);

        if (replaced is not null)
            data.Characters.NotifyChanged(characterId);

        return replaced;
    }

    /// <summary>Replaces the file of <paramref name="imageId"/> in <paramref name="blueprintId"/>'s gallery while keeping its slug id and assigned tag.</summary>
    public static async Task<GalleryImage?> ReplaceBlueprintAsync(DataFolder data, string blueprintId, string imageId, ReadOnlyMemory<byte> picture, string? contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(blueprintId) || await data.Blueprints.ReadAsync(blueprintId, cancellationToken).ConfigureAwait(false) is not Blueprint blueprint)
            return null;

        GalleryImage? replaced = await ReplaceInFolderAsync(BlueprintFolderOf(data, blueprintId), blueprintId, imageId, picture, contentType, blueprint.ImageTags, cancellationToken).ConfigureAwait(false);

        if (replaced is not null)
            data.Blueprints.NotifyChanged(blueprintId);

        return replaced;
    }

    /// <summary>Assigns or clears an alias tag on <paramref name="imageId"/> in the global gallery, enforcing uniqueness across the global gallery and every character.</summary>
    public static async Task<GalleryTagResult> SetGlobalTagAsync(DataFolder data, string imageId, string? rawTag, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(imageId) || GlobalPathOf(data, imageId) is null)
            return new GalleryTagResult(null, Conflict: false, Invalid: true);

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        var folder = GlobalFolderOf(data);

        if (string.IsNullOrWhiteSpace(rawTag))
        {
            await data.WriteSettingsAsync(settings with { ImageTags = BuildUpdatedTags(folder, settings.ImageTags, imageId, null) }, cancellationToken).ConfigureAwait(false);
            return new GalleryTagResult(null, Conflict: false);
        }

        if (StripScopeAndSlug(rawTag, GlobalScope) is not string normalized)
            return new GalleryTagResult(null, Conflict: false, Invalid: true);

        if (HasCollision(ListGlobal(data, settings.ImageTags), normalized, excludedImageId: imageId))
            return new GalleryTagResult(null, Conflict: true);

        DocumentListing<Character> characters = await data.Characters.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < characters.Items.Count; i++)
        {
            StoredDocument<Character> stored = characters.Items[i];

            if (HasCollision(ListCharacter(data, stored.Id, stored.Document.ImageTags), normalized, excludedImageId: null))
                return new GalleryTagResult(null, Conflict: true);
        }

        DocumentListing<Blueprint> blueprints = await data.Blueprints.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < blueprints.Items.Count; i++)
        {
            StoredDocument<Blueprint> stored = blueprints.Items[i];

            if (HasCollision(ListBlueprint(data, stored.Id, stored.Document.ImageTags), normalized, excludedImageId: null))
                return new GalleryTagResult(null, Conflict: true);
        }

        await data.WriteSettingsAsync(settings with { ImageTags = BuildUpdatedTags(folder, settings.ImageTags, imageId, normalized) }, cancellationToken).ConfigureAwait(false);

        return new GalleryTagResult(normalized, Conflict: false);
    }

    private static bool HasCollision(IReadOnlyList<GalleryImage> images, string candidate, string? excludedImageId)
    {
        for (var i = 0; i < images.Count; i++)
        {
            GalleryImage existing = images[i];

            if (excludedImageId is not null && string.Equals(existing.Id, excludedImageId, StringComparison.Ordinal))
                continue;

            if (string.Equals(existing.Id, candidate, StringComparison.Ordinal)
                || string.Equals(existing.Tag, candidate, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyDictionary<string, string> BuildUpdatedTags(string folder, IReadOnlyDictionary<string, string> current, string targetImageId, string? newTag)
    {
        SortedDictionary<string, string> updated = [with(StringComparer.Ordinal)];

        foreach ((var id, var tag) in current)
        {
            if (!string.Equals(id, targetImageId, StringComparison.Ordinal)
                && Slug.IsValidId(id)
                && Slug.IsValidId(tag)
                && !string.Equals(tag, GlobalScope, StringComparison.OrdinalIgnoreCase)
                && PictureFiles.Find(folder, id) is not null)
            {
                updated[id] = tag;
            }
        }

        if (newTag is not null)
            updated[targetImageId] = newTag;

        return updated.Count == 0 ? FrozenDictionary<string, string>.Empty : updated;
    }

    /// <summary>Assigns or clears an alias tag on <paramref name="imageId"/> in <paramref name="characterId"/>'s gallery, enforcing uniqueness across that character and the global gallery.</summary>
    public static async Task<GalleryTagResult> SetCharacterTagAsync(DataFolder data, string characterId, string imageId, string? rawTag, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(characterId)
            || !Slug.IsValidId(imageId)
            || CharacterPathOf(data, characterId, imageId) is null
            || await data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) is not Character character)
        {
            return new GalleryTagResult(null, Conflict: false, Invalid: true);
        }

        var folder = CharacterFolderOf(data, characterId);

        if (string.IsNullOrWhiteSpace(rawTag))
        {
            await data.Characters.WriteAsync(characterId, character with { ImageTags = BuildUpdatedTags(folder, character.ImageTags, imageId, null) }, cancellationToken).ConfigureAwait(false);
            return new GalleryTagResult(null, Conflict: false);
        }

        if (StripScopeAndSlug(rawTag, characterId) is not string normalized)
            return new GalleryTagResult(null, Conflict: false, Invalid: true);

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

        if (HasCollision(ListGlobal(data, settings.ImageTags), normalized, excludedImageId: null)
            || HasCollision(ListCharacter(data, characterId, character.ImageTags), normalized, excludedImageId: imageId))
        {
            return new GalleryTagResult(null, Conflict: true);
        }

        await data.Characters.WriteAsync(characterId, character with { ImageTags = BuildUpdatedTags(folder, character.ImageTags, imageId, normalized) }, cancellationToken).ConfigureAwait(false);

        return new GalleryTagResult(normalized, Conflict: false);
    }

    /// <summary>Assigns or clears an alias tag on <paramref name="imageId"/> in <paramref name="blueprintId"/>'s gallery, enforcing uniqueness across that blueprint and the global gallery.</summary>
    public static async Task<GalleryTagResult> SetBlueprintTagAsync(DataFolder data, string blueprintId, string imageId, string? rawTag, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(blueprintId)
            || !Slug.IsValidId(imageId)
            || BlueprintPathOf(data, blueprintId, imageId) is null
            || await data.Blueprints.ReadAsync(blueprintId, cancellationToken).ConfigureAwait(false) is not Blueprint blueprint)
        {
            return new GalleryTagResult(null, Conflict: false, Invalid: true);
        }

        var folder = BlueprintFolderOf(data, blueprintId);

        if (string.IsNullOrWhiteSpace(rawTag))
        {
            await data.Blueprints.WriteAsync(blueprintId, blueprint with { ImageTags = BuildUpdatedTags(folder, blueprint.ImageTags, imageId, null) }, cancellationToken).ConfigureAwait(false);
            return new GalleryTagResult(null, Conflict: false);
        }

        if (StripScopeAndSlug(rawTag, blueprintId) is not string normalized)
            return new GalleryTagResult(null, Conflict: false, Invalid: true);

        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

        if (HasCollision(ListGlobal(data, settings.ImageTags), normalized, excludedImageId: null)
            || HasCollision(ListBlueprint(data, blueprintId, blueprint.ImageTags), normalized, excludedImageId: imageId))
        {
            return new GalleryTagResult(null, Conflict: true);
        }

        await data.Blueprints.WriteAsync(blueprintId, blueprint with { ImageTags = BuildUpdatedTags(folder, blueprint.ImageTags, imageId, normalized) }, cancellationToken).ConfigureAwait(false);

        return new GalleryTagResult(normalized, Conflict: false);
    }

    /// <summary>Deletes <paramref name="imageId"/> from the global gallery and removes any tag assigned to it.</summary>
    public static async Task DeleteGlobalAsync(DataFolder data, string imageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        DeleteGlobal(data, imageId);
        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

        if (settings.ImageTags.Count > 0)
            await data.WriteSettingsAsync(settings with { ImageTags = BuildUpdatedTags(GlobalFolderOf(data), settings.ImageTags, imageId, null) }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes <paramref name="imageId"/> from the global gallery.</summary>
    public static void DeleteGlobal(DataFolder data, string imageId)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (Slug.IsValidId(imageId))
        {
            PictureFiles.Delete(GlobalFolderOf(data), imageId);
            data.NotifyChanged(DataChangeKind.Settings);
        }
    }

    /// <summary>Deletes <paramref name="imageId"/> from <paramref name="characterId"/>'s gallery and removes any tag assigned to it.</summary>
    public static async Task DeleteCharacterAsync(DataFolder data, string characterId, string imageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        DeleteCharacter(data, characterId, imageId);

        if (Slug.IsValidId(characterId)
            && await data.Characters.ReadAsync(characterId, cancellationToken).ConfigureAwait(false) is Character character
            && character.ImageTags.Count > 0)
        {
            await data.Characters.WriteAsync(characterId, character with { ImageTags = BuildUpdatedTags(CharacterFolderOf(data, characterId), character.ImageTags, imageId, null) }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Deletes <paramref name="imageId"/> from <paramref name="characterId"/>'s gallery.</summary>
    public static void DeleteCharacter(DataFolder data, string characterId, string imageId)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (Slug.IsValidId(characterId) && Slug.IsValidId(imageId) && data.Characters.Exists(characterId))
        {
            PictureFiles.Delete(CharacterFolderOf(data, characterId), imageId);
            data.Characters.NotifyChanged(characterId);
        }
    }

    /// <summary>Deletes <paramref name="imageId"/> from <paramref name="blueprintId"/>'s gallery and removes any tag assigned to it.</summary>
    public static async Task DeleteBlueprintAsync(DataFolder data, string blueprintId, string imageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        DeleteBlueprint(data, blueprintId, imageId);

        if (Slug.IsValidId(blueprintId)
            && await data.Blueprints.ReadAsync(blueprintId, cancellationToken).ConfigureAwait(false) is Blueprint blueprint
            && blueprint.ImageTags.Count > 0)
        {
            await data.Blueprints.WriteAsync(blueprintId, blueprint with { ImageTags = BuildUpdatedTags(BlueprintFolderOf(data, blueprintId), blueprint.ImageTags, imageId, null) }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Deletes <paramref name="imageId"/> from <paramref name="blueprintId"/>'s gallery.</summary>
    public static void DeleteBlueprint(DataFolder data, string blueprintId, string imageId)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (Slug.IsValidId(blueprintId) && Slug.IsValidId(imageId) && data.Blueprints.Exists(blueprintId))
        {
            PictureFiles.Delete(BlueprintFolderOf(data, blueprintId), imageId);
            data.Blueprints.NotifyChanged(blueprintId);
        }
    }
}
