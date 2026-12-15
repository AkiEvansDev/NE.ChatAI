using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Connections;
using NE.ChatAI.Settings;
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
public sealed record DataArchiveImportSummary(bool Settings, int Presets, int Characters, int Personas, int Worlds, int Chats, int Profiles = 0, bool Blueprint = false)
{
    public bool IsEmpty => !Settings && Presets == 0 && Characters == 0 && Personas == 0 && Worlds == 0 && Chats == 0 && Profiles == 0 && !Blueprint;
}

/// <summary>Packs selected parts of a <see cref="DataFolder"/> into a <c>.zip</c> archive and restores them back in place.</summary>
public static class DataArchive
{
    public const string ManifestFile = "chatai-export.json";
    public const long MaxExpandedBytes = 256L * 1024 * 1024;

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

    /// <summary>Packs the selected <paramref name="scopes"/> of <paramref name="data"/> into a <c>.zip</c> archive.</summary>
    public static async Task<byte[]> ExportAsync(DataFolder data, DataArchiveScopes scopes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        using MemoryStream buffer = new();

        using (ZipArchive archive = new(buffer, ZipArchiveMode.Create, leaveOpen: true))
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

        return buffer.ToArray();
    }

    private static AppSettings ScopedSettings(AppSettings settings, DataArchiveScopes scopes)
    {
        if (scopes.HasFlag(DataArchiveScopes.Settings))
        {
            return settings with
            {
                Format = Document.CurrentFormat,
                PinHash = null,
                Persona = scopes.HasFlag(DataArchiveScopes.Content) ? settings.Persona : null,
                LastChat = scopes.HasFlag(DataArchiveScopes.Chats) ? settings.LastChat : null
            };
        }

        var includeContent = scopes.HasFlag(DataArchiveScopes.Content);

        return new AppSettings
        {
            Format = Document.CurrentFormat,
            Persona = includeContent ? settings.Persona : null,
            LastChat = scopes.HasFlag(DataArchiveScopes.Chats) ? settings.LastChat : null,
            Tags = includeContent ? settings.Tags : [],
            PersonaTags = includeContent ? settings.PersonaTags : [],
            WorldTags = includeContent ? settings.WorldTags : []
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
        var bytes = await AtomicFile.ReadBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        ZipArchiveEntry entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        Stream output = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using (output.ConfigureAwait(false))
            await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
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

            if (folderName == CharactersFolder)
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

    /// <summary>Restores the documents, pictures and settings inside <paramref name="archiveBytes"/> into <paramref name="data"/>, overwriting matching ids.</summary>
    public static async Task<DataArchiveImportSummary> ImportAsync(DataFolder data, ReadOnlyMemory<byte> archiveBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);

        Dictionary<string, byte[]> entries = StripCommonRootFolder(await ReadEntriesAsync(archiveBytes, cancellationToken).ConfigureAwait(false));
        ArchiveManifest? explicitManifest = entries.TryGetValue(ManifestFile, out var manifestBytes) ? DocumentJson.TryRead<ArchiveManifest>(manifestBytes) : null;

        if (entries.ContainsKey(ManifestFile) && explicitManifest is null)
            return new DataArchiveImportSummary(false, 0, 0, 0, 0, 0);

        AppSettings? incomingSettings = entries.TryGetValue(SettingsFile, out var settingsBytes) ? DocumentJson.TryRead<AppSettings>(settingsBytes) : null;
        ArchiveManifest manifest = explicitManifest ?? new ArchiveManifest
        {
            Settings = incomingSettings is not null,
            Content = true,
            Chats = true
        };
        var placeholderConnectionId = manifest.Settings ? await FindDefaultConnectionPlaceholderAsync(data, cancellationToken).ConfigureAwait(false) : null;

        (string FileName, byte[] Content)? rootBackground = null;
        var globalImagesImported = false;
        var presets = 0;
        var characters = 0;
        var personas = 0;
        var worlds = 0;
        var profiles = 0;
        var blueprintImported = false;
        var chats = 0;
        List<string> importedConnections = [];
        HashSet<string> validCards = [with(StringComparer.Ordinal)];
        List<(string Folder, string Id, string FileName, byte[] Content)> companionFiles = [];
        List<(string CharId, string ImageId, string Ext, byte[] Content)> characterImages = [];
        List<(string BlueprintId, string ImageId, string Ext, byte[] Content)> blueprintImages = [];
        List<(string Id, string Ext, byte[] Content)> chatPictures = [];
        List<(string ChatId, string ImageId, string Ext, byte[] Content)> chatMedia = [];

        foreach ((var path, var content) in entries.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (path is ManifestFile or SettingsFile)
                continue;

            var parts = path.Split('/');

            if (parts.Length == 1)
            {
                if (manifest.Content && string.Equals(parts[0], LegacyBlueprintFile, StringComparison.OrdinalIgnoreCase) && DocumentJson.TryRead<Blueprint>(content) is Blueprint legacyBlueprint)
                {
                    var legacyName = string.IsNullOrWhiteSpace(legacyBlueprint.Name) ? Blueprint.DefaultName : legacyBlueprint.Name.Trim();
                    DocumentListing<Blueprint> existingBlueprints = await data.Blueprints.ListAsync(cancellationToken).ConfigureAwait(false);
                    var existingId = existingBlueprints.Items.FirstOrDefault(item => string.Equals(item.Document.Name, legacyName, StringComparison.OrdinalIgnoreCase))?.Id;

                    if (existingId is not null)
                        await data.Blueprints.WriteAsync(existingId, legacyBlueprint with { Name = legacyName }, cancellationToken).ConfigureAwait(false);
                    else
                        _ = await data.Blueprints.CreateAsync(legacyBlueprint with { Name = legacyName }, cancellationToken).ConfigureAwait(false);

                    blueprintImported = true;
                    continue;
                }

                var stem = Path.GetFileNameWithoutExtension(parts[0]);
                var ext = Path.GetExtension(parts[0]);

                if (manifest.Settings && string.Equals(stem, CardPictures.Background, StringComparison.OrdinalIgnoreCase) && PictureFiles.IsExtension(ext))
                    rootBackground = (CardPictures.Background + ext.ToLowerInvariant(), content);

                continue;
            }

            if (parts.Length == 2 && parts[1].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var id = Path.GetFileNameWithoutExtension(parts[1]);

                if (!Slug.IsValidId(id))
                    continue;

                if (parts[0] == ChatsFolder)
                {
                    if (manifest.Chats && await ImportChatEntryAsync(data, id, content, cancellationToken).ConfigureAwait(false))
                        chats++;
                }
                else if (parts[0] == BlueprintsFolder)
                {
                    if (manifest.Content && DocumentJson.TryRead<Blueprint>(content) is Blueprint incomingBlueprint)
                    {
                        var blueprintName = string.IsNullOrWhiteSpace(incomingBlueprint.Name) ? Blueprint.DefaultName : incomingBlueprint.Name.Trim();
                        await data.Blueprints.WriteAsync(id, incomingBlueprint with { Name = blueprintName }, cancellationToken).ConfigureAwait(false);
                        blueprintImported = true;
                    }
                }
                else if (manifest.Settings && await ImportPresetEntryAsync(data, parts[0], id, content, cancellationToken).ConfigureAwait(false))
                {
                    presets++;

                    if (parts[0] == ConnectionsFolder)
                        importedConnections.Add(id);
                }

                continue;
            }

            if (parts.Length == 2 && parts[0] == ImagesFolder && manifest.Settings)
            {
                var id = Path.GetFileNameWithoutExtension(parts[1]);
                var ext = Path.GetExtension(parts[1]);

                if (Slug.IsValidId(id) && PictureFiles.IsExtension(ext))
                {
                    var globalFolder = GalleryPictures.GlobalFolderOf(data);
                    _ = Directory.CreateDirectory(globalFolder);
                    PictureFiles.Delete(globalFolder, id);
                    await AtomicFile.WriteAsync(Path.Combine(globalFolder, id + ext.ToLowerInvariant()), content, cancellationToken).ConfigureAwait(false);
                    globalImagesImported = true;
                }

                continue;
            }

            if (parts.Length == 2 && parts[0] == ChatsFolder && manifest.Chats)
            {
                var id = Path.GetFileNameWithoutExtension(parts[1]);
                var ext = Path.GetExtension(parts[1]);

                if (Slug.IsValidId(id) && PictureFiles.IsExtension(ext))
                    chatPictures.Add((id, ext.ToLowerInvariant(), content));

                continue;
            }

            if (parts.Length == 3 && manifest.Content && Slug.IsValidId(parts[1]))
            {
                (var imported, var kind) = await ImportCardDocumentAsync(data, parts[0], parts[1], parts[2], content, cancellationToken).ConfigureAwait(false);

                if (imported)
                {
                    _ = validCards.Add($"{parts[0]}/{parts[1]}");

                    if (kind == CharactersFolder)
                        characters++;
                    else if (kind == PersonasFolder)
                        personas++;
                    else if (kind == WorldsFolder)
                        worlds++;
                    else if (kind == ProfilesFolder)
                        profiles++;
                    else if (kind == BlueprintsFolder)
                        blueprintImported = true;
                }
                else
                {
                    companionFiles.Add((parts[0], parts[1], parts[2], content));
                }

                continue;
            }

            if (parts.Length == 4 && parts[2] == ImagesFolder && Slug.IsValidId(parts[1]))
            {
                var imageId = Path.GetFileNameWithoutExtension(parts[3]);
                var ext = Path.GetExtension(parts[3]);

                if (!Slug.IsValidId(imageId) || !PictureFiles.IsExtension(ext))
                    continue;

                if (parts[0] == CharactersFolder && manifest.Content)
                    characterImages.Add((parts[1], imageId, ext.ToLowerInvariant(), content));
                else if (parts[0] == BlueprintsFolder && manifest.Content)
                    blueprintImages.Add((parts[1], imageId, ext.ToLowerInvariant(), content));
                else if (parts[0] == ChatsFolder && manifest.Chats)
                    chatMedia.Add((parts[1], imageId, ext.ToLowerInvariant(), content));
            }
        }

        foreach ((var folder, var id, var fileName, var content) in companionFiles)
        {
            if (validCards.Contains($"{folder}/{id}") || CardExists(data, folder, id))
                await ImportCardFileAsync(data, folder, id, fileName, content, cancellationToken).ConfigureAwait(false);
        }

        foreach ((var charId, var imageId, var ext, var content) in characterImages)
        {
            if (validCards.Contains($"{CharactersFolder}/{charId}") || data.Characters.Exists(charId))
            {
                var charGalleryFolder = GalleryPictures.CharacterFolderOf(data, charId);
                _ = Directory.CreateDirectory(charGalleryFolder);
                PictureFiles.Delete(charGalleryFolder, imageId);
                await AtomicFile.WriteAsync(Path.Combine(charGalleryFolder, imageId + ext), content, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach ((var bpId, var imageId, var ext, var content) in blueprintImages)
        {
            if (validCards.Contains($"{BlueprintsFolder}/{bpId}") || data.Blueprints.Exists(bpId))
            {
                var bpGalleryFolder = GalleryPictures.BlueprintFolderOf(data, bpId);
                _ = Directory.CreateDirectory(bpGalleryFolder);
                PictureFiles.Delete(bpGalleryFolder, imageId);
                await AtomicFile.WriteAsync(Path.Combine(bpGalleryFolder, imageId + ext), content, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach ((var id, var ext, var content) in chatPictures)
        {
            if (data.Chats.Exists(id))
            {
                ChatPictures.Delete(data, id);
                await AtomicFile.WriteAsync(Path.Combine(data.Root, ChatsFolder, id + ext), content, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach ((var chatId, var imageId, var ext, var content) in chatMedia)
        {
            if (data.Chats.Exists(chatId))
            {
                var mediaFolder = GalleryPictures.ChatFolderOf(data, chatId);
                _ = Directory.CreateDirectory(mediaFolder);
                PictureFiles.Delete(mediaFolder, imageId);
                await AtomicFile.WriteAsync(Path.Combine(mediaFolder, imageId + ext), content, cancellationToken).ConfigureAwait(false);
            }
        }

        // Replace an untouched first-start connection when an older archive brings connections under a different slug.
        var replacedConnectionId = placeholderConnectionId is not null
            && importedConnections.Count > 0
            && !importedConnections.Contains(placeholderConnectionId, StringComparer.Ordinal)
            && data.Connections.Delete(placeholderConnectionId)
            ? placeholderConnectionId
            : null;
        var fallbackConnectionId = replacedConnectionId is not null ? importedConnections[0] : null;
        var settingsApplied = await ApplySettingsAsync(data, manifest, incomingSettings, rootBackground, replacedConnectionId, fallbackConnectionId, cancellationToken).ConfigureAwait(false) || globalImagesImported;

        if (manifest.Content || manifest.Settings)
            await SanitizeCharacterImageTagsAsync(data, cancellationToken).ConfigureAwait(false);

        data.InvalidateCaches();

        if (presets > 0)
        {
            await Profiles.MoveSystemPromptsOutAsync(data, cancellationToken).ConfigureAwait(false);
            await Profiles.MoveNotePlacementOutAsync(data, cancellationToken).ConfigureAwait(false);
            await Profiles.UpgradeBuiltInDocumentsAsync(data, cancellationToken).ConfigureAwait(false);
            await Profiles.UpgradeLegacyScenariosAsync(data, cancellationToken).ConfigureAwait(false);
        }

        if (manifest.Content)
            await data.MigrateLegacyBlueprintsAsync(cancellationToken).ConfigureAwait(false);

        if (presets > 0 || characters > 0 || personas > 0 || worlds > 0 || profiles > 0 || blueprintImported)
            await DocumentRenames.SyncAllIdsAsync(data, cancellationToken).ConfigureAwait(false);

        return new DataArchiveImportSummary(settingsApplied, presets, characters, personas, worlds, chats, profiles, blueprintImported);
    }

    private static async Task<Dictionary<string, byte[]>> ReadEntriesAsync(ReadOnlyMemory<byte> archiveBytes, CancellationToken cancellationToken)
    {
        Dictionary<string, byte[]> entries = [with(StringComparer.Ordinal)];

        try
        {
            using MemoryStream input = new(archiveBytes.ToArray(), writable: false);
            using ZipArchive archive = new(input, ZipArchiveMode.Read, leaveOpen: false);
            long totalBytes = 0;

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (NormalizeEntryPath(entry.FullName) is not string path)
                    continue;

                Stream stream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);

                await using (stream.ConfigureAwait(false))
                {
                    using MemoryStream buffer = new();
                    var chunk = new byte[8192];
                    int read;

                    while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        totalBytes += read;

                        if (totalBytes > MaxExpandedBytes)
                            return [];

                        await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }

                    entries[path] = buffer.ToArray();
                }
            }
        }
        catch (InvalidDataException)
        {
            return [];
        }

        return entries;
    }

    private static string? NormalizeEntryPath(string fullName)
    {
        var normalized = fullName.Replace('\\', '/').Trim('/');

        if (normalized.Length == 0 || fullName.EndsWith('/', StringComparison.Ordinal) || fullName.EndsWith('\\', StringComparison.Ordinal) || normalized.Contains(':', StringComparison.Ordinal))
            return null;

        var parts = normalized.Split('/');

        return parts.Any(static part => part.Length == 0 || part is "." or "..") ? null : normalized;
    }

    private static Dictionary<string, byte[]> StripCommonRootFolder(Dictionary<string, byte[]> entries)
    {
        if (entries.Count == 0 || entries.Keys.Any(static path => IsKnownRootSegment(path.Split('/')[0])))
            return entries;

        var firstSegments = entries.Keys.Select(static path => path.Split('/')[0]).Distinct(StringComparer.Ordinal).ToArray();

        if (firstSegments.Length != 1)
            return entries;

        var prefix = firstSegments[0] + "/";
        Dictionary<string, byte[]> stripped = [with(StringComparer.Ordinal)];

        foreach ((var path, var content) in entries)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length)
                stripped[path[prefix.Length..]] = content;
        }

        return stripped;
    }

    private static bool IsKnownRootSegment(string segment)
        => segment is ManifestFile or SettingsFile or LegacyBlueprintFile or BlueprintsFolder or ConnectionsFolder or FormatsFolder or SystemPromptsFolder or PromptsFolder or SamplersFolder or ScenariosFolder or ImagesFolder or CharactersFolder or PersonasFolder or WorldsFolder or ProfilesFolder or ChatsFolder
            || (string.Equals(Path.GetFileNameWithoutExtension(segment), CardPictures.Background, StringComparison.OrdinalIgnoreCase) && PictureFiles.IsExtension(Path.GetExtension(segment)));

    private static async Task<string?> FindDefaultConnectionPlaceholderAsync(DataFolder data, CancellationToken cancellationToken)
    {
        IReadOnlyList<StoredDocument<ConnectionProfile>> existing = (await data.Connections.ListAsync(cancellationToken).ConfigureAwait(false)).Items;

        if (existing.Count != 1)
            return null;

        StoredDocument<ConnectionProfile> single = existing[0];
        ConnectionProfile connection = single.Document;

        return string.Equals(single.Id, DefaultDocuments.ConnectionId, StringComparison.Ordinal)
            && connection.Name == "koboldcpp"
            && connection.Backend == BackendKind.KoboldCpp
            && connection.Address == DefaultKoboldAddress
            && connection.Secret is null
            && connection.ContextLength == new ContextLength()
            && connection.Instruct == DefaultDocuments.FormatId
            && connection.SystemPrompt == DefaultDocuments.SystemPromptId
            && connection.Prompt == DefaultDocuments.PromptId
            && connection.Samplers == DefaultDocuments.SamplersId
            && connection.Extra is null
            ? single.Id
            : null;
    }

    private static Task<bool> ImportChatEntryAsync(DataFolder data, string id, byte[] content, CancellationToken cancellationToken)
        => WriteVerifiedAsync(data.Chats, id, content, cancellationToken);

    private static async Task<bool> WriteVerifiedAsync<T>(DocumentStore<T> store, string id, byte[] content, CancellationToken cancellationToken) where T : NamedDocument
    {
        if (DocumentJson.TryRead<T>(content) is not T document)
            return false;

        await store.WriteAsync(id, document, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static Task<bool> ImportPresetEntryAsync(DataFolder data, string folder, string id, byte[] content, CancellationToken cancellationToken)
        => folder switch
        {
            ConnectionsFolder => WriteVerifiedAsync(data.Connections, id, content, cancellationToken),
            FormatsFolder => WriteVerifiedAsync(data.ModelFormats, id, content, cancellationToken),
            SystemPromptsFolder => WriteVerifiedAsync(data.SystemPrompts, id, content, cancellationToken),
            PromptsFolder => WriteVerifiedAsync(data.Prompts, id, content, cancellationToken),
            SamplersFolder => WriteVerifiedAsync(data.Samplers, id, content, cancellationToken),
            ScenariosFolder => WriteVerifiedAsync(data.Scenarios, id, content, cancellationToken),
            _ => Task.FromResult(false)
        };

    private static async Task<(bool Imported, string? Kind)> ImportCardDocumentAsync(DataFolder data, string folder, string id, string fileName, byte[] content, CancellationToken cancellationToken)
    {
        if (folder == CharactersFolder && string.Equals(fileName, "character.json", StringComparison.OrdinalIgnoreCase))
            return (await WriteVerifiedAsync(data.Characters, id, content, cancellationToken).ConfigureAwait(false), CharactersFolder);

        if (folder == PersonasFolder && string.Equals(fileName, "persona.json", StringComparison.OrdinalIgnoreCase))
            return (await WriteVerifiedAsync(data.Personas, id, content, cancellationToken).ConfigureAwait(false), PersonasFolder);

        if (folder == WorldsFolder && string.Equals(fileName, "world.json", StringComparison.OrdinalIgnoreCase))
            return (await WriteVerifiedAsync(data.Worlds, id, content, cancellationToken).ConfigureAwait(false), WorldsFolder);

        if (folder == ProfilesFolder && string.Equals(fileName, "profile.json", StringComparison.OrdinalIgnoreCase))
            return (await WriteVerifiedAsync(data.Profiles, id, content, cancellationToken).ConfigureAwait(false), ProfilesFolder);

        if (folder == BlueprintsFolder && string.Equals(fileName, "blueprint.json", StringComparison.OrdinalIgnoreCase))
            return (await WriteVerifiedAsync(data.Blueprints, id, content, cancellationToken).ConfigureAwait(false), BlueprintsFolder);

        return (false, null);
    }

    private static bool CardExists(DataFolder data, string folder, string id)
        => folder switch
        {
            CharactersFolder => data.Characters.Exists(id),
            PersonasFolder => data.Personas.Exists(id),
            WorldsFolder => data.Worlds.Exists(id),
            ProfilesFolder => data.Profiles.Exists(id),
            BlueprintsFolder => data.Blueprints.Exists(id),
            _ => false
        };

    private static async Task ImportCardFileAsync(DataFolder data, string folder, string id, string fileName, byte[] content, CancellationToken cancellationToken)
    {
        var cardFolder = folder switch
        {
            CharactersFolder when IsAllowedCardFile(fileName, "character.json") && !string.Equals(fileName, "character.json", StringComparison.OrdinalIgnoreCase) => data.Characters.FolderOf(id),
            PersonasFolder when IsAllowedCardFile(fileName, "persona.json") && !string.Equals(fileName, "persona.json", StringComparison.OrdinalIgnoreCase) => data.Personas.FolderOf(id),
            WorldsFolder when IsAllowedCardFile(fileName, "world.json") && !string.Equals(fileName, "world.json", StringComparison.OrdinalIgnoreCase) => data.Worlds.FolderOf(id),
            ProfilesFolder when IsAllowedCardFile(fileName, "profile.json") && !string.Equals(fileName, "profile.json", StringComparison.OrdinalIgnoreCase) => data.Profiles.FolderOf(id),
            BlueprintsFolder when IsAllowedCardFile(fileName, "blueprint.json") && !string.Equals(fileName, "blueprint.json", StringComparison.OrdinalIgnoreCase) => data.Blueprints.FolderOf(id),
            _ => null
        };

        if (cardFolder is null)
            return;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();

        if (string.Equals(stem, CardPictures.Avatar, StringComparison.OrdinalIgnoreCase))
        {
            PictureFiles.Delete(cardFolder, CardPictures.Avatar);
            PictureFiles.Delete(cardFolder, CardPictures.AvatarThumbnail);
            await AtomicFile.WriteAsync(Path.Combine(cardFolder, CardPictures.Avatar + ext), content, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(stem, CardPictures.Background, StringComparison.OrdinalIgnoreCase))
        {
            PictureFiles.Delete(cardFolder, CardPictures.Background);
            await AtomicFile.WriteAsync(Path.Combine(cardFolder, CardPictures.Background + ext), content, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(fileName, CardImport.SourcePng, StringComparison.OrdinalIgnoreCase) || string.Equals(fileName, CardImport.SourceJson, StringComparison.OrdinalIgnoreCase))
        {
            await AtomicFile.WriteAsync(Path.Combine(cardFolder, fileName.ToLowerInvariant()), content, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> ApplySettingsAsync(DataFolder data, ArchiveManifest manifest, AppSettings? incoming, (string FileName, byte[] Content)? background, string? replacedConnectionId, string? fallbackConnectionId, CancellationToken cancellationToken)
    {
        if (background is (var fileName, var bytes))
        {
            PictureFiles.Delete(data.Root, CardPictures.Background);
            await AtomicFile.WriteAsync(Path.Combine(data.Root, fileName), bytes, cancellationToken).ConfigureAwait(false);
        }

        if (incoming is null)
        {
            if (replacedConnectionId is not null)
            {
                AppSettings existing = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);

                if (existing.Connection == replacedConnectionId)
                    await data.WriteSettingsAsync(existing with { Connection = fallbackConnectionId }, cancellationToken).ConfigureAwait(false);
            }

            return background is not null;
        }

        AppSettings current = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        var currentConnection = current.Connection == replacedConnectionId ? fallbackConnectionId : current.Connection;
        var mergeTagStyles = manifest.Settings || manifest.Content;
        IReadOnlyList<TagStyle> tags = mergeTagStyles ? MergeTags(current.Tags, incoming.Tags) : current.Tags;
        IReadOnlyList<TagStyle> personaTags = mergeTagStyles ? MergeTags(current.PersonaTags, incoming.PersonaTags) : current.PersonaTags;
        IReadOnlyList<TagStyle> worldTags = mergeTagStyles ? MergeTags(current.WorldTags, incoming.WorldTags) : current.WorldTags;

        if (manifest.Settings)
        {
            AppSettings updated = incoming with
            {
                Format = Document.CurrentFormat,
                Connection = incoming.Connection ?? currentConnection,
                Persona = incoming.Persona ?? current.Persona,
                LastChat = incoming.LastChat ?? current.LastChat,
                PinHash = current.PinHash,
                Tags = tags,
                PersonaTags = personaTags,
                WorldTags = worldTags,
                ImageTags = MergeGlobalImageTags(data, current.ImageTags, incoming.ImageTags)
            };

            await data.WriteSettingsAsync(updated, cancellationToken).ConfigureAwait(false);
            return true;
        }

        AppSettings merged = current with
        {
            Persona = manifest.Content ? current.Persona ?? incoming.Persona : current.Persona,
            LastChat = manifest.Chats ? incoming.LastChat ?? current.LastChat : current.LastChat,
            Tags = tags,
            PersonaTags = personaTags,
            WorldTags = worldTags
        };

        await data.WriteSettingsAsync(merged, cancellationToken).ConfigureAwait(false);
        return false;
    }

    private static IReadOnlyList<TagStyle> MergeTags(IReadOnlyList<TagStyle> current, IReadOnlyList<TagStyle> incoming)
    {
        Dictionary<string, TagStyle> merged = [with(StringComparer.OrdinalIgnoreCase)];

        foreach (TagStyle tag in current)
        {
            if (!string.IsNullOrWhiteSpace(tag.Name))
                merged[tag.Name] = tag;
        }

        foreach (TagStyle tag in incoming)
        {
            if (string.IsNullOrWhiteSpace(tag.Name))
                continue;

            if (merged.TryGetValue(tag.Name, out TagStyle? existing))
                merged[tag.Name] = new TagStyle(existing.Name, tag.Color ?? existing.Color);
            else
                merged[tag.Name] = tag;
        }

        return [.. merged.Values];
    }

    private static IReadOnlyDictionary<string, string> MergeGlobalImageTags(DataFolder data, IReadOnlyDictionary<string, string> current, IReadOnlyDictionary<string, string> incoming)
    {
        var globalFolder = GalleryPictures.GlobalFolderOf(data);
        IReadOnlyList<GalleryImage> globalImages = GalleryPictures.ListGlobal(data);
        HashSet<string> usedTags = [with(StringComparer.Ordinal), GalleryPictures.GlobalScope];

        for (var i = 0; i < globalImages.Count; i++)
            _ = usedTags.Add(globalImages[i].Id);

        foreach (var charId in data.Characters.ListIds())
        {
            IReadOnlyList<GalleryImage> charImages = GalleryPictures.ListCharacter(data, charId);

            for (var j = 0; j < charImages.Count; j++)
                _ = usedTags.Add(charImages[j].Id);
        }

        foreach (var bpId in data.Blueprints.ListIds())
        {
            IReadOnlyList<GalleryImage> bpImages = GalleryPictures.ListBlueprint(data, bpId);

            for (var j = 0; j < bpImages.Count; j++)
                _ = usedTags.Add(bpImages[j].Id);
        }

        SortedDictionary<string, string> merged = [with(StringComparer.Ordinal)];

        foreach ((var id, var tag) in incoming)
        {
            if (Slug.IsValidId(id) && Slug.IsValidId(tag) && PictureFiles.Find(globalFolder, id) is not null && (string.Equals(id, tag, StringComparison.Ordinal) || usedTags.Add(tag)))
                merged[id] = tag;
        }

        foreach ((var id, var tag) in current)
        {
            if (!merged.ContainsKey(id) && Slug.IsValidId(id) && Slug.IsValidId(tag) && PictureFiles.Find(globalFolder, id) is not null && (string.Equals(id, tag, StringComparison.Ordinal) || usedTags.Add(tag)))
                merged[id] = tag;
        }

        return merged.Count == 0 ? FrozenDictionary<string, string>.Empty : merged;
    }

    private static async Task SanitizeCharacterImageTagsAsync(DataFolder data, CancellationToken cancellationToken)
    {
        AppSettings settings = await data.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<GalleryImage> globalImages = GalleryPictures.ListGlobal(data, settings.ImageTags);
        HashSet<string> globalReserved = [with(StringComparer.Ordinal), GalleryPictures.GlobalScope];

        for (var i = 0; i < globalImages.Count; i++)
        {
            _ = globalReserved.Add(globalImages[i].Id);

            if (globalImages[i].Tag is string globalTag)
                _ = globalReserved.Add(globalTag);
        }

        DocumentListing<Character> characters = await data.Characters.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < characters.Items.Count; i++)
        {
            StoredDocument<Character> stored = characters.Items[i];
            Character character = stored.Document;

            if (character.ImageTags.Count == 0)
                continue;

            var charFolder = GalleryPictures.CharacterFolderOf(data, stored.Id);
            IReadOnlyList<GalleryImage> charImages = GalleryPictures.ListCharacter(data, stored.Id);
            HashSet<string> used = [with(StringComparer.Ordinal), .. globalReserved];

            for (var j = 0; j < charImages.Count; j++)
                _ = used.Add(charImages[j].Id);

            SortedDictionary<string, string> sanitized = [with(StringComparer.Ordinal)];
            var changed = false;

            foreach ((var id, var tag) in character.ImageTags)
            {
                if (Slug.IsValidId(id)
                    && Slug.IsValidId(tag)
                    && PictureFiles.Find(charFolder, id) is not null
                    && !globalReserved.Contains(tag)
                    && (string.Equals(id, tag, StringComparison.Ordinal) || used.Add(tag)))
                {
                    sanitized[id] = tag;
                }
                else
                {
                    changed = true;
                }
            }

            if (changed)
            {
                IReadOnlyDictionary<string, string> updatedTags = sanitized.Count == 0 ? FrozenDictionary<string, string>.Empty : sanitized;
                await data.Characters.WriteAsync(stored.Id, character with { ImageTags = updatedTags }, cancellationToken).ConfigureAwait(false);
            }
        }

        DocumentListing<Blueprint> blueprints = await data.Blueprints.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < blueprints.Items.Count; i++)
        {
            StoredDocument<Blueprint> stored = blueprints.Items[i];
            Blueprint blueprint = stored.Document;

            if (blueprint.ImageTags.Count == 0)
                continue;

            var bpFolder = GalleryPictures.BlueprintFolderOf(data, stored.Id);
            IReadOnlyList<GalleryImage> bpImages = GalleryPictures.ListBlueprint(data, stored.Id);
            HashSet<string> used = [with(StringComparer.Ordinal), .. globalReserved];

            for (var j = 0; j < bpImages.Count; j++)
                _ = used.Add(bpImages[j].Id);

            SortedDictionary<string, string> sanitized = [with(StringComparer.Ordinal)];
            var changed = false;

            foreach ((var id, var tag) in blueprint.ImageTags)
            {
                if (Slug.IsValidId(id)
                    && Slug.IsValidId(tag)
                    && PictureFiles.Find(bpFolder, id) is not null
                    && !globalReserved.Contains(tag)
                    && (string.Equals(id, tag, StringComparison.Ordinal) || used.Add(tag)))
                {
                    sanitized[id] = tag;
                }
                else
                {
                    changed = true;
                }
            }

            if (changed)
            {
                IReadOnlyDictionary<string, string> updatedTags = sanitized.Count == 0 ? FrozenDictionary<string, string>.Empty : sanitized;
                await data.Blueprints.WriteAsync(stored.Id, blueprint with { ImageTags = updatedTags }, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed record ArchiveManifest : Document
    {
        public bool Settings { get; init; }

        public bool Content { get; init; }

        public bool Chats { get; init; }
    }
}
