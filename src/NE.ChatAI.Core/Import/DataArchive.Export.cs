using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Settings;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Import;

public static partial class DataArchive
{
    /// <summary>Packs the selected <paramref name="scopes"/> of <paramref name="data"/> into a <c>.zip</c> archive.</summary>
    public static async Task<byte[]> ExportAsync(DataFolder data, DataArchiveScopes scopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        using MemoryStream buffer = new();
        await ExportAsync(data, scopes, buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <summary>Streams the selected <paramref name="scopes"/> of <paramref name="data"/> as a <c>.zip</c> archive into <paramref name="destination"/>.</summary>
    public static async Task ExportAsync(DataFolder data, DataArchiveScopes scopes, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(destination);

        ZipArchive archive = await ZipArchive.CreateAsync(destination, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken).ConfigureAwait(false);

        await using (archive.ConfigureAwait(false))
        {
            ArchiveManifest manifest = new()
            {
                Format = Document.CurrentFormat,
                Settings = scopes.HasFlag(DataArchiveScopes.Settings),
                Content = scopes.HasFlag(DataArchiveScopes.Content),
                Chats = scopes.HasFlag(DataArchiveScopes.Chats)
            };

            await WriteJsonEntryAsync(archive, ManifestFile, manifest, cancellationToken).ConfigureAwait(false);

            if (scopes != DataArchiveScopes.None)
            {
                AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
                await WriteJsonEntryAsync(archive, SettingsFile, ScopedSettings(settings, scopes), cancellationToken).ConfigureAwait(false);
            }

            if (scopes.HasFlag(DataArchiveScopes.Settings))
            {
                await AddRootBackgroundAsync(archive, data.Root, cancellationToken).ConfigureAwait(false);
                await AddPictureFolderAsync(archive, Path.Combine(data.Root, ImagesFolder), ImagesFolder, cancellationToken).ConfigureAwait(false);
                await AddStoreFilesAsync(archive, data.Root, ConnectionsFolder, cancellationToken).ConfigureAwait(false);
                await AddStoreFilesAsync(archive, data.Root, FormatsFolder, cancellationToken).ConfigureAwait(false);
                await AddStoreFilesAsync(archive, data.Root, SystemPromptsFolder, cancellationToken).ConfigureAwait(false);
                await AddStoreFilesAsync(archive, data.Root, PromptsFolder, cancellationToken).ConfigureAwait(false);
                await AddStoreFilesAsync(archive, data.Root, SamplersFolder, cancellationToken).ConfigureAwait(false);
                await AddStoreFilesAsync(archive, data.Root, ScenariosFolder, cancellationToken).ConfigureAwait(false);
            }

            if (scopes.HasFlag(DataArchiveScopes.Content))
            {
                await AddCardFoldersAsync(archive, data.Root, BlueprintsFolder, "blueprint", cancellationToken).ConfigureAwait(false);
                await AddCardFoldersAsync(archive, data.Root, CharactersFolder, "character", cancellationToken).ConfigureAwait(false);
                await AddCardFoldersAsync(archive, data.Root, PersonasFolder, "persona", cancellationToken).ConfigureAwait(false);
                await AddCardFoldersAsync(archive, data.Root, WorldsFolder, "world", cancellationToken).ConfigureAwait(false);
                await AddCardFoldersAsync(archive, data.Root, ProfilesFolder, "profile", cancellationToken).ConfigureAwait(false);
            }

            if (scopes.HasFlag(DataArchiveScopes.Chats))
                await AddChatFilesAsync(archive, data, cancellationToken).ConfigureAwait(false);
        }
    }

    private static AppSettings ScopedSettings(AppSettings settings, DataArchiveScopes scopes)
    {
        AppSettings normalized = settings.NormalizeTags();

        if (scopes.HasFlag(DataArchiveScopes.Settings))
        {
            return normalized with
            {
                Format = Document.CurrentFormat,
                PinHash = null,
                Persona = scopes.HasFlag(DataArchiveScopes.Content) ? normalized.Persona : null,
                LastChat = scopes.HasFlag(DataArchiveScopes.Chats) ? normalized.LastChat : null
            };
        }

        var includeContent = scopes.HasFlag(DataArchiveScopes.Content);

        return new AppSettings
        {
            Format = Document.CurrentFormat,
            Persona = includeContent ? normalized.Persona : null,
            LastChat = scopes.HasFlag(DataArchiveScopes.Chats) ? normalized.LastChat : null,
            Tags = includeContent ? normalized.Tags : []
        };
    }

    private static async Task WriteJsonEntryAsync<T>(ZipArchive archive, string entryPath, T value, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, DocumentJson.Options);
        ZipArchiveEntry entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        Stream output = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using (output.ConfigureAwait(false))
            await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AddRootBackgroundAsync(ZipArchive archive, string root, CancellationToken cancellationToken)
    {
        if (PictureFiles.Find(root, CardPictures.Background) is string path)
            await AddFileEntryAsync(archive, Path.GetFileName(path), path, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AddFileEntryAsync(ZipArchive archive, string entryPath, string filePath, CancellationToken cancellationToken)
    {
        FileStream input = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, StreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        await using (input.ConfigureAwait(false))
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
            Stream output = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using (output.ConfigureAwait(false))
                await input.CopyToAsync(output, StreamBufferSize, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task AddPictureFolderAsync(ZipArchive archive, string directory, string archivePrefix, CancellationToken cancellationToken, HashSet<string>? allowedIds = null)
    {
        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.EnumerateFiles(directory).OrderBy(static path => path, StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            var ext = Path.GetExtension(file);

            if (Slug.IsValidId(id) && PictureFiles.IsExtension(ext) && (allowedIds is null || allowedIds.Contains(id)))
                await AddFileEntryAsync(archive, $"{archivePrefix}/{id}{ext.ToLowerInvariant()}", file, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task AddStoreFilesAsync(ZipArchive archive, string root, string folderName, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(root, folderName);

        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.EnumerateFiles(directory, "*.json").OrderBy(static path => path, StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(file);

            if (Slug.IsValidId(id))
                await AddFileEntryAsync(archive, $"{folderName}/{id}.json", file, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task AddCardFoldersAsync(ZipArchive archive, string root, string folderName, string documentName, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(root, folderName);

        if (!Directory.Exists(directory))
            return;

        var documentFileName = documentName + ".json";

        foreach (var folder in Directory.EnumerateDirectories(directory).OrderBy(static path => path, StringComparer.Ordinal))
        {
            var id = Path.GetFileName(folder);

            if (!Slug.IsValidId(id) || !File.Exists(Path.Combine(folder, documentFileName)))
                continue;

            foreach (var file in Directory.EnumerateFiles(folder).OrderBy(static path => path, StringComparer.Ordinal))
            {
                var fileName = Path.GetFileName(file);

                if (IsAllowedCardFile(fileName, documentFileName))
                    await AddFileEntryAsync(archive, $"{folderName}/{id}/{fileName}", file, cancellationToken).ConfigureAwait(false);
            }

            if (folderName is CharactersFolder or BlueprintsFolder)
                await AddPictureFolderAsync(archive, Path.Combine(folder, ImagesFolder), $"{folderName}/{id}/{ImagesFolder}", cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsAllowedCardFile(string fileName, string documentFileName)
    {
        if (string.Equals(fileName, documentFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, CardImport.SourcePng, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, CardImport.SourceJson, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);

        return (string.Equals(stem, CardPictures.Avatar, StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, CardPictures.Background, StringComparison.OrdinalIgnoreCase))
            && PictureFiles.IsExtension(ext);
    }

    private static async Task AddChatFilesAsync(ZipArchive archive, DataFolder data, CancellationToken cancellationToken)
    {
        await AddStoreFilesAsync(archive, data.Root, ChatsFolder, cancellationToken).ConfigureAwait(false);

        var directory = Path.Combine(data.Root, ChatsFolder);

        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.EnumerateFiles(directory, "*.json").OrderBy(static path => path, StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(file);

            if (!Slug.IsValidId(id))
                continue;

            if (ChatPictures.PathOf(data, id) is string picturePath)
                await AddFileEntryAsync(archive, $"{ChatsFolder}/{Path.GetFileName(picturePath)}", picturePath, cancellationToken).ConfigureAwait(false);

            Chat? chat;

            try
            {
                chat = await data.Chats.ReadAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch (DocumentFormatException)
            {
                chat = null;
            }

            if (chat is not null)
            {
                HashSet<string> referenced = GalleryPictures.CollectReferencedChatMediaIds(chat.Visuals, id);

                if (referenced.Count > 0)
                    await AddPictureFolderAsync(archive, Path.Combine(directory, id, ImagesFolder), $"{ChatsFolder}/{id}/{ImagesFolder}", cancellationToken, referenced).ConfigureAwait(false);
            }
            else
            {
                await AddPictureFolderAsync(archive, Path.Combine(directory, id, ImagesFolder), $"{ChatsFolder}/{id}/{ImagesFolder}", cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
