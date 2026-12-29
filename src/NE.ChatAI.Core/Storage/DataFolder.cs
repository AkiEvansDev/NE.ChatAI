using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Characters;
using NE.ChatAI.Chats;
using NE.ChatAI.Connections;
using NE.ChatAI.Prompts;
using NE.ChatAI.Samplers;
using NE.ChatAI.Scenarios;
using NE.ChatAI.Settings;

namespace NE.ChatAI.Storage;

/// <summary>Categories of persisted data notified through <see cref="DataFolder.Changed"/>.</summary>
[Flags]
public enum DataChangeKind
{
    None = 0,
    Settings = 1 << 0,
    Presets = 1 << 1,
    Cards = 1 << 2,
    Scenarios = 1 << 3,
    Chats = 1 << 4,
    All = Settings | Presets | Cards | Scenarios | Chats
}

/// <summary>Payload of <see cref="DataFolder.Changed"/> naming the mutated slices and optional originating caller.</summary>
public sealed class DataChangedEventArgs(DataChangeKind kind, object? origin) : EventArgs
{
    public DataChangeKind Kind { get; } = kind;

    public object? Origin { get; } = origin;
}

/// <summary>The data folder and a store for each kind of document in it (<c>docs/STORAGE.md</c>).</summary>
public sealed class DataFolder : IDisposable
{
    private sealed record CachedSettings(long LastWriteTicks, long Length, AppSettings Settings);

    private sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class OriginScope(object? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            CurrentOrigin.Value = previous;
        }
    }

    private const string SettingsFile = "settings.json";
    private const string LegacyBlueprintFile = "blueprint.json";
    private static readonly AsyncLocal<object?> CurrentOrigin = new();

    private readonly SemaphoreSlim _settingsWrite = new(1, 1);
    private readonly Lock _settingsCacheLock = new();
    private CachedSettings? _cachedSettings;
    private long _settingsGeneration;
    private long _panelVersion = 1;

    /// <summary>Monotonic stamp incremented whenever settings, cards, pictures, or chats change.</summary>
    public long PanelVersion => Volatile.Read(ref _panelVersion);

    /// <summary>Raised when documents, pictures, or settings in this folder change, carrying the originating caller when scoped.</summary>
    public event EventHandler<DataChangedEventArgs>? Changed;

    public DataFolder(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);

        Root = Path.GetFullPath(root);
        _ = Directory.CreateDirectory(Root);
        AtomicFile.SweepTemporaries(Root);

        Connections = new DocumentStore<ConnectionProfile>(Path.Combine(Root, "connections"), onChanged: _ => NotifyChanged(DataChangeKind.Presets));
        ModelFormats = new DocumentStore<ModelFormat>(Path.Combine(Root, "instruct"), onChanged: _ => NotifyChanged(DataChangeKind.Presets));
        SystemPrompts = new DocumentStore<SystemPromptPreset>(Path.Combine(Root, "sysprompts"), onChanged: _ => NotifyChanged(DataChangeKind.Presets));
        Prompts = new DocumentStore<PromptPreset>(Path.Combine(Root, "prompts"), onChanged: _ => NotifyChanged(DataChangeKind.Presets));
        Samplers = new DocumentStore<SamplerPreset>(Path.Combine(Root, "samplers"), onChanged: _ => NotifyChanged(DataChangeKind.Presets));
        Characters = new DocumentStore<Character>(Path.Combine(Root, "characters"), "character", onChanged: _ => NotifyChanged(DataChangeKind.Cards));
        Personas = new DocumentStore<Persona>(Path.Combine(Root, "personas"), "persona", onChanged: _ => NotifyChanged(DataChangeKind.Cards));
        Worlds = new DocumentStore<World>(Path.Combine(Root, "worlds"), "world", onChanged: _ => NotifyChanged(DataChangeKind.Cards));
        Blueprints = new DocumentStore<Blueprint>(Path.Combine(Root, "blueprints"), "blueprint", onChanged: _ => NotifyChanged(DataChangeKind.Cards));
        Profiles = new DocumentStore<CharacterProfile>(Path.Combine(Root, "profiles"), "profile", onChanged: _ => NotifyChanged(DataChangeKind.Cards));
        Scenarios = new DocumentStore<Scenario>(Path.Combine(Root, "graphs"), onChanged: _ => NotifyChanged(DataChangeKind.Scenarios));
        Chats = new DocumentStore<Chat>(Path.Combine(Root, "chats"), maxCachedEntries: 24, onChanged: _ => NotifyChanged(DataChangeKind.Chats));
    }

    /// <summary>Tags <see cref="Changed"/> notifications raised within the current async flow with <paramref name="origin"/>.</summary>
    public static IDisposable BeginOriginScope(object origin)
    {
        ArgumentNullException.ThrowIfNull(origin);

        var previous = CurrentOrigin.Value;

        if (ReferenceEquals(previous, origin))
            return NoopScope.Instance;

        CurrentOrigin.Value = origin;
        return new OriginScope(previous);
    }

    /// <summary>Notifies subscribers that persisted items in <paramref name="kind"/> changed on disk.</summary>
    public void NotifyChanged(DataChangeKind kind)
    {
        if (kind == DataChangeKind.None)
            return;

        if ((kind & (DataChangeKind.Settings | DataChangeKind.Cards | DataChangeKind.Chats)) != 0)
            _ = Interlocked.Increment(ref _panelVersion);

        Changed?.Invoke(this, new DataChangedEventArgs(kind, CurrentOrigin.Value));
    }

    public string Root { get; }

    public DocumentStore<ConnectionProfile> Connections { get; }

    public DocumentStore<ModelFormat> ModelFormats { get; }

    public DocumentStore<SystemPromptPreset> SystemPrompts { get; }

    public DocumentStore<PromptPreset> Prompts { get; }

    public DocumentStore<SamplerPreset> Samplers { get; }

    public DocumentStore<Character> Characters { get; }

    public DocumentStore<Persona> Personas { get; }

    public DocumentStore<World> Worlds { get; }

    public DocumentStore<Blueprint> Blueprints { get; }

    public DocumentStore<CharacterProfile> Profiles { get; }

    public DocumentStore<Scenario> Scenarios { get; }

    public DocumentStore<Chat> Chats { get; }

    /// <summary>The application's settings; the defaults while the file does not exist yet.</summary>
    public async Task<AppSettings> ReadSettingsAsync(CancellationToken cancellationToken)
    {
        var path = Path.Combine(Root, SettingsFile);
        FileInfo info = new(path);

        if (!info.Exists)
        {
            ClearCachedSettings();
            return new AppSettings();
        }

        var lastWriteTicks = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;

        lock (_settingsCacheLock)
        {
            if (_cachedSettings is { } cached && cached.LastWriteTicks == lastWriteTicks && cached.Length == length)
                return cached.Settings;
        }

        var generation = Volatile.Read(ref _settingsGeneration);
        byte[] content;

        try
        {
            content = await AtomicFile.ReadBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            ClearCachedSettings();
            return new AppSettings();
        }

        AppSettings settings;

        try
        {
            settings = DocumentJson.Read<AppSettings>(content, path).NormalizeTags();
        }
        catch (DocumentFormatException)
        {
            ClearCachedSettings();
            throw;
        }

        lock (_settingsCacheLock)
        {
            if (_settingsGeneration == generation && content.LongLength == length)
                _cachedSettings = new CachedSettings(lastWriteTicks, length, settings);
        }

        return settings;
    }

    private void ClearCachedSettings()
    {
        lock (_settingsCacheLock)
            _cachedSettings = null;
    }

    public async Task WriteSettingsAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _settingsWrite.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            _ = Interlocked.Increment(ref _settingsGeneration);
            AppSettings normalized = settings.NormalizeTags() with { Format = Document.CurrentFormat };
            await AtomicFile.WriteAsync(Path.Combine(Root, SettingsFile), JsonSerializer.SerializeToUtf8Bytes(normalized, DocumentJson.Options), cancellationToken).ConfigureAwait(false);

            lock (_settingsCacheLock)
            {
                _ = Interlocked.Increment(ref _settingsGeneration);
                _cachedSettings = null;
            }
        }
        finally
        {
            _ = _settingsWrite.Release();
        }

        NotifyChanged(DataChangeKind.Settings);
    }

    internal async Task<Blueprint?> TryReadLegacyBlueprintFileAsync(CancellationToken cancellationToken)
    {
        var path = Path.Combine(Root, LegacyBlueprintFile);

        if (!File.Exists(path))
            return null;

        try
        {
            var content = await AtomicFile.ReadBytesAsync(path, cancellationToken).ConfigureAwait(false);
            Blueprint parsed = DocumentJson.Read<Blueprint>(content, path);

            return string.IsNullOrWhiteSpace(parsed.Name) ? parsed with { Name = Blueprint.DefaultName } : parsed;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Migrates legacy flat <c>blueprint.json</c> / <c>blueprints/*.json</c> files, venue characters, unlinked profiles, and snapshot chats into <see cref="Blueprints"/> and <see cref="Profiles"/>.</summary>
    public async Task MigrateLegacyBlueprintsAsync(CancellationToken cancellationToken)
    {
        await MigrateFlatBlueprintsAsync(cancellationToken).ConfigureAwait(false);

        var legacyPath = Path.Combine(Root, LegacyBlueprintFile);
        string? defaultBlueprintId = null;
        Blueprint? legacyBlueprint = await TryReadLegacyBlueprintFileAsync(cancellationToken).ConfigureAwait(false);

        if (legacyBlueprint is not null)
        {
            var targetName = string.IsNullOrWhiteSpace(legacyBlueprint.Name) ? Blueprint.DefaultName : legacyBlueprint.Name.Trim();
            DocumentListing<Blueprint> existing = await Blueprints.ListAsync(cancellationToken).ConfigureAwait(false);

            for (var i = 0; i < existing.Items.Count; i++)
            {
                if (string.Equals(existing.Items[i].Document.Name, targetName, StringComparison.OrdinalIgnoreCase))
                {
                    defaultBlueprintId = existing.Items[i].Id;
                    break;
                }
            }

            if (defaultBlueprintId is null)
            {
                if (legacyBlueprint.IsConfigured || existing.Items.Count == 0)
                    defaultBlueprintId = await Blueprints.CreateAsync(legacyBlueprint with { Name = targetName }, cancellationToken).ConfigureAwait(false);
                else
                    defaultBlueprintId = existing.Items[0].Id;
            }
            else if (legacyBlueprint.IsConfigured)
            {
                Blueprint current = await Blueprints.ReadAsync(defaultBlueprintId, cancellationToken).ConfigureAwait(false) ?? new Blueprint();
                await Blueprints.WriteAsync(defaultBlueprintId, current with { Name = targetName, Categories = legacyBlueprint.Categories, Template = legacyBlueprint.Template }, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                File.Delete(legacyPath);
            }
            catch (IOException)
            {
            }
        }

        if (defaultBlueprintId is null)
        {
            DocumentListing<Blueprint> listing = await Blueprints.ListAsync(cancellationToken).ConfigureAwait(false);

            if (listing.Items.Count > 0)
                defaultBlueprintId = listing.Items[0].Id;
        }

        Dictionary<string, string> oldBpToNewBp = [with(StringComparer.Ordinal)];
        Dictionary<string, string> venueCharToBp = [with(StringComparer.Ordinal)];
        HashSet<string> claimedBlueprints = [with(StringComparer.Ordinal)];
        DocumentListing<Character> characters = await Characters.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < characters.Items.Count; i++)
        {
            StoredDocument<Character> stored = characters.Items[i];
            Character venue = stored.Document;

            if (string.IsNullOrWhiteSpace(venue.LegacyBlueprint) && !venue.LegacyUseBlueprint)
                continue;

            var sourceBpId = !string.IsNullOrWhiteSpace(venue.LegacyBlueprint) && Blueprints.Exists(venue.LegacyBlueprint)
                ? venue.LegacyBlueprint
                : defaultBlueprintId;
            Blueprint baseSchema = (sourceBpId is not null ? await Blueprints.ReadAsync(sourceBpId, cancellationToken).ConfigureAwait(false) : null) ?? new Blueprint();
            Blueprint merged = MergeVenueIntoBlueprint(baseSchema, venue);
            string finalBpId;

            if (sourceBpId is not null && claimedBlueprints.Add(sourceBpId))
            {
                if (!string.Equals(sourceBpId, stored.Id, StringComparison.Ordinal)
                    && !Blueprints.Exists(stored.Id)
                    && string.Equals(baseSchema.Name, Blueprint.DefaultName, StringComparison.OrdinalIgnoreCase))
                {
                    await Blueprints.WriteAsync(stored.Id, merged, cancellationToken).ConfigureAwait(false);
                    CopyFolderPictures(Blueprints.FolderOf(sourceBpId), Blueprints.FolderOf(stored.Id));
                    _ = Blueprints.Delete(sourceBpId);
                    oldBpToNewBp[sourceBpId] = stored.Id;
                    finalBpId = stored.Id;
                }
                else
                {
                    await Blueprints.WriteAsync(sourceBpId, merged, cancellationToken).ConfigureAwait(false);
                    finalBpId = sourceBpId;
                }
            }
            else if (!Blueprints.Exists(stored.Id))
            {
                await Blueprints.WriteAsync(stored.Id, merged, cancellationToken).ConfigureAwait(false);
                finalBpId = stored.Id;
            }
            else
            {
                finalBpId = await Blueprints.CreateAsync(merged, cancellationToken).ConfigureAwait(false);
            }

            CopyFolderPictures(Characters.FolderOf(stored.Id), Blueprints.FolderOf(finalBpId));
            _ = Characters.Delete(stored.Id);
            venueCharToBp[stored.Id] = finalBpId;
            defaultBlueprintId = defaultBlueprintId is not null && oldBpToNewBp.TryGetValue(defaultBlueprintId, out var mappedDefault)
                ? mappedDefault
                : defaultBlueprintId ?? finalBpId;
        }

        if (defaultBlueprintId is not null && oldBpToNewBp.TryGetValue(defaultBlueprintId, out var remappedDefault))
            defaultBlueprintId = remappedDefault;

        DocumentListing<Blueprint> allBlueprints = await Blueprints.ListAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<string, Blueprint> migratedBlueprints = [with(allBlueprints.Items.Count, StringComparer.Ordinal)];

        for (var i = 0; i < allBlueprints.Items.Count; i++)
        {
            StoredDocument<Blueprint> stored = allBlueprints.Items[i];
            (Blueprint migratedBp, var bpChanged) = BlueprintEngine.MigrateLegacyKeys(stored.Document);

            if (bpChanged)
                await Blueprints.WriteAsync(stored.Id, migratedBp, cancellationToken).ConfigureAwait(false);

            migratedBlueprints[stored.Id] = migratedBp;
        }

        DocumentListing<CharacterProfile> profiles = await Profiles.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < profiles.Items.Count; i++)
        {
            StoredDocument<CharacterProfile> stored = profiles.Items[i];
            var currentBp = stored.Document.Blueprint;
            var nextBp = currentBp is not null && oldBpToNewBp.TryGetValue(currentBp, out var mapped)
                ? mapped
                : string.IsNullOrWhiteSpace(currentBp)
                    ? defaultBlueprintId
                    : currentBp;
            Blueprint? linkedBlueprint = nextBp is not null && migratedBlueprints.TryGetValue(nextBp, out Blueprint? foundBp) ? foundBp : null;
            (IReadOnlyDictionary<string, BlueprintSelection> nextValues, var valuesChanged) = BlueprintEngine.MigrateProfileSelections(linkedBlueprint, stored.Document.Values);

            if (!string.Equals(currentBp, nextBp, StringComparison.Ordinal) || valuesChanged)
                await Profiles.WriteAsync(stored.Id, stored.Document with { Blueprint = nextBp, Values = nextValues }, cancellationToken).ConfigureAwait(false);
        }

        await MigrateLegacyChatsAsync(defaultBlueprintId, oldBpToNewBp, venueCharToBp, cancellationToken).ConfigureAwait(false);
    }

    private async Task MigrateFlatBlueprintsAsync(CancellationToken cancellationToken)
    {
        var blueprintsDir = Path.Combine(Root, "blueprints");

        if (!Directory.Exists(blueprintsDir))
            return;

        foreach (var file in Directory.EnumerateFiles(blueprintsDir, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(file);

            if (!Slug.IsValidId(id))
                continue;

            byte[] bytes;

            try
            {
                bytes = await AtomicFile.ReadBytesAsync(file, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                continue;
            }

            if (DocumentJson.TryRead<Blueprint>(bytes) is Blueprint parsed && !Blueprints.Exists(id))
            {
                var name = string.IsNullOrWhiteSpace(parsed.Name) ? Blueprint.DefaultName : parsed.Name.Trim();
                await Blueprints.WriteAsync(id, parsed with { Name = name }, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }

    private static Blueprint MergeVenueIntoBlueprint(Blueprint schema, Character venue)
        => schema with
        {
            Name = !string.IsNullOrWhiteSpace(venue.Name) ? venue.Name.Trim() : schema.Name,
            Description = !string.IsNullOrWhiteSpace(venue.Description) ? venue.Description : schema.Description,
            AuthorsNote = !string.IsNullOrWhiteSpace(venue.AuthorsNote) ? venue.AuthorsNote : schema.AuthorsNote,
            ExampleMessages = !string.IsNullOrWhiteSpace(venue.ExampleMessages) ? venue.ExampleMessages : schema.ExampleMessages,
            FirstMessages = venue.FirstMessages.Count > 0 ? venue.FirstMessages : schema.FirstMessages,
            ImageTags = venue.ImageTags.Count > 0 ? venue.ImageTags : schema.ImageTags
        };

    private static void CopyFolderPictures(string sourceFolder, string targetFolder)
    {
        if (!Directory.Exists(sourceFolder) || string.Equals(sourceFolder, targetFolder, StringComparison.OrdinalIgnoreCase))
            return;

        _ = Directory.CreateDirectory(targetFolder);

        if (PictureFiles.Find(sourceFolder, CardPictures.Background) is string sourcePic && PictureFiles.Find(targetFolder, CardPictures.Background) is null)
            AtomicFile.Copy(sourcePic, Path.Combine(targetFolder, Path.GetFileName(sourcePic)));

        var sourceImages = Path.Combine(sourceFolder, GalleryPictures.ImagesFolderName);

        if (!Directory.Exists(sourceImages))
            return;

        var targetImages = Path.Combine(targetFolder, GalleryPictures.ImagesFolderName);
        _ = Directory.CreateDirectory(targetImages);

        foreach (var file in Directory.EnumerateFiles(sourceImages))
        {
            var fileName = Path.GetFileName(file);
            var id = Path.GetFileNameWithoutExtension(fileName);
            var ext = Path.GetExtension(fileName);

            if (Slug.IsValidId(id) && PictureFiles.IsExtension(ext) && PictureFiles.Find(targetImages, id) is null)
                AtomicFile.Copy(file, Path.Combine(targetImages, id + ext.ToLowerInvariant()));
        }
    }

    private async Task MigrateLegacyChatsAsync(string? defaultBlueprintId, Dictionary<string, string> oldBpToNewBp, Dictionary<string, string> venueCharToBp, CancellationToken cancellationToken)
    {
        DocumentListing<Chat> chats = await Chats.ListAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < chats.Items.Count; i++)
        {
            StoredDocument<Chat> stored = chats.Items[i];
            Chat chat = stored.Document;
            var hasVenueChar = chat.Character is string charId && venueCharToBp.ContainsKey(charId);
            var hasProfileLink = !string.IsNullOrWhiteSpace(chat.Profile);
            var hasSnapshot = chat.LegacyProfileSnapshot is not null;

            if (!hasVenueChar && !hasProfileLink && !hasSnapshot)
                continue;

            var profileId = chat.Profile is string existingProfId && Slug.IsValidId(existingProfId) && Profiles.Exists(existingProfId)
                ? existingProfId
                : null;

            if (profileId is null)
            {
                var snapBp = chat.LegacyProfileSnapshot?.Blueprint;

                if (snapBp is not null && oldBpToNewBp.TryGetValue(snapBp, out var remappedSnapBp))
                    snapBp = remappedSnapBp;

                var targetBp = snapBp
                    ?? (chat.Character is string cId && venueCharToBp.TryGetValue(cId, out var vBp) ? vBp : null)
                    ?? defaultBlueprintId;
                Blueprint? bpDoc = targetBp is not null && Slug.IsValidId(targetBp)
                    ? await Blueprints.ReadAsync(targetBp, cancellationToken).ConfigureAwait(false)
                    : null;
                var profileName = !string.IsNullOrWhiteSpace(chat.LegacyProfileSnapshot?.Name)
                    ? chat.LegacyProfileSnapshot.Name.Trim()
                    : !string.IsNullOrWhiteSpace(bpDoc?.Name)
                        ? bpDoc.Name
                        : Blueprint.DefaultName;

                profileId = await Profiles.CreateAsync(new CharacterProfile
                {
                    Name = profileName,
                    Tags = chat.LegacyProfileSnapshot?.Tags ?? [],
                    Blueprint = targetBp,
                    Values = chat.LegacyProfileSnapshot?.Values ?? FrozenDictionary<string, BlueprintSelection>.Empty
                }, cancellationToken).ConfigureAwait(false);
            }

            List<ChatVisual>? updatedVisuals = null;

            if (chat.Character is string oldCharId && venueCharToBp.TryGetValue(oldCharId, out var newBpId) && !string.Equals(oldCharId, newBpId, StringComparison.Ordinal))
            {
                var oldPrefix = oldCharId + ".";
                var newPrefix = newBpId + ".";

                for (var v = 0; v < chat.Visuals.Count; v++)
                {
                    ChatVisual visual = chat.Visuals[v];

                    if (visual.Image is string img && img.StartsWith(oldPrefix, StringComparison.Ordinal))
                    {
                        updatedVisuals ??= [.. chat.Visuals];
                        updatedVisuals[v] = visual with { Image = string.Concat(newPrefix, img.AsSpan(oldPrefix.Length)) };
                    }
                }
            }

            if (chat.Character is not null || chat.LegacyProfileSnapshot is not null || !string.Equals(chat.Profile, profileId, StringComparison.Ordinal) || updatedVisuals is not null)
            {
                await Chats.WriteAsync(stored.Id, chat with
                {
                    Character = null,
                    Profile = profileId,
                    LegacyProfileSnapshot = null,
                    Visuals = updatedVisuals ?? chat.Visuals
                }, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal void InvalidateCaches()
    {
        lock (_settingsCacheLock)
        {
            _ = Interlocked.Increment(ref _settingsGeneration);
            _cachedSettings = null;
        }

        Connections.ClearCache();
        ModelFormats.ClearCache();
        SystemPrompts.ClearCache();
        Prompts.ClearCache();
        Samplers.ClearCache();
        Characters.ClearCache();
        Personas.ClearCache();
        Worlds.ClearCache();
        Blueprints.ClearCache();
        Profiles.ClearCache();
        Scenarios.ClearCache();
        Chats.ClearCache();
        NotifyChanged(DataChangeKind.All);
    }

    public void Dispose()
    {
        Changed = null;
        _settingsWrite.Dispose();
    }
}
