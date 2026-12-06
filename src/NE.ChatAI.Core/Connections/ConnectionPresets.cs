using System;
using System.Collections.Generic;

namespace NE.ChatAI.Connections;

/// <summary>A quick-start connection template that pre-populates protocol, base address and sampler dialect.</summary>
public sealed record ConnectionPreset(string Id, BackendKind Backend, Uri? Address, bool ExtendedSamplers, string? DefaultSecret = null, string? DefaultName = null);

/// <summary>Built-in connection templates offered as an alternative to configuring a server manually.</summary>
public static class ConnectionPresets
{
    public const string ManualId = "manual";
    public const string KoboldCppId = "koboldcpp";
    public const string OpenRouterId = "openrouter";
    public const string FeatherlessId = "featherless";
    public const string DeepSeekId = "deepseek";
    public const string GroqId = "groq";
    public const string LocalOpenAIId = "local-openai";

    /// <summary>All shipped connection templates, starting with manual setup.</summary>
    public static IReadOnlyList<ConnectionPreset> All { get; } =
    [
        new ConnectionPreset(ManualId, BackendKind.OpenAIChat, null, ExtendedSamplers: false),
        new ConnectionPreset(KoboldCppId, BackendKind.KoboldCpp, new Uri("http://localhost:5001/"), ExtendedSamplers: false, DefaultName: "koboldcpp"),
        new ConnectionPreset(OpenRouterId, BackendKind.OpenAIChat, new Uri("https://openrouter.ai/api/v1/"), ExtendedSamplers: true, DefaultSecret: "openrouter", DefaultName: "OpenRouter"),
        new ConnectionPreset(FeatherlessId, BackendKind.OpenAIChat, new Uri("https://api.featherless.ai/v1/"), ExtendedSamplers: true, DefaultSecret: "featherless", DefaultName: "Featherless"),
        new ConnectionPreset(DeepSeekId, BackendKind.OpenAIChat, new Uri("https://api.deepseek.com/v1/"), ExtendedSamplers: false, DefaultSecret: "deepseek", DefaultName: "DeepSeek"),
        new ConnectionPreset(GroqId, BackendKind.OpenAIChat, new Uri("https://api.groq.com/openai/v1/"), ExtendedSamplers: false, DefaultSecret: "groq", DefaultName: "Groq"),
        new ConnectionPreset(LocalOpenAIId, BackendKind.OpenAIChat, new Uri("http://localhost:1234/v1/"), ExtendedSamplers: true, DefaultName: "Local OpenAI")
    ];

    /// <summary>Finds a template by <paramref name="id"/>, falling back to <see cref="ManualId"/>.</summary>
    public static ConnectionPreset Find(string? id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            for (var i = 0; i < All.Count; i++)
            {
                if (string.Equals(All[i].Id, id, StringComparison.Ordinal))
                    return All[i];
            }
        }

        return All[0];
    }
}
