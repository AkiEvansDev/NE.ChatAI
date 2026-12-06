using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Connections;

namespace NE.ChatAI.Backends.OpenAI;

/// <summary>Client for OpenAI-compatible <c>/chat/completions</c>, <c>/completions</c> and <c>/models</c> endpoints.</summary>
public sealed class OpenAIClient : IChatBackend
{
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly Uri _root;
    private readonly string? _apiKey;
    private readonly bool _isOpenRouter;

    /// <summary>Creates a client targeting an OpenAI-compatible server at <paramref name="address"/>.</summary>
    public OpenAIClient(HttpClient http, Uri address, BackendKind kind = BackendKind.OpenAIChat, string? apiKey = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(address);

        if (address.Scheme is not ("http" or "https"))
            throw new ArgumentException($"'{address}' is not an HTTP or HTTPS address.", nameof(address));

        if (kind is not (BackendKind.OpenAIChat or BackendKind.OpenAIText))
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "OpenAIClient handles only OpenAI-compatible backend kinds.");

        _http = http;
        _root = NormalizeBaseAddress(address);
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        _isOpenRouter = OpenAIGenerateRequest.MatchesDomain(_root.Host, "openrouter.ai");
        Kind = kind;
    }

    public BackendKind Kind { get; }

    private static Uri NormalizeBaseAddress(Uri address)
    {
        var raw = address.AbsoluteUri.TrimEnd('/');

        foreach (var suffix in (ReadOnlySpan<string>)["/chat/completions", "/completions", "/models"])
        {
            if (raw.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                raw = raw[..^suffix.Length];
                break;
            }
        }

        Uri cleaned = new(raw + "/");

        // Bare host roots (https://api.openai.com/, http://localhost:1234/) mount the OpenAI surface under /v1/.
        return string.Equals(cleaned.AbsolutePath, "/", StringComparison.Ordinal)
            ? new Uri(cleaned, "v1/")
            : cleaned;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<BackendModel>> ListModelsAsync(CancellationToken cancellationToken)
        => SseReader.RunBoundedAsync(
            ControlTimeout,
            async ct =>
            {
                using HttpRequestMessage request = CreateRequest(HttpMethod.Get, "models", acceptSse: false);
                using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                await SseReader.EnsureSuccessAsync(response, ct).ConfigureAwait(false);

                Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                ModelsResponse? parsed;

                await using (body.ConfigureAwait(false))
                {
                    try
                    {
                        parsed = await JsonSerializer.DeserializeAsync<ModelsResponse>(body, Json, ct).ConfigureAwait(false);
                    }
                    catch (JsonException exception)
                    {
                        throw new BackendException("The model server returned invalid JSON.", exception);
                    }
                }

                if (parsed?.Data is not { Count: > 0 } entries)
                    return (IReadOnlyList<BackendModel>)[];

                List<BackendModel> models = [with(entries.Count)];

                for (var i = 0; i < entries.Count; i++)
                {
                    ModelEntry entry = entries[i];

                    if (string.IsNullOrWhiteSpace(entry.Id))
                        continue;

                    var id = entry.Id.Trim();
                    var name = string.IsNullOrWhiteSpace(entry.Name) ? id : entry.Name.Trim();
                    var context = PositiveOrNull(entry.ContextLength)
                        ?? PositiveOrNull(entry.TopProvider?.ContextLength)
                        ?? PositiveOrNull(entry.ContextWindow)
                        ?? PositiveOrNull(entry.MaxModelLength);
                    var supportsThinking = SupportsReasoning(entry.SupportedParameters);

                    models.Add(new BackendModel(id, name, context, supportsThinking));
                }

                models.Sort(static (left, right) => string.Compare(left.Id, right.Id, StringComparison.OrdinalIgnoreCase));

                return models;
            },
            cancellationToken
        );

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, bool acceptSse)
    {
        HttpRequestMessage message = new(method, new Uri(_root, relativePath));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(acceptSse ? "text/event-stream" : "application/json"));

        if (_apiKey is not null)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        if (_isOpenRouter)
            _ = message.Headers.TryAddWithoutValidation("X-Title", "NE.ChatAI");

        return message;
    }

    private static int? PositiveOrNull(int? value)
        => value is > 0 ? value : null;

    private static bool SupportsReasoning(IReadOnlyList<string>? parameters)
    {
        if (parameters is null)
            return false;

        for (var i = 0; i < parameters.Count; i++)
        {
            if (string.Equals(parameters[i], "reasoning", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameters[i], "include_reasoning", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parameters[i], "reasoning_effort", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<int> GetContextLengthAsync(string? model, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(model))
            return 0;

        var target = model.Trim();
        IReadOnlyList<BackendModel> models = await ListModelsAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < models.Count; i++)
        {
            if (string.Equals(models[i].Id, target, StringComparison.OrdinalIgnoreCase))
                return models[i].ContextLength ?? 0;
        }

        return 0;
    }

    /// <inheritdoc />
    public Task<int> CountTokensAsync(string text, CancellationToken cancellationToken)
        => throw new NotSupportedException("OpenAI-compatible backends do not expose a standalone tokenizer endpoint.");

    /// <inheritdoc />
    public async IAsyncEnumerable<BackendDelta> StreamAsync(BackendGenerateRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var chatCompletions = Kind == BackendKind.OpenAIChat;
        OpenAIGenerateRequest payload = OpenAIGenerateRequest.From(request, chatCompletions, _root.Host);
        var path = chatCompletions ? "chat/completions" : "completions";

        using HttpRequestMessage message = CreateRequest(HttpMethod.Post, path, acceptSse: true);
        ByteArrayContent content = new(JsonSerializer.SerializeToUtf8Bytes(payload, Json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        message.Content = content;

        using HttpResponseMessage response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await SseReader.EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        await using (body.ConfigureAwait(false))
        {
            await foreach (var data in SseReader.ReadPayloadsAsync(body, cancellationToken).ConfigureAwait(false))
            {
                StreamChunk? chunk;

                try
                {
                    chunk = JsonSerializer.Deserialize<StreamChunk>(data, Json);
                }
                catch (JsonException exception)
                {
                    throw new BackendException("The model server sent invalid stream data.", exception);
                }

                if (chunk is null)
                    continue;

                if (ExtractStreamError(chunk.Error) is string streamError)
                    throw new BackendException(streamError);

                string? text = null;
                string? thought = null;

                if (chunk.Choices is { Count: > 0 })
                {
                    Choice choice = chunk.Choices[0];
                    Delta? delta = choice.Delta;
                    text = chatCompletions ? delta?.Content : choice.Text ?? delta?.Content;
                    thought = NonEmpty(delta?.Reasoning)
                        ?? NonEmpty(delta?.ReasoningContent)
                        ?? NonEmpty(choice.Reasoning)
                        ?? NonEmpty(choice.ReasoningContent);
                }

                var promptTokens = chunk.Usage?.PromptTokens ?? 0;
                var completionTokens = chunk.Usage?.CompletionTokens ?? 0;
                TokenUsage? usage = chunk.Usage is not null && promptTokens >= 0 && completionTokens >= 0 && (promptTokens > 0 || completionTokens > 0)
                    ? new TokenUsage(promptTokens, completionTokens)
                    : null;

                if (!string.IsNullOrEmpty(text) || !string.IsNullOrEmpty(thought) || usage is not null)
                    yield return new BackendDelta(text, thought, usage);
            }
        }
    }

    private static string? ExtractStreamError(JsonElement? error)
    {
        if (error is not JsonElement element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        if (element.ValueKind == JsonValueKind.String)
            return string.IsNullOrWhiteSpace(element.GetString()) ? "The model server reported an error." : element.GetString()!.Trim();

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in (ReadOnlySpan<string>)["message", "error", "detail", "type", "code"])
            {
                if (element.TryGetProperty(prop, out JsonElement value))
                {
                    if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                        return value.GetString()!.Trim();

                    if (value.ValueKind == JsonValueKind.Number)
                        return $"The model server reported error {value.GetRawText()}.";
                }
            }
        }

        return "The model server reported an error.";
    }

    private static string? NonEmpty(string? value)
        => string.IsNullOrEmpty(value) ? null : value;

    /// <inheritdoc />
    public Task AbortAsync(string abortKey, CancellationToken cancellationToken)
        => Task.CompletedTask;

    private sealed record ModelsResponse(IReadOnlyList<ModelEntry>? Data);

    private sealed record ModelEntry(
        string? Id,
        string? Name,
        [property: JsonPropertyName("context_length")] int? ContextLength,
        [property: JsonPropertyName("context_window")] int? ContextWindow,
        [property: JsonPropertyName("max_model_len")] int? MaxModelLength,
        [property: JsonPropertyName("top_provider")] ProviderInfo? TopProvider,
        [property: JsonPropertyName("supported_parameters")] IReadOnlyList<string>? SupportedParameters
    );

    private sealed record ProviderInfo([property: JsonPropertyName("context_length")] int? ContextLength);

    private sealed record StreamChunk(IReadOnlyList<Choice>? Choices, UsageInfo? Usage, JsonElement? Error);

    private sealed record Choice(
        Delta? Delta,
        string? Text,
        string? Reasoning,
        [property: JsonPropertyName("reasoning_content")] string? ReasoningContent
    );

    private sealed record Delta(
        string? Content,
        string? Reasoning,
        [property: JsonPropertyName("reasoning_content")] string? ReasoningContent
    );

    private sealed record UsageInfo(
        [property: JsonPropertyName("prompt_tokens")] int? PromptTokens,
        [property: JsonPropertyName("completion_tokens")] int? CompletionTokens
    );
}
