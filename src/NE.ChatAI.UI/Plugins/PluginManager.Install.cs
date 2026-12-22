using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Scenarios;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Plugins;

internal sealed partial class PluginManager
{
    public async Task<PluginOperationResult> InstallAsync(string repositoryInput, CancellationToken cancellationToken)
    {
        if (PluginCoordinates.NormalizeRepository(repositoryInput) is not string repository)
            return new PluginOperationResult(false, Error: PluginErrorKind.InvalidRepository);

        await _mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await InstallOrUpdateFromGitHubCoreAsync(repository, expectedPluginId: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = _mutationGate.Release();
        }
    }

    private async Task<PluginOperationResult> InstallOrUpdateFromGitHubCoreAsync(string repository, string? expectedPluginId, CancellationToken cancellationToken)
    {
        (GitHubReleaseInfo? release, PluginErrorKind releaseError, var errorDetail) = await _github.FetchLatestReleaseAsync(repository, cancellationToken).ConfigureAwait(false);

        if (release is null)
            return new PluginOperationResult(false, Error: releaseError, Detail: errorDetail);

        if (release.ZipAssetUrl is null)
            return new PluginOperationResult(false, Error: PluginErrorKind.AssetMissing, Detail: ".zip");

        PluginManifest? externalManifest = null;

        if (release.ManifestAssetUrl is not null)
        {
            (var manifestBytes, PluginErrorKind dlErr, var dlDetail) = await _github.DownloadBytesAsync(release.ManifestAssetUrl, MaxManifestBytes, cancellationToken).ConfigureAwait(false);

            if (manifestBytes is null)
                return new PluginOperationResult(false, Error: dlErr, Detail: dlDetail);

            externalManifest = DeserializeManifest(manifestBytes);

            if (externalManifest is null)
                return new PluginOperationResult(false, Error: PluginErrorKind.ManifestInvalid, Detail: ManifestFileName);
        }

        (var archiveBytes, PluginErrorKind zipErr, var zipDetail) = await _github.DownloadBytesAsync(release.ZipAssetUrl, MaxArchiveBytes, cancellationToken).ConfigureAwait(false);

        if (archiveBytes is null)
            return new PluginOperationResult(false, Error: zipErr, Detail: zipDetail);

        using MemoryStream archiveStream = new(archiveBytes, writable: false);

        return await InstallArchiveCoreAsync(repository, archiveStream, release.TagName, externalManifest, expectedPluginId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginOperationResult> InstallArchiveCoreAsync(string repository, Stream archiveStream, string? fallbackTagVersion, PluginManifest? externalManifest, string? expectedPluginId, CancellationToken cancellationToken)
    {
        var stagingRoot = Path.Combine(PluginsRoot(), ".staging-" + Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture));
        _ = Directory.CreateDirectory(stagingRoot);

        try
        {
            ExtractArchiveSafely(archiveStream, stagingRoot);
            var packageRoot = UnwrapSingleRootFolder(stagingRoot);
            PluginManifest? manifest = ReadPackageManifest(packageRoot) ?? externalManifest;

            if (manifest is null)
                return new PluginOperationResult(false, Error: PluginErrorKind.ManifestInvalid, Detail: ManifestFileName);

            var pluginId = manifest.Id.Trim();

            if (!Slug.IsValidId(pluginId))
                return new PluginOperationResult(false, Error: PluginErrorKind.ManifestInvalid, Detail: "id");

            if (expectedPluginId is not null && !string.Equals(pluginId, expectedPluginId, StringComparison.Ordinal))
                return new PluginOperationResult(false, Error: PluginErrorKind.ManifestInvalid, Detail: $"Expected '{expectedPluginId}', got '{pluginId}'.");

            if (string.IsNullOrWhiteSpace(manifest.Name))
                return new PluginOperationResult(false, Error: PluginErrorKind.ManifestInvalid, Detail: "name");

            var version = PluginCoordinates.NormalizeVersion(!string.IsNullOrWhiteSpace(manifest.Version) ? manifest.Version : fallbackTagVersion);

            if (string.IsNullOrWhiteSpace(version))
                return new PluginOperationResult(false, Error: PluginErrorKind.ManifestInvalid, Detail: "version");

            var entryAssembly = manifest.EntryAssembly.Trim();

            if (!IsSafeDllFileName(entryAssembly))
                return new PluginOperationResult(false, Error: PluginErrorKind.ManifestInvalid, Detail: "entryAssembly");

            if (!IsCompatibleWithHost(manifest.MinAppVersion))
                return new PluginOperationResult(false, Error: PluginErrorKind.VersionIncompatible, Detail: manifest.MinAppVersion);

            HashSet<string> keysExcludingSelf;

            lock (_stateLock)
                keysExcludingSelf = CollectActiveKeysExceptLocked(pluginId);

            (LoadedPluginHandle? verifiedHandle, PluginErrorKind verifyError, var verifyDetail) = TryLoadPlugin(pluginId, version, packageRoot, entryAssembly, keysExcludingSelf);

            if (verifiedHandle is null)
                return new PluginOperationResult(false, Error: verifyError, Detail: verifyDetail);

            verifiedHandle.Context.Unload();

            var targetDir = VersionDirectoryOf(pluginId, version);
            _ = Directory.CreateDirectory(PluginDirectoryOf(pluginId));

            if (Directory.Exists(targetDir))
                DeleteDirectoryClearingReadOnly(targetDir);

            Directory.Move(packageRoot, targetDir);

            PluginStatus status;
            List<InstalledPluginRecord> snapshotToPersist;
            UINodeCatalog updatedCatalog;
            string? oldVersionToDelete = null;

            lock (_stateLock)
            {
                var existingIndex = FindRecordIndex(_records, pluginId);
                InstalledPluginRecord? previous = existingIndex >= 0 ? _records[existingIndex] : null;

                if (previous is not null && !string.Equals(PluginCoordinates.VersionFolderName(previous.InstalledVersion), PluginCoordinates.VersionFolderName(version), StringComparison.Ordinal))
                    oldVersionToDelete = VersionDirectoryOf(pluginId, previous.InstalledVersion);

                var latestVersion = previous?.LatestVersion is string knownLatest && PluginCoordinates.CompareVersions(knownLatest, version) > 0
                    ? knownLatest
                    : version;

                InstalledPluginRecord updated = new()
                {
                    Id = pluginId,
                    Name = manifest.Name.Trim(),
                    Description = string.IsNullOrWhiteSpace(manifest.Description) ? null : manifest.Description.Trim(),
                    Author = string.IsNullOrWhiteSpace(manifest.Author) ? null : manifest.Author.Trim(),
                    Repository = PluginCoordinates.NormalizeRepository(manifest.Repository) ?? repository,
                    InstalledVersion = version,
                    LatestVersion = latestVersion,
                    EntryAssembly = entryAssembly,
                    Tags = PluginCoordinates.NormalizeTags(manifest.Tags),
                    Enabled = previous?.Enabled ?? true,
                    InstalledAt = previous?.InstalledAt ?? _time.GetUtcNow()
                };

                if (existingIndex >= 0)
                    _records[existingIndex] = updated;
                else
                    _records.Add(updated);

                UnloadHandleLocked(pluginId);
                RebuildCatalogLocked();
                updatedCatalog = _catalog;
                status = BuildStatusLocked(updated);
                snapshotToPersist = [.. _records];
            }

            if (oldVersionToDelete is not null && Directory.Exists(oldVersionToDelete))
                TryDeleteDirectory(oldVersionToDelete);

            await WriteStateFileAsync(snapshotToPersist, cancellationToken).ConfigureAwait(false);
            CatalogChanged?.Invoke(updatedCatalog);

            return new PluginOperationResult(true, status);
        }
        catch (InvalidDataException exception)
        {
            return new PluginOperationResult(false, Error: PluginErrorKind.ManifestInvalid, Detail: exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new PluginOperationResult(false, Error: PluginErrorKind.ManifestInvalid, Detail: exception.Message);
        }
        finally
        {
            if (Directory.Exists(stagingRoot))
                TryDeleteDirectory(stagingRoot);
        }
    }

    private static void ExtractArchiveSafely(Stream archiveStream, string destinationDirectory)
    {
        using ZipArchive archive = new(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
        var rootFull = Path.GetFullPath(destinationDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var buffer = new byte[16384];
        long extractedBytes = 0;

        for (var i = 0; i < archive.Entries.Count; i++)
        {
            ZipArchiveEntry entry = archive.Entries[i];

            if (string.IsNullOrEmpty(entry.FullName))
                continue;

            var targetPath = Path.GetFullPath(Path.Combine(destinationDirectory, entry.FullName));

            if (!targetPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Archive contains an entry outside the target directory.");

            if (entry.FullName[^1] is '/' or '\\')
            {
                _ = Directory.CreateDirectory(targetPath);
                continue;
            }

            if (entry.Length > MaxExtractedBytes - extractedBytes)
                throw new InvalidDataException("Extracted plugin files exceed the size limit.");

            _ = Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using Stream source = entry.Open();
            using FileStream target = File.Create(targetPath);

            while (true)
            {
                var read = source.Read(buffer, 0, buffer.Length);

                if (read == 0)
                    break;

                extractedBytes += read;

                if (extractedBytes > MaxExtractedBytes)
                    throw new InvalidDataException("Extracted plugin files exceed the size limit.");

                target.Write(buffer, 0, read);
            }
        }
    }

    private static string UnwrapSingleRootFolder(string stagingRoot)
    {
        if (File.Exists(Path.Combine(stagingRoot, ManifestFileName)))
            return stagingRoot;

        var files = Directory.GetFiles(stagingRoot);
        var dirs = Directory.GetDirectories(stagingRoot);

        return files.Length == 0 && dirs.Length == 1 ? dirs[0] : stagingRoot;
    }

    private static bool IsSafeDllFileName(string name)
        => name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            && name.Length > 4
            && name.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':']) < 0
            && !name.Contains("..", StringComparison.Ordinal);

    private static bool IsCompatibleWithHost(string? minAppVersion)
    {
        if (string.IsNullOrWhiteSpace(minAppVersion))
            return true;

        Version? hostVersion = typeof(PluginManager).Assembly.GetName().Version;

        if (hostVersion is null or { Major: 1, Minor: 0, Build: 0, Revision: 0 })
            return true;

        var hostString = $"{hostVersion.Major}.{Math.Max(0, hostVersion.Minor)}.{Math.Max(0, hostVersion.Build)}";

        return PluginCoordinates.CompareVersions(hostString, minAppVersion) >= 0;
    }

    private HashSet<string> CollectActiveKeysExceptLocked(string excludedPluginId)
    {
        HashSet<string> keys = new(ScenarioCatalog.BuiltInKeys, StringComparer.Ordinal);

        foreach ((var id, LoadedPluginHandle handle) in _loaded)
        {
            if (string.Equals(id, excludedPluginId, StringComparison.Ordinal))
                continue;

            for (var i = 0; i < handle.Nodes.Count; i++)
                _ = keys.Add(handle.Nodes[i].Summary.Key);
        }

        return keys;
    }

    private static int FindRecordIndex(List<InstalledPluginRecord> records, string pluginId)
    {
        for (var i = 0; i < records.Count; i++)
        {
            if (string.Equals(records[i].Id, pluginId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static void DeleteDirectoryClearingReadOnly(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            FileAttributes attrs = File.GetAttributes(file);

            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(directory, recursive: true);
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            DeleteDirectoryClearingReadOnly(directory);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal async Task<PluginOperationResult> InstallArchiveAsync(string repository, Stream archiveStream, string? fallbackTagVersion, PluginManifest? externalManifest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(archiveStream);

        if (PluginCoordinates.NormalizeRepository(repository) is not string normalizedRepo)
            return new PluginOperationResult(false, Error: PluginErrorKind.InvalidRepository);

        await _mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await InstallArchiveCoreAsync(normalizedRepo, archiveStream, fallbackTagVersion, externalManifest, expectedPluginId: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = _mutationGate.Release();
        }
    }
}
