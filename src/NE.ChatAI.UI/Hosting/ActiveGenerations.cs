using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NE.ChatAI.Backends;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Hosting;

/// <summary>Per-runtime marker tagging <see cref="DataFolder.Changed"/> events with the controller scope that initiated them.</summary>
internal sealed class ControllerOrigin;

/// <summary>Tags every UI command execution with the active controller's <see cref="ControllerOrigin"/> so self-notifications are skipped.</summary>
internal sealed class DataOriginCommandFilter : IUICommandFilter
{
    public int Order => 0;

    public async Task InvokeAsync(UICommandFilterContext context, Func<Task> next)
    {
        ControllerOrigin? origin = context.Services.GetService<ControllerOrigin>();
        using IDisposable? scope = origin is null ? null : DataFolder.BeginOriginScope(origin);
        await next().ConfigureAwait(false);
    }
}

/// <summary>Tracks active chat turns across per-client runtimes so sibling routes refuse conflicting mutations while a reply or scenario streams.</summary>
internal sealed class ChatActivity
{
    private sealed record ActiveTurn(string ChatId, string? CharacterId, string? PersonaId, string? ProfileId);

    private readonly Lock _lock = new();
    private readonly Dictionary<object, ActiveTurn> _turns = [];

    public bool IsAnyGenerating
    {
        get
        {
            lock (_lock)
                return _turns.Count > 0;
        }
    }

    public void SetActive(object owner, string chatId, string? characterId, string? personaId, string? profileId = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentException.ThrowIfNullOrEmpty(chatId);

        lock (_lock)
            _turns[owner] = new ActiveTurn(chatId, characterId, personaId, profileId);
    }

    public void Clear(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        lock (_lock)
            _ = _turns.Remove(owner);
    }

    public bool IsChatGenerating(string? chatId)
    {
        if (string.IsNullOrEmpty(chatId))
            return false;

        lock (_lock)
        {
            foreach (ActiveTurn turn in _turns.Values)
            {
                if (string.Equals(turn.ChatId, chatId, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }

    public bool IsCharacterGenerating(string? characterId)
    {
        if (string.IsNullOrEmpty(characterId))
            return false;

        lock (_lock)
        {
            foreach (ActiveTurn turn in _turns.Values)
            {
                if (string.Equals(turn.CharacterId, characterId, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }

    public bool IsPersonaGenerating(string? personaId)
    {
        if (string.IsNullOrEmpty(personaId))
            return false;

        lock (_lock)
        {
            foreach (ActiveTurn turn in _turns.Values)
            {
                if (string.Equals(turn.PersonaId, personaId, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }

    public bool IsProfileGenerating(string? profileId)
    {
        if (string.IsNullOrEmpty(profileId))
            return false;

        lock (_lock)
        {
            foreach (ActiveTurn turn in _turns.Values)
            {
                if (string.Equals(turn.ProfileId, profileId, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }
}

/// <summary>Tracks in-flight backend stream keys across concurrent generations so Stop can abort every active server call.</summary>
internal sealed class ActiveGenerations
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, IChatBackend> _inFlight = [with(StringComparer.Ordinal)];

    public IDisposable Track(IChatBackend backend, string abortKey)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentException.ThrowIfNullOrEmpty(abortKey);

        lock (_lock)
            _inFlight[abortKey] = backend;

        return new Registration(this, abortKey);
    }

    public async Task AbortAllAsync(Action<HttpRequestException>? onFailure, CancellationToken cancellationToken)
    {
        KeyValuePair<string, IChatBackend>[] snapshot;

        lock (_lock)
        {
            if (_inFlight.Count == 0)
                return;

            snapshot = [.. _inFlight];
        }

        if (snapshot.Length == 1)
        {
            await AbortOneAsync(snapshot[0].Value, snapshot[0].Key, onFailure, cancellationToken).ConfigureAwait(false);
            return;
        }

        Task[] aborts = new Task[snapshot.Length];

        for (var i = 0; i < snapshot.Length; i++)
            aborts[i] = AbortOneAsync(snapshot[i].Value, snapshot[i].Key, onFailure, cancellationToken);

        await Task.WhenAll(aborts).ConfigureAwait(false);
    }

    private static async Task AbortOneAsync(IChatBackend backend, string abortKey, Action<HttpRequestException>? onFailure, CancellationToken cancellationToken)
    {
        try
        {
            await backend.AbortAsync(abortKey, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            onFailure?.Invoke(exception);
        }
    }

    private void Remove(string abortKey)
    {
        lock (_lock)
            _ = _inFlight.Remove(abortKey);
    }

    private sealed class Registration(ActiveGenerations owner, string key) : IDisposable
    {
        private ActiveGenerations? _owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.Remove(key);
    }
}
