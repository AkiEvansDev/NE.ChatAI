using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Characters;

/// <summary>Stores named pictures (<c>.webp</c>, <c>.png</c>, <c>.jpg</c>, <c>.jpeg</c>) in a directory, replacing any previous extension under the same stem.</summary>
public static class PictureFiles
{
    private static readonly string[] Extensions = [".webp", ".png", ".jpg", ".jpeg"];

    /// <summary>Whether <paramref name="extension"/> is one of the supported picture file extensions.</summary>
    public static bool IsExtension(string extension)
    {
        ArgumentNullException.ThrowIfNull(extension);

        for (var i = 0; i < Extensions.Length; i++)
        {
            if (extension.Equals(Extensions[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>The picture's file, or <c>null</c> when the folder holds none under <paramref name="name"/>.</summary>
    public static string? Find(string folder, string name)
    {
        foreach (var extension in Extensions)
        {
            var path = Path.Combine(folder, name + extension);

            if (File.Exists(path))
                return path;
        }

        return null;
    }

    /// <summary>Keeps <paramref name="picture"/> under <paramref name="name"/>, in place of the one before whatever its type.</summary>
    public static async Task WriteAsync(string folder, string name, ReadOnlyMemory<byte> picture, string? contentType, CancellationToken cancellationToken)
    {
        var kept = name + ExtensionOf(contentType);

        await AtomicFile.WriteAsync(Path.Combine(folder, kept), picture, cancellationToken).ConfigureAwait(false);

        foreach (var extension in Extensions)
        {
            if (name + extension != kept)
                AtomicFile.DeleteFile(Path.Combine(folder, name + extension));
        }
    }

    private static string ExtensionOf(string? contentType)
        => contentType?.ToUpperInvariant() switch
        {
            "IMAGE/WEBP" => ".webp",
            "IMAGE/JPEG" => ".jpg",
            _ => ".png"
        };

    /// <summary>Takes the picture of that name away, whatever its type.</summary>
    public static void Delete(string folder, string name)
    {
        if (!Directory.Exists(folder))
            return;

        foreach (var extension in Extensions)
            AtomicFile.DeleteFile(Path.Combine(folder, name + extension));
    }
}

/// <summary>A card's own pictures in its folder: its avatar, its chat background and its gallery.</summary>
public static class CardPictures
{
    public const string Avatar = "avatar";
    public const string AvatarThumbnail = "avatar-thumb";
    public const string Background = "background";
    public const int AvatarThumbnailSize = 128;

    /// <summary>The card's picture of that name, or <c>null</c> for a card that has none or is not there.</summary>
    public static string? PathOf<T>(DocumentStore<T> store, string id, string name) where T : NamedDocument
    {
        ArgumentNullException.ThrowIfNull(store);

        return Slug.IsValidId(id) && store.Exists(id) ? PictureFiles.Find(store.FolderOf(id), name) : null;
    }

    /// <summary>Resolves the card's compact avatar thumbnail path, generating <c>avatar-thumb.png</c> from a larger <c>avatar.png</c> on demand.</summary>
    public static async Task<string?> ResolveAvatarThumbnailPathAsync<T>(DocumentStore<T> store, string id, CancellationToken cancellationToken) where T : NamedDocument
    {
        ArgumentNullException.ThrowIfNull(store);

        if (PathOf(store, id, Avatar) is not string avatarPath)
            return null;

        FileInfo avatarInfo = new(avatarPath);

        if (!avatarInfo.Exists)
            return null;

        var thumbPath = Path.Combine(store.FolderOf(id), AvatarThumbnail + ".png");
        FileInfo thumbInfo = new(thumbPath);

        if (thumbInfo.Exists && thumbInfo.LastWriteTimeUtc >= avatarInfo.LastWriteTimeUtc)
            return thumbPath;

        if (!avatarPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return avatarPath;

        byte[] sourceBytes;

        try
        {
            sourceBytes = await AtomicFile.ReadBytesAsync(avatarPath, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }

        if (PngThumbnails.TryCreate(sourceBytes, AvatarThumbnailSize) is not byte[] thumbnail)
            return avatarPath;

        try
        {
            await AtomicFile.WriteAsync(thumbPath, thumbnail, cancellationToken).ConfigureAwait(false);
            return thumbPath;
        }
        catch (IOException)
        {
            return File.Exists(thumbPath) ? thumbPath : avatarPath;
        }
    }

    /// <summary>Keeps <paramref name="picture"/> as the card's picture of that name.</summary>
    public static async Task WriteAsync<T>(DocumentStore<T> store, string id, string name, ReadOnlyMemory<byte> picture, string? contentType, CancellationToken cancellationToken) where T : NamedDocument
    {
        ArgumentNullException.ThrowIfNull(store);

        var folder = store.FolderOf(id);
        await PictureFiles.WriteAsync(folder, name, picture, contentType, cancellationToken).ConfigureAwait(false);

        if (string.Equals(name, Avatar, StringComparison.Ordinal))
        {
            if (PngThumbnails.TryCreate(picture.Span, AvatarThumbnailSize) is byte[] thumbnail)
                await PictureFiles.WriteAsync(folder, AvatarThumbnail, thumbnail, "image/png", cancellationToken).ConfigureAwait(false);
            else
                PictureFiles.Delete(folder, AvatarThumbnail);
        }

        store.NotifyChanged(id);
    }

    /// <summary>Copies the card's avatar, background and gallery images from <paramref name="sourceId"/> to <paramref name="targetId"/>.</summary>
    public static void Copy<T>(DocumentStore<T> store, string sourceId, string targetId) where T : NamedDocument
    {
        ArgumentNullException.ThrowIfNull(store);

        if (!Slug.IsValidId(sourceId)
            || !Slug.IsValidId(targetId)
            || string.Equals(sourceId, targetId, StringComparison.Ordinal)
            || !store.Exists(sourceId)
            || !store.Exists(targetId))
        {
            return;
        }

        var targetFolder = store.FolderOf(targetId);

        foreach (var name in (string[])[Avatar, AvatarThumbnail, Background])
        {
            if (PathOf(store, sourceId, name) is string sourcePath)
            {
                PictureFiles.Delete(targetFolder, name);
                AtomicFile.Copy(sourcePath, Path.Combine(targetFolder, Path.GetFileName(sourcePath)));
            }
        }

        var sourceGallery = Path.Combine(store.FolderOf(sourceId), GalleryPictures.ImagesFolderName);

        if (Directory.Exists(sourceGallery))
        {
            var targetGallery = Path.Combine(targetFolder, GalleryPictures.ImagesFolderName);
            _ = Directory.CreateDirectory(targetGallery);

            foreach (var file in Directory.EnumerateFiles(sourceGallery))
            {
                var fileName = Path.GetFileName(file);
                var id = Path.GetFileNameWithoutExtension(fileName);
                var ext = Path.GetExtension(fileName);

                if (Slug.IsValidId(id) && PictureFiles.IsExtension(ext))
                {
                    PictureFiles.Delete(targetGallery, id);
                    AtomicFile.Copy(file, Path.Combine(targetGallery, id + ext.ToLowerInvariant()));
                }
            }
        }

        store.NotifyChanged(targetId);
    }

    /// <summary>Takes the card's picture of that name away; without an avatar it is drawn with the person's glyph.</summary>
    public static void Delete<T>(DocumentStore<T> store, string id, string name) where T : NamedDocument
    {
        ArgumentNullException.ThrowIfNull(store);

        var folder = store.FolderOf(id);
        PictureFiles.Delete(folder, name);

        if (string.Equals(name, Avatar, StringComparison.Ordinal))
            PictureFiles.Delete(folder, AvatarThumbnail);

        store.NotifyChanged(id);
    }
}
