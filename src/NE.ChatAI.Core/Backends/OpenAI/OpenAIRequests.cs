using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using NE.ChatAI.Prompts;
using NE.ChatAI.Samplers;

namespace NE.ChatAI.Backends.OpenAI;

/// <summary>Wire payload for OpenAI-compatible <c>/chat/completions</c> and <c>/completions</c> streaming calls.</summary>
public sealed record OpenAIGenerateRequest
{
    public required string Model { get; init; }

    public IReadOnlyList<ChatTurn>? Messages { get; init; }

    public string? Prompt { get; init; }

    public bool Stream { get; init; } = true;

    [JsonPropertyName("stream_options")]
    public OpenAIStreamOptions? StreamOptions { get; init; } = new(IncludeUsage: true);

    [JsonPropertyName("max_tokens")]
    public int MaxTokens { get; init; } = 512;

    public double Temperature { get; init; } = 0.8;

    [JsonPropertyName("top_p")]
    public double TopP { get; init; } = 0.95;

    [JsonPropertyName("top_k")]
    public int? TopK { get; init; }

    [JsonPropertyName("min_p")]
    public double? MinP { get; init; }

    [JsonPropertyName("top_a")]
    public double? TopA { get; init; }

    [JsonPropertyName("repetition_penalty")]
    public double? RepetitionPenalty { get; init; }

    [JsonPropertyName("presence_penalty")]
    public double? PresencePenalty { get; init; }

    [JsonPropertyName("frequency_penalty")]
    public double? FrequencyPenalty { get; init; }

    public long? Seed { get; init; }

    public IReadOnlyList<string>? Stop { get; init; }

    public OpenAIReasoning? Reasoning { get; init; }

    [JsonPropertyName("reasoning_effort")]
    public string? ReasoningEffort { get; init; }

    [JsonPropertyName("chat_template_kwargs")]
    public OpenAITemplateArgs? ChatTemplateArgs { get; init; }

    /// <summary>Builds a chat-completion or text-completion payload from <paramref name="request"/> for <paramref name="host"/>.</summary>
    public static OpenAIGenerateRequest From(BackendGenerateRequest request, bool chatCompletions, string host)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(host);

        var model = request.Model?.Trim();

        if (string.IsNullOrEmpty(model))
            throw new BackendException("No model is selected on the connection.");

        SamplerPreset samplers = request.Samplers;
        var extended = request.ExtendedSamplers;
        IReadOnlyList<string>? stop = NormalizeStops(request.StopSequences, extended);
        (OpenAIReasoning? reasoning, var effort, OpenAITemplateArgs? templateArgs) = chatCompletions
            ? MapThinking(request.Thinking, extended, host)
            : (null, null, null);

        return new OpenAIGenerateRequest
        {
            Model = model,
            Messages = chatCompletions ? EnsureMessages(PromptTurns.Coalesce(request.Prompt.Turns)) : null,
            Prompt = chatCompletions ? null : request.Prompt.Text,
            MaxTokens = samplers.ReplyLength,
            Temperature = samplers.Temperature,
            TopP = samplers.TopP,
            TopK = extended && samplers.TopK > 0 ? samplers.TopK : null,
            MinP = extended && samplers.MinP > 0 ? samplers.MinP : null,
            TopA = extended && samplers.TopA > 0 ? samplers.TopA : null,
            RepetitionPenalty = extended && samplers.RepetitionPenalty != 1 ? samplers.RepetitionPenalty : null,
            PresencePenalty = samplers.PresencePenalty != 0 ? samplers.PresencePenalty : null,
            FrequencyPenalty = samplers.FrequencyPenalty != 0 ? samplers.FrequencyPenalty : null,
            Seed = !extended && MatchesDomain(host, "anthropic.com") ? null : request.Seed,
            Stop = stop,
            Reasoning = reasoning,
            ReasoningEffort = effort,
            ChatTemplateArgs = templateArgs
        };
    }

    private static IReadOnlyList<string>? NormalizeStops(IReadOnlyList<string> stops, bool extended)
    {
        if (stops.Count == 0)
            return null;

        if (extended || stops.Count <= 4)
            return stops;

        // Strict OpenAI endpoints reject stop arrays longer than four entries.
        var capped = new string[4];

        for (var i = 0; i < 4; i++)
            capped[i] = stops[i];

        return capped;
    }

    private static (OpenAIReasoning? Reasoning, string? Effort, OpenAITemplateArgs? TemplateArgs) MapThinking(bool? thinking, bool extended, string host)
    {
        if (thinking is not bool enabled)
            return (null, null, null);

        if (MatchesDomain(host, "openrouter.ai"))
            return (new OpenAIReasoning(enabled), null, null);

        if (MatchesDomain(host, "openai.com"))
            return (null, enabled ? "medium" : "minimal", null);

        return extended ? (null, null, new OpenAITemplateArgs(enabled)) : (null, null, null);
    }

    internal static bool MatchesDomain(string host, string domain)
        => host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || (host.Length > domain.Length && host[^(domain.Length + 1)] == '.' && host.EndsWith(domain, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ChatTurn> EnsureMessages(IReadOnlyList<ChatTurn> turns)
        => turns.Count > 0 ? turns : [new ChatTurn("user", string.Empty)];
}

/// <summary>Requests final token usage in the closing SSE chunk.</summary>
public sealed record OpenAIStreamOptions([property: JsonPropertyName("include_usage")] bool IncludeUsage);

/// <summary>OpenRouter's unified reasoning switch.</summary>
public sealed record OpenAIReasoning(bool Enabled);

/// <summary>Template-level reasoning toggle accepted by vLLM, SGLang and llama.cpp servers.</summary>
public sealed record OpenAITemplateArgs([property: JsonPropertyName("enable_thinking")] bool EnableThinking);
