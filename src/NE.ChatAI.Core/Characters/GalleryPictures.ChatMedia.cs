using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Chats;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Characters;

public static partial class GalleryPictures
{
    /// <summary>The file path of scenario-generated <paramref name="imageId"/> in <paramref name="chatId"/>'s media folder, or <c>null</c> when absent.</summary>
    public static string? ChatMediaPathOf(DataFolder data, string? chatId, string? imageId)
    {
        ArgumentNullException.ThrowIfNull(data);

        return Slug.IsValidId(chatId) && Slug.IsValidId(imageId) && data.Chats.Exists(chatId!)
            ? PictureFiles.Find(ChatFolderOf(data, chatId!), imageId!)
            : null;
    }

    /// <summary>The chat media directory (<c>data/chats/&lt;id&gt;/images</c>).</summary>
    public static string ChatFolderOf(DataFolder data, string chatId)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(chatId))
            throw new ArgumentException($"'{chatId}' is not a chat id.", nameof(chatId));

        return Path.Combine(data.Root, ChatsFolderName, chatId, ImagesFolderName);
    }

    /// <summary>Stores a scenario-generated image in <paramref name="chatId"/>'s media folder and returns its descriptor.</summary>
    public static async Task<GalleryImage> WriteChatMediaAsync(DataFolder data, string chatId, string? preferredName, ReadOnlyMemory<byte> picture, string? contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(chatId))
            throw new ArgumentException($"'{chatId}' is not a chat id.", nameof(chatId));

        var folder = ChatFolderOf(data, chatId);
        var stem = string.IsNullOrWhiteSpace(preferredName) ? "image" : Path.GetFileNameWithoutExtension(preferredName);
        string id;

        do
            id = Slug.NewId(stem);
        while (PictureFiles.Find(folder, id) is not null);

        _ = Directory.CreateDirectory(folder);
        await PictureFiles.WriteAsync(folder, id, picture, contentType, cancellationToken).ConfigureAwait(false);

        return new GalleryImage(id, $"{ChatPrefix}{chatId}/{id}", Path.GetFileName(PictureFiles.Find(folder, id)!));
    }

    /// <summary>Copies any chat-scoped media referenced by <paramref name="visuals"/> into <paramref name="targetChatId"/>'s media folder and rewrites their keys.</summary>
    public static IReadOnlyList<ChatVisual> CopyReferencedChatMedia(DataFolder data, IReadOnlyList<ChatVisual> visuals, string targetChatId)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(visuals);

        if (visuals.Count == 0 || !Slug.IsValidId(targetChatId))
            return visuals;

        List<ChatVisual>? updated = null;

        for (var i = 0; i < visuals.Count; i++)
        {
            ChatVisual visual = visuals[i];

            if (!TryParseChatMediaKey(visual.Image, out var sourceChatId, out var imageId))
            {
                updated?.Add(visual);
                continue;
            }

            updated ??= ChatEditing.CopyPrefix(visuals, i);

            if (ChatMediaPathOf(data, sourceChatId, imageId) is string sourcePath)
            {
                var targetFolder = ChatFolderOf(data, targetChatId);
                _ = Directory.CreateDirectory(targetFolder);
                PictureFiles.Delete(targetFolder, imageId);
                AtomicFile.Copy(sourcePath, Path.Combine(targetFolder, imageId + Path.GetExtension(sourcePath).ToLowerInvariant()));
                updated.Add(visual with { Image = $"{ChatPrefix}{targetChatId}/{imageId}" });
            }
            else
            {
                updated.Add(visual);
            }
        }

        return updated ?? visuals;
    }

    private static bool TryParseChatMediaKey(string? key, out string chatId, out string imageId)
    {
        chatId = string.Empty;
        imageId = string.Empty;

        if (key is null || !key.StartsWith(ChatPrefix, StringComparison.Ordinal))
            return false;

        var rest = key[ChatPrefix.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);

        if (slash <= 0 || slash >= rest.Length - 1)
            return false;

        var candidateChat = rest[..slash];
        var candidateImage = rest[(slash + 1)..];

        if (!Slug.IsValidId(candidateChat) || !Slug.IsValidId(candidateImage))
            return false;

        chatId = candidateChat;
        imageId = candidateImage;
        return true;
    }

    /// <summary>Deletes <paramref name="chatId"/>'s media folder when the chat is removed.</summary>
    public static void DeleteChatMedia(DataFolder data, string chatId)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(chatId))
            return;

        var chatFolder = Path.Combine(data.Root, ChatsFolderName, chatId);

        if (Directory.Exists(chatFolder))
            Directory.Delete(chatFolder, recursive: true);
    }

    /// <summary>Deletes a single scenario-generated image from <paramref name="chatId"/>'s media folder.</summary>
    public static void DeleteChatMediaImage(DataFolder data, string chatId, string imageId)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (!Slug.IsValidId(chatId) || !Slug.IsValidId(imageId))
            return;

        var folder = ChatFolderOf(data, chatId);

        if (!Directory.Exists(folder))
            return;

        PictureFiles.Delete(folder, imageId);
        PruneEmptyChatMediaFolders(data, chatId, folder);
    }

    private static void PruneEmptyChatMediaFolders(DataFolder data, string chatId, string imagesFolder)
    {
        if (Directory.Exists(imagesFolder) && !Directory.EnumerateFileSystemEntries(imagesFolder).GetEnumerator().MoveNext())
            Directory.Delete(imagesFolder);

        var chatFolder = Path.Combine(data.Root, ChatsFolderName, chatId);

        if (Directory.Exists(chatFolder) && !Directory.EnumerateFileSystemEntries(chatFolder).GetEnumerator().MoveNext())
            Directory.Delete(chatFolder);
    }

    /// <summary>Deletes any files in <paramref name="chatId"/>'s media folder not referenced by <paramref name="visuals"/>.</summary>
    public static void SweepUnreferencedChatMedia(DataFolder data, string chatId, IReadOnlyList<ChatVisual> visuals)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(visuals);

        if (!Slug.IsValidId(chatId))
            return;

        var folder = ChatFolderOf(data, chatId);

        if (!Directory.Exists(folder))
            return;

        HashSet<string> referenced = CollectReferencedChatMediaIds(visuals, chatId);

        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var id = Path.GetFileNameWithoutExtension(file);

            if (!Slug.IsValidId(id) || !referenced.Contains(id))
                AtomicFile.DeleteFile(file);
        }

        PruneEmptyChatMediaFolders(data, chatId, folder);
    }

    /// <summary>Collects the chat-media image ids referenced by <paramref name="visuals"/> inside <paramref name="chatId"/>.</summary>
    public static HashSet<string> CollectReferencedChatMediaIds(IReadOnlyList<ChatVisual> visuals, string chatId)
    {
        ArgumentNullException.ThrowIfNull(visuals);
        HashSet<string> referenced = [with(StringComparer.Ordinal)];

        for (var i = 0; i < visuals.Count; i++)
        {
            if (TryParseChatMediaKey(visuals[i].Image, out var targetChat, out var imageId) && string.Equals(targetChat, chatId, StringComparison.Ordinal))
                _ = referenced.Add(imageId);
        }

        return referenced;
    }
}
