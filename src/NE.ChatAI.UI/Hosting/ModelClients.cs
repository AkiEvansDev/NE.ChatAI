using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NE.ChatAI.Backends;
using NE.ChatAI.Backends.KoboldCpp;
using NE.ChatAI.Backends.OpenAI;
using NE.ChatAI.Chats;
using NE.ChatAI.Connections;
using NE.ChatAI.Prompts;
using NE.ChatAI.Secrets;

namespace NE.ChatAI.Hosting;

/// <summary>Creates protocol-matched backend clients, caches tokenizers and model catalogs per server, and serializes local GPU slots.</summary>
internal sealed class ModelClients(IHttpClientFactory http, IServiceProvider? services = null)
{
    public const string KoboldHttpClientName = "koboldcpp";
    public const string OpenAIHttpClientName = "openai";

    private static readonly TimeSpan ReplyCountPatience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ModelCatalogTtl = TimeSpan.FromMinutes(10);
    private static readonly IDisposable UnlockedSlot = new NoopLease();

    private readonly ConcurrentDictionary<string, TokenCache> _tokenCaches = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedCatalog> _modelCatalogs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _slots = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IChatBackend> ForAsync(ConnectionProfile connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.Address is not Uri address)
            throw new BackendException($"The connection '{connection.Name}' has no server address.");

        if (connection.Backend == BackendKind.KoboldCpp)
            return new KoboldCppClient(http.CreateClient(KoboldHttpClientName), address);

        string? apiKey = null;

        if (!string.IsNullOrWhiteSpace(connection.Secret) && services?.GetService<SecretStore>() is SecretStore secrets)
        {
            try
            {
                apiKey = await secrets.GetAsync(connection.Secret.Trim(), cancellationToken).ConfigureAwait(false);
            }
            catch (SecretUnreadableException exception)
            {
                throw new BackendException(exception.Message, exception);
            }
        }

        return new OpenAIClient(http.CreateClient(OpenAIHttpClientName), address, connection.Backend, apiKey);
    }

    public async ValueTask<IDisposable> AcquireSlotAsync(ConnectionProfile connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.Address is not Uri address || !BackendCapabilities.SerializesRequests(connection.Backend, address))
            return UnlockedSlot;

        SemaphoreSlim gate = _slots.GetOrAdd(SlotKey(address), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        return new SlotLease(() => _ = gate.Release());
    }

    private static string SlotKey(Uri address)
    {
        var host = address.IsLoopback ? "loopback" : address.IdnHost;

        return $"{address.Scheme}://{host}:{address.Port}";
    }

    public async Task<IReadOnlyList<BackendModel>> ListModelsAsync(ConnectionProfile connection, bool refresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.Address is not Uri address)
            return [];

        var key = CatalogKey(connection, address);

        if (!refresh && connection.Backend != BackendKind.KoboldCpp && _modelCatalogs.TryGetValue(key, out CachedCatalog? cached) && DateTimeOffset.UtcNow - cached.FetchedAt < ModelCatalogTtl)
            return cached.Models;

        IChatBackend backend = await ForAsync(connection, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<BackendModel> models = await backend.ListModelsAsync(cancellationToken).ConfigureAwait(false);

        if (connection.Backend == BackendKind.KoboldCpp)
        {
            if (models.Count > 0)
                CacheFor(address).UseModel(models[0].Id);
        }
        else
        {
            _modelCatalogs[key] = new CachedCatalog(models, DateTimeOffset.UtcNow);
        }

        return models;
    }

    private static string CatalogKey(ConnectionProfile connection, Uri address)
        => $"{connection.Backend}:{ServerKey(address)}:{connection.Secret?.Trim() ?? string.Empty}";

    private static string ServerKey(Uri address)
        => address.AbsoluteUri.TrimEnd('/');

    public BackendModel? FindCachedModel(ConnectionProfile connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.Address is not Uri address || string.IsNullOrWhiteSpace(connection.Model))
            return null;

        if (!_modelCatalogs.TryGetValue(CatalogKey(connection, address), out CachedCatalog? cached))
            return null;

        var target = connection.Model.Trim();

        for (var i = 0; i < cached.Models.Count; i++)
        {
            if (string.Equals(cached.Models[i].Id, target, StringComparison.OrdinalIgnoreCase))
                return cached.Models[i];
        }

        return null;
    }

    public async Task<ResolvedContext> ResolveContextAsync(ConnectionProfile connection, IChatBackend backend, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(backend);

        if (connection.Backend != BackendKind.KoboldCpp)
        {
            if (!connection.ContextLength.Auto || string.IsNullOrWhiteSpace(connection.Model))
                return new ResolvedContext(connection.ContextLength.Value, FromServer: false);

            try
            {
                _ = await ListModelsAsync(connection, refresh: false, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // Non-fatal: providers that omit /models or context metadata fall back to ContextLength.Value.
                return new ResolvedContext(connection.ContextLength.Value, FromServer: false);
            }

            var catalogLength = FindCachedModel(connection)?.ContextLength;

            return catalogLength is > 0
                ? new ResolvedContext(catalogLength.Value, FromServer: true)
                : new ResolvedContext(connection.ContextLength.Value, FromServer: false);
        }

        return await ContextLengths.ResolveAsync(connection, backend, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> ResolveModelNameAsync(ConnectionProfile connection, IChatBackend backend, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(backend);

        if (BackendCapabilities.Of(connection.Backend).RequiresModel)
        {
            var configured = connection.Model?.Trim();

            return string.IsNullOrEmpty(configured) ? null : configured;
        }

        try
        {
            IReadOnlyList<BackendModel> models = await backend.ListModelsAsync(cancellationToken).ConfigureAwait(false);

            if (models.Count == 0)
                return null;

            if (connection.Address is Uri address)
                CacheFor(address).UseModel(models[0].Id);

            return models[0].Id;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    public TokenCache CacheFor(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);

        return _tokenCaches.GetOrAdd(ServerKey(address), static _ => new TokenCache());
    }

    public async Task<BuiltPrompt> BuildPromptWithFallbackAsync(PromptSpec spec, ConnectionProfile connection, ModelFormat? format, int contextLength, int replyLength, IChatBackend? backend, string? model, CancellationToken cancellationToken, Action<HttpRequestException>? onFailure = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(connection);

        var trimPercent = connection.ContextLength.TrimPercent;
        var trimBatch = connection.ContextLength.TrimBatch;

        if (backend is not null && connection.Address is Uri address && BackendCapabilities.Of(connection.Backend).SupportsServerTokenizer)
        {
            try
            {
                TokenCache cache = CacheFor(address);
                cache.UseModel(model);
                CachedTokenCounter counter = new(backend.CountTokensAsync, cache);

                return await PromptBuilder.BuildAsync(spec, format, contextLength, replyLength, counter, cancellationToken, trimPercent, trimBatch).ConfigureAwait(false);
            }
            catch (HttpRequestException exception)
            {
                onFailure?.Invoke(exception);
            }
        }

        return await PromptBuilder.BuildAsync(spec, format, contextLength, replyLength, ApproximateTokenCounter.Instance, cancellationToken, trimPercent, trimBatch).ConfigureAwait(false);
    }

    public static async Task<(IReadOnlyDictionary<string, int> PromptBlocks, int ReplyTokens, TokenCounts Counts)> FinalizeCountsAsync(IChatBackend? backend, ConnectionProfile connection, string rawReply, BuiltPrompt? prompt, TokenUsage? streamUsage, Action<HttpRequestException>? onFailure = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(rawReply);

        IReadOnlyDictionary<string, int> fallbackBlocks = prompt?.Blocks ?? new Dictionary<string, int>(StringComparer.Ordinal);

        if (streamUsage is TokenUsage usage)
        {
            IReadOnlyDictionary<string, int> scaled = prompt is null
                ? new Dictionary<string, int>(StringComparer.Ordinal)
                : ApproximateTokenCounter.ScaleBlocks(prompt.Blocks, usage.PromptTokens);

            return (scaled, usage.ReplyTokens, TokenCounts.Exact);
        }

        if (backend is not null && BackendCapabilities.Of(connection.Backend).SupportsServerTokenizer && prompt?.Counts == TokenCounts.Exact)
        {
            using CancellationTokenSource patience = new(ReplyCountPatience);

            try
            {
                var exactReply = rawReply.Length == 0 ? 0 : await backend.CountTokensAsync(rawReply, patience.Token).ConfigureAwait(false);

                return (prompt.Blocks, exactReply, TokenCounts.Exact);
            }
            catch (HttpRequestException exception)
            {
                onFailure?.Invoke(exception);
            }
            catch (OperationCanceledException) when (patience.IsCancellationRequested)
            {
            }
        }

        return (fallbackBlocks, ApproximateTokenCounter.Estimate(rawReply), TokenCounts.Approximate);
    }

    private sealed record CachedCatalog(IReadOnlyList<BackendModel> Models, DateTimeOffset FetchedAt);

    private sealed class SlotLease(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose()
            => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    private sealed class NoopLease : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
