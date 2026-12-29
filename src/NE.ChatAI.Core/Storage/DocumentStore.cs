using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NE.ChatAI.Storage;

/// <summary>A document as it is kept: its id — its file or folder name — and its content.</summary>
public sealed record StoredDocument<T>(string Id, T Document);

/// <summary>Every document of a kind that could be read, and the ids of those that could not.</summary>
public sealed record DocumentListing<T>(IReadOnlyList<StoredDocument<T>> Items, IReadOnlyList<string> Unreadable);

/// <summary>A file of a newer format than this version writes, or one that is not a document of its kind.</summary>
public sealed class DocumentFormatException : Exception
{
    public DocumentFormatException()
    {
    }

    public DocumentFormatException(string message) : base(message)
    {
    }

    public DocumentFormatException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public DocumentFormatException(string path, string message, Exception? innerException = null) : base($"{path}: {message}", innerException)
    {
        Path = path;
    }

    /// <summary>The file that could not be read.</summary>
    public string? Path { get; }
}

/// <summary>File- or folder-backed store for one kind of <see cref="NamedDocument"/> inside <see cref="DataFolder"/>.</summary>
public sealed class DocumentStore<T> where T : NamedDocument
{
    private sealed record CachedEntry(string Id, long LastWriteTicks, long Length, T Document);

    private const string Extension = ".json";

    private readonly string _directory;
    private readonly string? _fileName;
    private readonly int _maxCachedEntries;
    private readonly Action<string?>? _onChanged;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _writes = new(StringComparer.Ordinal);
    private readonly Lock _cacheLock = new();
    private readonly Lock _idReservationLock = new();
    private readonly Dictionary<string, LinkedListNode<CachedEntry>> _cache = [with(StringComparer.Ordinal)];
    private readonly Dictionary<string, long> _itemEpochs = [with(StringComparer.Ordinal)];
    private readonly LinkedList<CachedEntry> _cacheOrder = new();
    private readonly HashSet<string> _reservedIds = [with(StringComparer.Ordinal)];
    private long _writeGeneration;
    private long _clearEpoch;

    /// <summary>Creates a store rooted at <paramref name="directory"/>, keeping one file or one subfolder per document.</summary>
    public DocumentStore(string directory, string? fileName = null, int maxCachedEntries = int.MaxValue, Action<string?>? onChanged = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCachedEntries);

        _directory = directory;
        _fileName = fileName;
        _maxCachedEntries = maxCachedEntries;
        _onChanged = onChanged;
    }

    /// <summary>Lists all readable documents sorted by display name alongside any unreadable document ids.</summary>
    public async Task<DocumentListing<T>> ListAsync(CancellationToken cancellationToken)
    {
        List<StoredDocument<T>> items = [];
        List<string> unreadable = [];

        if (!Directory.Exists(_directory))
            return new DocumentListing<T>(items, unreadable);

        foreach (var id in EnumerateIds())
        {
            try
            {
                if (await ReadAsync(id, cancellationToken).ConfigureAwait(false) is T document)
                    items.Add(new StoredDocument<T>(id, document));
            }
            catch (DocumentFormatException)
            {
                unreadable.Add(id);
            }
        }

        // By the names a person reads, in their language's order — not by the ids, whose hex digits mean nothing.
        items.Sort(static (left, right) => CultureInfo.CurrentCulture.CompareInfo.Compare(left.Document.Name, right.Document.Name, CompareOptions.IgnoreCase));

        return new DocumentListing<T>(items, unreadable);
    }

    internal IEnumerable<string> ListIds()
        => Directory.Exists(_directory) ? EnumerateIds() : [];

    internal string FilePathOf(string id)
        => PathOf(id);

    /// <summary>Returns the current cache/write epoch pair for <paramref name="id"/>.</summary>
    public (long ClearEpoch, long ItemEpoch) EpochOf(string id)
    {
        lock (_cacheLock)
            return (_clearEpoch, _itemEpochs.GetValueOrDefault(id));
    }

    private IEnumerable<string> EnumerateIds()
    {
        if (_fileName is null)
        {
            foreach (var file in Directory.EnumerateFiles(_directory, "*" + Extension))
            {
                var id = Path.GetFileNameWithoutExtension(file);

                if (Slug.IsValidId(id))
                    yield return id;
            }

            yield break;
        }

        foreach (var folder in Directory.EnumerateDirectories(_directory))
        {
            var id = Path.GetFileName(folder);

            if (Slug.IsValidId(id) && File.Exists(Path.Combine(folder, _fileName + Extension)))
                yield return id;
        }
    }

    /// <summary>The document under <paramref name="id"/>, or <c>null</c> when there is none.</summary>
    public async Task<T?> ReadAsync(string id, CancellationToken cancellationToken)
    {
        var path = PathOf(id);
        FileInfo info = new(path);

        if (!info.Exists)
        {
            InvalidateCached(id);
            return null;
        }

        var lastWriteTicks = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(id, out LinkedListNode<CachedEntry>? cachedNode) && cachedNode.Value.LastWriteTicks == lastWriteTicks && cachedNode.Value.Length == length)
            {
                if (!ReferenceEquals(cachedNode, _cacheOrder.Last))
                {
                    _cacheOrder.Remove(cachedNode);
                    _cacheOrder.AddLast(cachedNode);
                }

                return cachedNode.Value.Document;
            }
        }

        var generation = Volatile.Read(ref _writeGeneration);
        byte[] content;

        try
        {
            content = await AtomicFile.ReadBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            InvalidateCached(id);
            return null;
        }

        T document;

        try
        {
            document = DocumentJson.Read<T>(content, path);
        }
        catch (DocumentFormatException)
        {
            InvalidateCached(id);
            throw;
        }

        lock (_cacheLock)
        {
            if (_writeGeneration == generation && content.LongLength == length)
            {
                CachedEntry entry = new(id, lastWriteTicks, length, document);

                if (_cache.TryGetValue(id, out LinkedListNode<CachedEntry>? existingNode))
                {
                    existingNode.Value = entry;

                    if (!ReferenceEquals(existingNode, _cacheOrder.Last))
                    {
                        _cacheOrder.Remove(existingNode);
                        _cacheOrder.AddLast(existingNode);
                    }
                }
                else
                {
                    while (_cache.Count >= _maxCachedEntries && _cacheOrder.First is LinkedListNode<CachedEntry> oldest)
                    {
                        _cacheOrder.RemoveFirst();
                        _ = _cache.Remove(oldest.Value.Id);
                    }

                    _cache[id] = _cacheOrder.AddLast(entry);
                }
            }
        }

        return document;
    }

    private void InvalidateCached(string id)
    {
        lock (_cacheLock)
            RemoveCached(id);
    }

    private void RemoveCached(string id)
    {
        if (_cache.Remove(id, out LinkedListNode<CachedEntry>? node))
            _cacheOrder.Remove(node);
    }

    /// <summary>The folder a document keeps its files in (its avatar, its source card); only for a kind kept as folders.</summary>
    public string FolderOf(string id)
    {
        if (_fileName is null)
            throw new InvalidOperationException("This kind keeps a file per document, not a folder.");

        return Path.Combine(_directory, Checked(id));
    }

    private string PathOf(string id)
        => _fileName is null ? Path.Combine(_directory, Checked(id) + Extension) : Path.Combine(FolderOf(id), _fileName + Extension);

    private static string Checked(string id)
        => Slug.IsValidId(id) ? id : throw new ArgumentException($"'{id}' is not a document id.", nameof(id));

    /// <summary>Keeps a new document under a new id made from its name, and answers the id.</summary>
    public Task<string> CreateAsync(T document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);

        return CreateAsync(document.Name, _ => document, cancellationToken);
    }

    /// <summary>Reserves a new id from <paramref name="name"/>, builds the document for that id, writes it once, and answers the id.</summary>
    public async Task<string> CreateAsync(string name, Func<string, T> build, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(build);

        var id = ReserveTargetId(Slug.NewId(name), name);

        try
        {
            T document = build(id);
            ArgumentNullException.ThrowIfNull(document);

            await WriteAsync(id, document, cancellationToken).ConfigureAwait(false);
            return id;
        }
        finally
        {
            ReleaseReservedId(id);
        }
    }

    private string ReserveTargetId(string preferredId, string name)
    {
        lock (_idReservationLock)
        {
            var candidate = preferredId;

            while (IsSlotOccupied(candidate) || !_reservedIds.Add(candidate))
                candidate = Slug.NewId(name);

            return candidate;
        }
    }

    private bool IsSlotOccupied(string id)
        => Exists(id) || (_fileName is not null && Directory.Exists(FolderOf(id)));

    private void ReleaseReservedId(string id)
    {
        lock (_idReservationLock)
            _ = _reservedIds.Remove(id);
    }

    /// <summary>Whether a document file exists under <paramref name="id"/>.</summary>
    public bool Exists(string id)
        => File.Exists(PathOf(id));

    /// <summary>Writes <paramref name="document"/> over the one under <paramref name="id"/>, one writer at a time per document.</summary>
    public async Task WriteAsync(string id, T document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);

        var path = PathOf(id);
        var content = JsonSerializer.SerializeToUtf8Bytes(document with { Format = Document.CurrentFormat }, DocumentJson.Options);
        SemaphoreSlim gate = _writes.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            _ = Interlocked.Increment(ref _writeGeneration);
            await AtomicFile.WriteAsync(path, content, cancellationToken).ConfigureAwait(false);

            lock (_cacheLock)
            {
                _ = Interlocked.Increment(ref _writeGeneration);
                RemoveCached(id);
                _itemEpochs[id] = _itemEpochs.GetValueOrDefault(id) + 1;
            }
        }
        finally
        {
            _ = gate.Release();
        }

        NotifyChanged(id);
    }

    internal void NotifyChanged(string? id = null)
        => _onChanged?.Invoke(id);

    /// <summary>Writes <paramref name="document"/> and renames its file or folder when its slug changes, answering the resulting id.</summary>
    public async Task<string> WriteRenamedAsync(string id, T document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);

        var preferredId = Slug.RenamedId(Checked(id), document.Name);

        if (string.Equals(preferredId, id, StringComparison.Ordinal))
        {
            await WriteAsync(id, document, cancellationToken).ConfigureAwait(false);
            return id;
        }

        var targetId = ReserveTargetId(preferredId, document.Name);
        SemaphoreSlim oldGate = _writes.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        var gateHeld = false;
        var movedFolder = false;

        try
        {
            await oldGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateHeld = true;

            if (_fileName is null)
            {
                await WriteAsync(targetId, document, cancellationToken).ConfigureAwait(false);
                AtomicFile.DeleteFile(PathOf(id));
            }
            else
            {
                var oldFolder = FolderOf(id);
                var newFolder = FolderOf(targetId);

                if (Directory.Exists(oldFolder))
                {
                    var content = JsonSerializer.SerializeToUtf8Bytes(document with { Format = Document.CurrentFormat }, DocumentJson.Options);
                    _ = Interlocked.Increment(ref _writeGeneration);
                    await AtomicFile.WriteAsync(PathOf(id), content, cancellationToken).ConfigureAwait(false);
                    Directory.Move(oldFolder, newFolder);
                    movedFolder = true;
                }
                else
                {
                    await WriteAsync(targetId, document, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (gateHeld)
            {
                lock (_cacheLock)
                {
                    _ = Interlocked.Increment(ref _writeGeneration);
                    RemoveCached(id);
                    RemoveCached(targetId);
                    _itemEpochs[id] = _itemEpochs.GetValueOrDefault(id) + 1;
                    _itemEpochs[targetId] = _itemEpochs.GetValueOrDefault(targetId) + 1;
                }

                _ = oldGate.Release();
            }

            ReleaseReservedId(targetId);
        }

        NotifyChanged(id);

        if (movedFolder)
            NotifyChanged(targetId);

        return targetId;
    }

    /// <summary>Removes the document — with its folder and everything in it, for a kind kept as folders.</summary>
    public bool Delete(string id)
    {
        SemaphoreSlim gate = _writes.GetOrAdd(Checked(id), static _ => new SemaphoreSlim(1, 1));
        var fileExists = false;
        var removed = false;
        gate.Wait();

        try
        {
            fileExists = Exists(id);
            var folderExists = _fileName is not null && Directory.Exists(FolderOf(id));

            if (!fileExists && !folderExists)
                return false;

            _ = Interlocked.Increment(ref _writeGeneration);

            if (_fileName is null)
                AtomicFile.DeleteFile(PathOf(id));
            else
                Directory.Delete(FolderOf(id), recursive: true);

            lock (_cacheLock)
            {
                _ = Interlocked.Increment(ref _writeGeneration);
                RemoveCached(id);
                _itemEpochs[id] = _itemEpochs.GetValueOrDefault(id) + 1;
            }

            removed = true;
        }
        finally
        {
            _ = gate.Release();
        }

        if (removed)
            NotifyChanged(id);

        return fileExists;
    }

    internal void ClearCache()
    {
        lock (_cacheLock)
        {
            _ = Interlocked.Increment(ref _writeGeneration);
            _clearEpoch++;
            _cache.Clear();
            _cacheOrder.Clear();
            _itemEpochs.Clear();
        }
    }
}
