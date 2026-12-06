using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NE.ChatAI.Backends;

/// <summary>Shared bounded HTTP execution, JSON error extraction, and Server-Sent Events line framing for backend clients.</summary>
internal static class SseReader
{
    private const string DataPrefix = "data:";
    private const string DoneMarker = "[DONE]";
    private const int MaxErrorChars = 64 * 1024;
    private const int MaxEventChars = 4 * 1024 * 1024;

    public static async Task<T> RunBoundedAsync<T>(TimeSpan timeout, Func<CancellationToken, Task<T>> callAsync, CancellationToken cancellationToken)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);

        try
        {
            return await callAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BackendException("The model server timed out.", exception);
        }
    }

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        string? detail = null;

        try
        {
            var body = await ReadBoundedErrorAsync(response.Content, cancellationToken).ConfigureAwait(false);
            detail = ExtractErrorMessage(body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }

        var message = string.IsNullOrWhiteSpace(detail)
            ? $"The model server returned {(int)response.StatusCode} ({response.ReasonPhrase ?? response.StatusCode.ToString()})."
            : detail.Trim();

        throw new BackendException(message, innerException: null, response.StatusCode);
    }

    private static async Task<string> ReadBoundedErrorAsync(HttpContent content, CancellationToken cancellationToken)
    {
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        await using (stream.ConfigureAwait(false))
        {
            using StreamReader reader = new(stream);
            StringBuilder buffer = new();
            var chunk = new char[4096];

            while (buffer.Length < MaxErrorChars)
            {
                var toRead = Math.Min(chunk.Length, MaxErrorChars - buffer.Length);
                var read = await reader.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);

                if (read <= 0)
                    break;

                _ = buffer.Append(chunk, 0, read);
            }

            return buffer.ToString();
        }
    }

    internal static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out JsonElement error))
                {
                    if (error.ValueKind == JsonValueKind.String && error.GetString() is { Length: > 0 } errorText)
                        return errorText;

                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out JsonElement nested) && nested.ValueKind == JsonValueKind.String && nested.GetString() is { Length: > 0 } nestedText)
                        return nestedText;
                }

                if (root.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.String && message.GetString() is { Length: > 0 } msgText)
                    return msgText;

                if (root.TryGetProperty("detail", out JsonElement detail) && detail.ValueKind == JsonValueKind.String && detail.GetString() is { Length: > 0 } detailText)
                    return detailText;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    public static async IAsyncEnumerable<string> ReadPayloadsAsync(Stream body, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using StreamReader reader = new(body);
        string? firstDataLine = null;
        StringBuilder? multiLineBuffer = null;

        while (true)
        {
            string? line;

            try
            {
                line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new BackendException("The model stream ended unexpectedly.", exception);
            }

            if (line is null || line.Length == 0)
            {
                if (FlushEventPayload(ref firstDataLine, ref multiLineBuffer) is string eventPayload)
                {
                    if (string.Equals(eventPayload, DoneMarker, StringComparison.Ordinal))
                        yield break;

                    yield return eventPayload;
                }

                if (line is null)
                    yield break;

                continue;
            }

            if (line[0] == ':' || !line.StartsWith(DataPrefix, StringComparison.Ordinal))
                continue;

            ReadOnlySpan<char> slice = line.AsSpan(DataPrefix.Length);

            if (slice.Length > 0 && slice[0] == ' ')
                slice = slice[1..];

            if (slice.Length > MaxEventChars || (multiLineBuffer is not null && multiLineBuffer.Length + slice.Length > MaxEventChars))
                throw new BackendException("The model stream event exceeded the maximum size.");

            if (firstDataLine is null && multiLineBuffer is null)
            {
                firstDataLine = slice.ToString();
            }
            else
            {
                multiLineBuffer ??= new StringBuilder(firstDataLine).Append('\n');
                firstDataLine = null;
                _ = multiLineBuffer.Append(slice).Append('\n');
            }
        }
    }

    private static string? FlushEventPayload(ref string? firstDataLine, ref StringBuilder? multiLineBuffer)
    {
        string raw;

        if (multiLineBuffer is not null)
        {
            if (multiLineBuffer.Length > 0 && multiLineBuffer[^1] == '\n')
                multiLineBuffer.Length--;

            raw = multiLineBuffer.ToString();
            multiLineBuffer = null;
        }
        else if (firstDataLine is not null)
        {
            raw = firstDataLine;
            firstDataLine = null;
        }
        else
        {
            return null;
        }

        var trimmed = raw.Trim();

        return trimmed.Length == 0 ? null : trimmed;
    }
}
