using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Connections;
using NE.ChatAI.Prompts;
using NE.ChatAI.Samplers;

namespace NE.ChatAI.Backends;

/// <summary>A model advertised by a backend server, with optional context window and reasoning capability metadata.</summary>
public sealed record BackendModel(string Id, string Name, int? ContextLength = null, bool SupportsThinking = false);

/// <summary>Exact prompt and completion token totals reported by a backend at the end of a generation.</summary>
public readonly record struct TokenUsage(int PromptTokens, int ReplyTokens);

/// <summary>One incremental event from a streaming generation: spoken text, reasoning text, or final token usage.</summary>
public readonly record struct BackendDelta(string? Text = null, string? Thought = null, TokenUsage? Usage = null);

/// <summary>Protocol-independent generation inputs handed to an <see cref="IChatBackend"/>.</summary>
public sealed record BackendGenerateRequest
{
    public string? Model { get; init; }

    public required BuiltPrompt Prompt { get; init; }

    public required SamplerPreset Samplers { get; init; }

    public int ContextLength { get; init; } = 8192;

    public long Seed { get; init; } = -1;

    public IReadOnlyList<string> StopSequences { get; init; } = [];

    public bool ExtendedSamplers { get; init; }

    public bool? Thinking { get; init; }

    public string? AbortKey { get; init; }
}

/// <summary>An HTTP or SSE-stream failure returned by a model backend with a human-readable message.</summary>
public sealed class BackendException : HttpRequestException
{
    public BackendException()
    {
    }

    public BackendException(string message) : base(message)
    {
    }

    public BackendException(string message, Exception? innerException) : base(message, innerException)
    {
    }

    public BackendException(string message, Exception? innerException, HttpStatusCode? statusCode) : base(message, innerException, statusCode)
    {
    }
}

/// <summary>Unified client contract across text-completion and chat-completion model backends.</summary>
public interface IChatBackend
{
    BackendKind Kind { get; }

    /// <summary>Lists the server's loaded or available models and any reported context window metadata.</summary>
    Task<IReadOnlyList<BackendModel>> ListModelsAsync(CancellationToken cancellationToken);

    /// <summary>Resolves the server-reported context length for <paramref name="model"/>, or <c>0</c> when unavailable.</summary>
    Task<int> GetContextLengthAsync(string? model, CancellationToken cancellationToken);

    /// <summary>Counts <paramref name="text"/> with the model's exact tokenizer when supported.</summary>
    Task<int> CountTokensAsync(string text, CancellationToken cancellationToken);

    /// <summary>Streams generated text, reasoning deltas and optional final token usage for <paramref name="request"/>.</summary>
    IAsyncEnumerable<BackendDelta> StreamAsync(BackendGenerateRequest request, CancellationToken cancellationToken);

    /// <summary>Requests server-side cancellation when the protocol exposes an explicit abort endpoint.</summary>
    Task AbortAsync(string abortKey, CancellationToken cancellationToken);
}
