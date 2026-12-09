using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Connections;

namespace NE.ChatAI.Backends.KoboldCpp;

/// <summary>Client for koboldcpp's HTTP API: model discovery, context length, token counting, SSE streaming and generation abort.</summary>
public sealed class KoboldCppClient : IChatBackend
{
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TokenCountTimeout = TimeSpan.FromSeconds(16);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly Uri _root;

    /// <summary>Creates a client targeting the koboldcpp server at <paramref name="address"/>.</summary>
    public KoboldCppClient(HttpClient http, Uri address)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(address);

        if (address.Scheme is not ("http" or "https"))
            throw new ArgumentException($"'{address}' is not an HTTP or HTTPS address.", nameof(address));

        _http = http;
        // An address without its final slash would lose its last segment to the endpoint's path.
        _root = address.AbsoluteUri.EndsWith('/', StringComparison.Ordinal) ? address : new Uri(address.AbsoluteUri + "/");
    }

    public BackendKind Kind => BackendKind.KoboldCpp;

    /// <inheritdoc />
    public async Task<IReadOnlyList<BackendModel>> ListModelsAsync(CancellationToken cancellationToken)
    {
        var raw = (await GetModelAsync(cancellationToken).ConfigureAwait(false)).Trim();

        if (raw.Length == 0)
            return [];

        var context = await GetContextLengthAsync(cancellationToken).ConfigureAwait(false);
        var display = raw.StartsWith("koboldcpp/", StringComparison.Ordinal) ? raw["koboldcpp/".Length..] : raw;

        return [new BackendModel(raw, display, context > 0 ? context : null)];
    }

    /// <summary>The loaded model's name, as koboldcpp reports it (<c>koboldcpp/…</c>).</summary>
    public async Task<string> GetModelAsync(CancellationToken cancellationToken)
    {
        ResultAnswer? answer = await GetJsonAsync<ResultAnswer>("api/v1/model", cancellationToken).ConfigureAwait(false);

        return answer?.Result ?? string.Empty;
    }

    private Task<T?> GetJsonAsync<T>(string path, CancellationToken cancellationToken)
        => SseReader.RunBoundedAsync(
            ControlTimeout,
            async ct =>
            {
                using HttpResponseMessage response = await _http.GetAsync(Endpoint(path), ct).ConfigureAwait(false);
                await SseReader.EnsureSuccessAsync(response, ct).ConfigureAwait(false);

                try
                {
                    return await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false);
                }
                catch (JsonException exception)
                {
                    throw new BackendException("The model server returned invalid JSON.", exception);
                }
            },
            cancellationToken
        );

    private Uri Endpoint(string path)
        => new(_root, path);

    /// <summary>The context the server was started with, in tokens — not the one a client may ask for.</summary>
    public async Task<int> GetContextLengthAsync(CancellationToken cancellationToken)
    {
        ValueAnswer? answer = await GetJsonAsync<ValueAnswer>("api/extra/true_max_context_length", cancellationToken).ConfigureAwait(false);

        return answer?.Value ?? 0;
    }

    /// <inheritdoc />
    Task<int> IChatBackend.GetContextLengthAsync(string? model, CancellationToken cancellationToken)
        => GetContextLengthAsync(cancellationToken);

    /// <summary>How many tokens the model's own tokenizer makes of <paramref name="text"/>: an exact count.</summary>
    public Task<int> CountTokensAsync(string text, CancellationToken cancellationToken)
        => SseReader.RunBoundedAsync(
            TokenCountTimeout,
            async ct =>
            {
                Uri endpoint = Endpoint("api/extra/tokencount");
                HttpResponseMessage response;

                try
                {
                    using ByteArrayContent content = JsonBody(new { prompt = text });
                    response = await _http.PostAsync(endpoint, content, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException exception) when (IsPrematureClose(exception) && !ct.IsCancellationRequested)
                {
                    using ByteArrayContent retryContent = JsonBody(new { prompt = text });
                    response = await _http.PostAsync(endpoint, retryContent, ct).ConfigureAwait(false);
                }

                using (response)
                {
                    await SseReader.EnsureSuccessAsync(response, ct).ConfigureAwait(false);

                    try
                    {
                        ValueAnswer? answer = await response.Content.ReadFromJsonAsync<ValueAnswer>(Json, ct).ConfigureAwait(false);

                        return answer?.Value ?? 0;
                    }
                    catch (JsonException exception)
                    {
                        throw new BackendException("The model server returned invalid JSON.", exception);
                    }
                }
            },
            cancellationToken
        );

    private static ByteArrayContent JsonBody<T>(T value)
    {
        // koboldcpp's HTTP/1.0 server expects a known Content-Length rather than chunked transfer encoding.
        ByteArrayContent content = new(JsonSerializer.SerializeToUtf8Bytes(value, Json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        return content;
    }

    private static bool IsPrematureClose(HttpRequestException exception)
        => exception.HttpRequestError == HttpRequestError.ResponseEnded
            || exception.InnerException is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded };

    /// <inheritdoc />
    async IAsyncEnumerable<BackendDelta> IChatBackend.StreamAsync(BackendGenerateRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        KoboldGenerateRequest koboldRequest = KoboldGenerateRequest.From(
            request.Prompt.Text,
            request.Samplers,
            request.ContextLength,
            request.Seed,
            request.StopSequences,
            request.AbortKey ?? $"ne_{Guid.NewGuid():N}"
        );

        await foreach (var piece in StreamAsync(koboldRequest, cancellationToken).ConfigureAwait(false))
            yield return new BackendDelta(Text: piece);
    }

    /// <summary>Generates from <paramref name="request"/>, yielding the text as it comes; cancelling stops reading, <see cref="AbortAsync"/> stops the server.</summary>
    public async IAsyncEnumerable<string> StreamAsync(KoboldGenerateRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        using HttpRequestMessage message = new(HttpMethod.Post, Endpoint("api/extra/generate/stream")) { Content = JsonBody(request) };
        using HttpResponseMessage response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        await SseReader.EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        await using (body.ConfigureAwait(false))
        {
            await foreach (var payload in SseReader.ReadPayloadsAsync(body, cancellationToken).ConfigureAwait(false))
            {
                StreamEvent? streamEvent;

                try
                {
                    streamEvent = JsonSerializer.Deserialize<StreamEvent>(payload, Json);
                }
                catch (JsonException exception)
                {
                    throw new BackendException("The model server sent invalid stream data.", exception);
                }

                if (streamEvent?.Token is { Length: > 0 } token)
                    yield return token;

                if (streamEvent?.FinishReason is not null)
                    yield break;
            }
        }
    }

    /// <inheritdoc />
    Task IChatBackend.AbortAsync(string abortKey, CancellationToken cancellationToken)
        => AbortAsync(abortKey, cancellationToken);

    /// <summary>Stops the generation started under <paramref name="genKey"/>; what it made so far is the end of the stream.</summary>
    public Task AbortAsync(string genKey, CancellationToken cancellationToken)
        => SseReader.RunBoundedAsync(
            ControlTimeout,
            async ct =>
            {
                using ByteArrayContent content = JsonBody(new { genkey = genKey });
                using HttpResponseMessage response = await _http.PostAsync(Endpoint("api/extra/abort"), content, ct).ConfigureAwait(false);

                await SseReader.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
                return true;
            },
            cancellationToken
        );

    private sealed record ResultAnswer(string? Result);

    private sealed record ValueAnswer(int Value);

    private sealed record StreamEvent(string? Token, [property: JsonPropertyName("finish_reason")] string? FinishReason);
}
