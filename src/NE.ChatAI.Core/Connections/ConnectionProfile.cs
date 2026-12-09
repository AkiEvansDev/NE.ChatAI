using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Connections;

/// <summary>How a backend expects an assembled prompt to be handed over.</summary>
public enum PromptMode
{
    /// <summary>One formatted text rendered through a <see cref="Prompts.ModelFormat"/>.</summary>
    Text,

    /// <summary>Role-tagged chat messages formatted by the server's own template.</summary>
    Messages
}

/// <summary>Which HTTP wire protocol a connection talks to.</summary>
[JsonConverter(typeof(BackendKindJsonConverter))]
public enum BackendKind
{
    /// <summary>koboldcpp's own API: text completion, its tokenizer, its streaming and abort.</summary>
    [JsonStringEnumMemberName("koboldcpp")]
    KoboldCpp,

    /// <summary>OpenAI-compatible <c>/chat/completions</c> SSE API: the provider applies the model's turn template.</summary>
    [JsonStringEnumMemberName("openaiChat")]
    OpenAIChat,

    /// <summary>OpenAI-compatible <c>/completions</c> SSE API: sends formatted text rendered through a <see cref="Prompts.ModelFormat"/>.</summary>
    [JsonStringEnumMemberName("openaiText")]
    OpenAIText
}

/// <summary>Capabilities implied by a <see cref="BackendKind"/> so UI and runners never branch on vendor names.</summary>
public readonly record struct BackendCapabilities(PromptMode PromptMode, bool RequiresModel, bool SupportsSecret, bool SupportsExtendedSamplers, bool SupportsServerTokenizer)
{
    /// <summary>Returns the protocol capabilities of <paramref name="kind"/>.</summary>
    public static BackendCapabilities Of(BackendKind kind)
        => kind switch
        {
            BackendKind.OpenAIChat => new BackendCapabilities(PromptMode.Messages, RequiresModel: true, SupportsSecret: true, SupportsExtendedSamplers: true, SupportsServerTokenizer: false),
            BackendKind.OpenAIText => new BackendCapabilities(PromptMode.Text, RequiresModel: true, SupportsSecret: true, SupportsExtendedSamplers: true, SupportsServerTokenizer: false),
            _ => new BackendCapabilities(PromptMode.Text, RequiresModel: false, SupportsSecret: false, SupportsExtendedSamplers: false, SupportsServerTokenizer: true)
        };

    /// <summary>Whether concurrent calls targeting <paramref name="address"/> should queue behind a single server slot.</summary>
    public static bool SerializesRequests(BackendKind kind, Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);

        return kind == BackendKind.KoboldCpp || address.IsLoopback;
    }
}

/// <summary>How long a context is and how old history messages drop in grid-aligned batches once it fills up.</summary>
public sealed record ContextLength
{
    /// <summary>Default context percentage at which old history messages start dropping.</summary>
    public const int DefaultTrimPercent = 90;

    /// <summary>Default grid-aligned batch size in history messages dropped at once.</summary>
    public const int DefaultTrimBatch = 16;

    /// <summary>Ask the server for the active model's context window when supported.</summary>
    public bool Auto { get; init; } = true;

    /// <summary>The context in tokens when <see cref="Auto"/> is off, or the server cannot tell.</summary>
    public int Value { get; init; } = 8192;

    /// <summary>Percentage of the resolved context window (<c>10..100</c>) at which old history messages start dropping.</summary>
    public int TrimPercent { get; init; } = DefaultTrimPercent;

    /// <summary>Grid-aligned batch size in history messages (<c>1..256</c>) dropped at once when <see cref="TrimPercent"/> is exceeded.</summary>
    public int TrimBatch { get; init; } = DefaultTrimBatch;
}

/// <summary>
/// A server and, by reference, the parts a chat is generated with: switching the connection switches all of them, and one prompt
/// preset serves every model.
/// </summary>
public sealed record ConnectionProfile : NamedDocument
{
    [JsonConverter(typeof(BackendKindJsonConverter))]
    public BackendKind Backend { get; init; } = BackendKind.KoboldCpp;

    public Uri? Address { get; init; }

    /// <summary>The name of the secret holding the API key — never the key itself.</summary>
    public string? Secret { get; init; }

    /// <summary>The model identifier sent to multi-model servers; <c>null</c> when the server runs one loaded model.</summary>
    public string? Model { get; init; }

    /// <summary>Whether open-weight samplers (<c>min_p</c>, <c>top_k</c>, <c>repetition_penalty</c>, <c>top_a</c>) are sent on OpenAI-compatible requests.</summary>
    public bool ExtendedSamplers { get; init; }

    /// <summary>Whether the chosen chat-completion model exposes a controllable reasoning toggle.</summary>
    public bool SupportsThinking { get; init; }

    /// <summary>Whether reasoning is enabled on chat-completion connections when <see cref="SupportsThinking"/> is on.</summary>
    public bool Thinking { get; init; }

    public ContextLength ContextLength { get; init; } = new();

    /// <summary>The model format's id; read only by text-completion backends.</summary>
    public string? Instruct { get; init; }

    /// <summary>The system prompt's id.</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>The prompt preset's id.</summary>
    public string? Prompt { get; init; }

    /// <summary>The sampler preset's id.</summary>
    public string? Samplers { get; init; }
}

internal sealed class BackendKindJsonConverter : JsonConverter<BackendKind>
{
    public override BackendKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();

        return value switch
        {
            "koboldcpp" or "KoboldCpp" => BackendKind.KoboldCpp,
            "openaiChat" or "OpenAIChat" or "openrouter" or "OpenRouter" => BackendKind.OpenAIChat,
            "openaiText" or "OpenAIText" => BackendKind.OpenAIText,
            _ => throw new JsonException($"Unknown backend kind '{value}'.")
        };
    }

    public override void Write(Utf8JsonWriter writer, BackendKind value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStringValue(value switch
        {
            BackendKind.OpenAIChat => "openaiChat",
            BackendKind.OpenAIText => "openaiText",
            _ => "koboldcpp"
        });
    }
}
