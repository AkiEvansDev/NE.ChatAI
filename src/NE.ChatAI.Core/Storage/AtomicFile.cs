using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NE.ChatAI.Storage;

/// <summary>A file written whole or not at all: to a temporary name beside it, then moved over it.</summary>
public static partial class AtomicFile
{
    public const string TemporaryExtension = ".tmp";
    private const int MinWriteBufferSize = 4096;
    private const int MaxWriteBufferSize = 65536;
    private const int MaxRetryAttempts = 8;
    private const int InitialRetryDelayMilliseconds = 2;
    private const int MaxRetryDelayMilliseconds = 64;

    /// <summary>Reads <paramref name="path"/> while coordinating with concurrent atomic moves or deletes on Windows.</summary>
    public static async Task<byte[]> ReadBytesAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var key = NormalizeGateKey(path);
        PathGate gate = AcquireGate(key);

        try
        {
            await gate.EnterReadAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                FileStream stream = await OpenReadStreamAsync(path, cancellationToken).ConfigureAwait(false);

                await using (stream.ConfigureAwait(false))
                {
                    var length = stream.Length;
                    var buffer = new byte[checked((int)length)];
                    var offset = 0;

                    while (offset < buffer.Length)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken).ConfigureAwait(false);

                        if (read == 0)
                            return buffer[..offset];

                        offset += read;
                    }

                    return buffer;
                }
            }
            finally
            {
                gate.ExitRead();
            }
        }
        finally
        {
            ReleaseGate(key, gate);
        }
    }

    private static async Task<FileStream> OpenReadStreamAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, MinWriteBufferSize, FileOptions.Asynchronous);
            }
            catch (Exception exception) when (attempt < MaxRetryAttempts && IsTransientFileContention(exception, path))
            {
                await Task.Delay(RetryDelayMilliseconds(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransientFileContention(Exception exception, string path)
        => exception is not FileNotFoundException and not DirectoryNotFoundException
            && (exception is IOException or UnauthorizedAccessException)
            && !Directory.Exists(path);

    private static int RetryDelayMilliseconds(int attempt)
        => Math.Min(InitialRetryDelayMilliseconds << attempt, MaxRetryDelayMilliseconds);

    public static async Task WriteAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
            _ = Directory.CreateDirectory(directory);

        var temporary = $"{path}.{Guid.NewGuid():N}{TemporaryExtension}";

        try
        {
            var bufferSize = Math.Clamp(content.Length, MinWriteBufferSize, MaxWriteBufferSize);
            FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.WriteThrough);

            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await MoveOverwriteAsync(temporary, path, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>Streams <paramref name="content"/> atomically to <paramref name="path"/> via a temporary sibling file.</summary>
    public static async Task WriteAsync(string path, Stream content, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(content);

        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
            _ = Directory.CreateDirectory(directory);

        var temporary = $"{path}.{Guid.NewGuid():N}{TemporaryExtension}";

        try
        {
            FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None, MaxWriteBufferSize, FileOptions.Asynchronous | FileOptions.WriteThrough);

            await using (stream.ConfigureAwait(false))
            {
                await content.CopyToAsync(stream, MaxWriteBufferSize, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await MoveOverwriteAsync(temporary, path, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static async Task MoveOverwriteAsync(string temporary, string path, CancellationToken cancellationToken)
    {
        var key = NormalizeGateKey(path);
        PathGate gate = AcquireGate(key);

        try
        {
            await gate.EnterWriteAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        File.Move(temporary, path, overwrite: true);
                        return;
                    }
                    catch (Exception exception) when (attempt < MaxRetryAttempts && IsTransientFileContention(exception, path))
                    {
                        await Task.Delay(RetryDelayMilliseconds(attempt), cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                gate.ExitWrite();
            }
        }
        finally
        {
            ReleaseGate(key, gate);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Copies <paramref name="sourcePath"/> to <paramref name="targetPath"/> atomically via a temporary sibling file.</summary>
    public static void Copy(string sourcePath, string targetPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(targetPath);

        if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
            return;

        var directory = Path.GetDirectoryName(targetPath);

        if (!string.IsNullOrEmpty(directory))
            _ = Directory.CreateDirectory(directory);

        var temporary = $"{targetPath}.{Guid.NewGuid():N}{TemporaryExtension}";

        try
        {
            using (Stream source = OpenRead(sourcePath))
            using (FileStream destination = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None, MaxWriteBufferSize, FileOptions.WriteThrough))
            {
                source.CopyTo(destination, MaxWriteBufferSize);
                destination.Flush();
            }

            MoveOverwrite(temporary, targetPath);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>Opens <paramref name="path"/> for shared reading while coordinating with concurrent atomic replacements on Windows.</summary>
    public static FileStream OpenRead(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var key = NormalizeGateKey(path);
        PathGate gate = AcquireGate(key);
        gate.EnterRead();

        try
        {
            return OpenGatedReadStream(path, key, gate);
        }
        catch
        {
            gate.ExitRead();
            ReleaseGate(key, gate);
            throw;
        }
    }

    private static GatedReadStream OpenGatedReadStream(string path, string key, PathGate gate)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new GatedReadStream(path, key, gate).Arm();
            }
            catch (Exception exception) when (attempt < MaxRetryAttempts && IsTransientFileContention(exception, path))
            {
                Thread.Sleep(RetryDelayMilliseconds(attempt));
            }
        }
    }

    private static void MoveOverwrite(string temporary, string path)
    {
        var key = NormalizeGateKey(path);
        PathGate gate = AcquireGate(key);

        try
        {
            gate.EnterWrite();

            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(temporary, path, overwrite: true);
                        return;
                    }
                    catch (Exception exception) when (attempt < MaxRetryAttempts && IsTransientFileContention(exception, path))
                    {
                        Thread.Sleep(RetryDelayMilliseconds(attempt));
                    }
                }
            }
            finally
            {
                gate.ExitWrite();
            }
        }
        finally
        {
            ReleaseGate(key, gate);
        }
    }

    /// <summary>Deletes <paramref name="path"/> if present, coordinating with concurrent readers on Windows.</summary>
    public static void DeleteFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var key = NormalizeGateKey(path);
        PathGate gate = AcquireGate(key);

        try
        {
            gate.EnterWrite();

            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(path))
                            File.Delete(path);

                        return;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        return;
                    }
                    catch (FileNotFoundException)
                    {
                        return;
                    }
                    catch (Exception exception) when (attempt < MaxRetryAttempts && IsTransientFileContention(exception, path))
                    {
                        Thread.Sleep(RetryDelayMilliseconds(attempt));
                    }
                }
            }
            finally
            {
                gate.ExitWrite();
            }
        }
        finally
        {
            ReleaseGate(key, gate);
        }
    }

    /// <summary>Deletes unfinished temporary files left behind under <paramref name="directory"/> after a crash.</summary>
    public static void SweepTemporaries(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        foreach (var temporary in Directory.EnumerateFiles(directory, "*" + TemporaryExtension, SearchOption.AllDirectories))
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Being written right now: the next sweep takes it if it is still there.
            }
        }
    }
}
