using System;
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
    private static readonly AsyncLocal<object?> CurrentOrigin = new();

    private readonly SemaphoreSlim _settingsWrite = new(1, 1);
    private readonly Lock _settingsCacheLock = new();
    private CachedSettings? _cachedSettings;
    private long _settingsGeneration;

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
        if (kind != DataChangeKind.None)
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
            settings = DocumentJson.Read<AppSettings>(content, path);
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
            await AtomicFile.WriteAsync(Path.Combine(Root, SettingsFile), JsonSerializer.SerializeToUtf8Bytes(settings with { Format = Document.CurrentFormat }, DocumentJson.Options), cancellationToken).ConfigureAwait(false);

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
        Scenarios.ClearCache();
        Chats.ClearCache();
        NotifyChanged(DataChangeKind.All);
    }

    public void Dispose()
        => _settingsWrite.Dispose();
}
