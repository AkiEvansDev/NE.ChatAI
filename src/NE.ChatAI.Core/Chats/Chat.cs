using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using NE.ChatAI.Characters;
using NE.ChatAI.Samplers;
using NE.ChatAI.Storage;

namespace NE.ChatAI.Chats;

/// <summary>Who wrote a message.</summary>
public enum MessageRole
{
    User,
    Character,
    System
}

/// <summary>One of a reply's variants: its words, the thought before them, and how it was made.</summary>
public sealed record MessageVariant
{
    public string Text { get; init; } = string.Empty;

    /// <summary>Role override when variants of an opening greeting start with different speakers (<c>null</c> inherits <see cref="ChatMessage.Role"/>).</summary>
    public MessageRole? Role { get; init; }

    public string? Thought { get; init; }

    /// <summary>The seed it was generated with; <c>null</c> for a variant not generated — a first message, an edit.</summary>
    public long? Seed { get; init; }

    /// <summary>The id of its generation record in the chat.</summary>
    public string? Generation { get; init; }

    /// <summary>The ids of the generation records that continued it, in the order they ran.</summary>
    public IReadOnlyList<string>? Continuations { get; init; }

    /// <summary>The messages that followed it, kept while another variant is shown; none on the shown one, whose are the chat's own.</summary>
    public IReadOnlyList<ChatMessage>? Tail { get; init; }
}

/// <summary>A message: the reader's words, or a character's reply with its variants and the one chosen.</summary>
public sealed record ChatMessage
{
    public required string Id { get; init; }

    public MessageRole Role { get; init; }

    /// <summary>True when seeded from a character's <c>FirstMessages</c> so multi-turn greetings swipe from the scene's last message until the chat advances.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Greeting { get; init; }

    /// <summary>True when this character reply plays a side character or unprefixed multi-actor turn rather than <c>{{char}}</c> alone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Npc { get; init; }

    /// <summary>Explicit side-character name (<c>/npc Name</c>) shown as the turn's author and speaker prefix; <c>null</c> for an unnamed <c>/npc</c> or normal <c>{{char}}</c> turn.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Speaker { get; init; }

    public IReadOnlyList<MessageVariant> Variants { get; init; } = [];

    public int Chosen { get; init; }

    public DateTimeOffset At { get; init; }

    /// <summary>Whether this message is a side-character turn (<see cref="Npc"/> or an explicit <see cref="Speaker"/>).</summary>
    [JsonIgnore]
    public bool IsNpc => Npc || !string.IsNullOrWhiteSpace(Speaker);

    /// <summary>The variant shown and sent: the chosen one.</summary>
    [JsonIgnore]
    public MessageVariant Current => Variants.Count == 0 ? new MessageVariant() : Variants[Math.Clamp(Chosen, 0, Variants.Count - 1)];
}

/// <summary>Whether a token count came from the model's own tokenizer or is an estimate.</summary>
public enum TokenCounts
{
    Exact,
    Approximate
}

/// <summary>Well-known <see cref="GenerationRecord.Purpose"/> values; a scenario uses its own name.</summary>
public static class GenerationPurpose
{
    public const string Reply = "reply";
    public const string Impersonate = "impersonate";
}

/// <summary>A model call as it was made: the record the charts are drawn from.</summary>
public sealed record GenerationRecord
{
    public required string Id { get; init; }

    public string Purpose { get; init; } = GenerationPurpose.Reply;

    public string? Connection { get; init; }

    public string? Model { get; init; }

    public int ContextLength { get; init; }

    public GenerationSamplers? Samplers { get; init; }

    /// <summary>The prompt's tokens by block: <c>story</c>, <c>history</c>, <c>authorsNote</c> and the rest.</summary>
    public IReadOnlyDictionary<string, int> PromptTokens { get; init; } = new Dictionary<string, int>();

    public int ReplyTokens { get; init; }

    public TokenCounts Counts { get; init; } = TokenCounts.Exact;

    public DateTimeOffset Started { get; init; }

    /// <summary>Seconds from sending the prompt to the first streamed token; <c>null</c> when no token arrived.</summary>
    public double? PromptSeconds { get; init; }

    public double Seconds { get; init; }

    /// <summary>Message id of the turn an auxiliary call ran on, so active-branch statistics drop calls from deleted turns.</summary>
    public string? AnchorMessage { get; init; }

    /// <summary>Every token sent in the prompt, across all blocks.</summary>
    [JsonIgnore]
    public int PromptTokenCount
    {
        get
        {
            var total = 0;

            foreach (var tokens in PromptTokens.Values)
                total += tokens;

            return total;
        }
    }

    /// <summary>Seconds spent streaming tokens after the first one arrived; <c>null</c> when <see cref="PromptSeconds"/> is unknown.</summary>
    [JsonIgnore]
    public double? GenerationSeconds => PromptSeconds is double prompt ? Math.Max(0, Seconds - prompt) : null;
}

/// <summary>What a scenario wrote into a chat: sent in place of a message range (<see cref="Replaces"/>) or right after one message (<see cref="After"/>).</summary>
public sealed record ChatRecord
{
    public required string Id { get; init; }

    /// <summary>The id of the scenario document that wrote this record.</summary>
    public string? Scenario { get; init; }

    /// <summary>Optional tag grouping records of one kind (<see cref="ChatRecords.MaxActivePerTag"/> active anchors kept, latest projected).</summary>
    public string? Tag { get; init; }

    /// <summary>The first and last message ids of the range sent as this record; <c>null</c> for an insertion record.</summary>
    public IReadOnlyList<string>? Replaces { get; init; }

    /// <summary>The message id this record stands after in the feed (and is sent after when <see cref="Replaces"/> is <c>null</c>).</summary>
    public string? After { get; init; }

    /// <summary>Zero-based variant index of the <see cref="After"/> message this record belongs to; <c>null</c> when unscoped to a variant.</summary>
    public int? Variant { get; init; }

    public MessageRole Role { get; init; } = MessageRole.System;

    public string Text { get; init; } = string.Empty;

    /// <summary>An optional format with <c>{0}</c> where <see cref="Text"/> stands when projected into the prompt; <c>null</c> sends <see cref="Text"/> as is.</summary>
    public string? Template { get; init; }

    public string? Thought { get; init; }

    /// <summary>The id of the generation record that produced this text, when one did.</summary>
    public string? Generation { get; init; }

    /// <summary>Whether an insertion record (<see cref="After"/>) is projected only while its anchor message stands at the very end of the history being assembled.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OneTurn { get; init; }

    /// <summary>Whether this record clears <see cref="Tag"/> from its anchor message onward without projecting text or rendering a feed block.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Cleared { get; init; }

    /// <summary>Whether a covered message was edited or deleted since; a stale record is shown as stale and left out of the prompt until remade or edited.</summary>
    public bool Stale { get; init; }
}

/// <summary>Where a scenario-selected picture is shown in the chat.</summary>
public enum ChatVisualTarget
{
    Stage,
    Background
}

/// <summary>A scenario-written visual change (<see cref="ChatVisualTarget.Stage"/> or <see cref="ChatVisualTarget.Background"/>) anchored to a point on the chat timeline.</summary>
public sealed record ChatVisual
{
    public required string Id { get; init; }

    /// <summary>The id of the scenario document that wrote this visual.</summary>
    public string? Scenario { get; init; }

    public ChatVisualTarget Target { get; init; }

    /// <summary>The id of the message this visual takes effect immediately after; <c>null</c> when set before the chat's first message.</summary>
    public string? After { get; init; }

    /// <summary>Zero-based variant index of the <see cref="After"/> message this visual belongs to; <c>null</c> when unscoped to a variant.</summary>
    public int? Variant { get; init; }

    /// <summary>Canonical image key (<c>global.&lt;id&gt;</c>, <c>&lt;char-id&gt;.&lt;id&gt;</c> or <c>chat/&lt;chat-id&gt;/&lt;id&gt;</c>), or <c>null</c> when clearing <see cref="Target"/> from this turn onward.</summary>
    public string? Image { get; init; }

    /// <summary>The id of the generation record that selected or produced this visual, when one did.</summary>
    public string? Generation { get; init; }
}

/// <summary>A chat with a character: its messages, what scenarios wrote into it, and every model call made for it.</summary>
public sealed record Chat : NamedDocument
{
    /// <summary>Optional user-defined chat title shown in the chats panel instead of the last-activity timestamp.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    public string? Character { get; init; }

    public string? Persona { get; init; }

    /// <summary>Linked <see cref="CharacterProfile"/> id when started from a blueprint profile on the Profiles tab.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Profile { get; init; }

    /// <summary>Legacy inline profile snapshot migrated on startup into <see cref="Profile"/>.</summary>
    [JsonPropertyName("profileSnapshot")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LegacyChatProfileSnapshot? LegacyProfileSnapshot { get; init; }

    /// <summary>Creation timestamp used to sort a greeting-less chat before its first message is sent.</summary>
    public DateTimeOffset? Created { get; init; }

    /// <summary>The chat's own seed under <see cref="SeedMode.PerChat"/>.</summary>
    public long? Seed { get; init; }

    public string? AuthorsNote { get; init; }

    public string? Background { get; init; }

    public IReadOnlyList<ChatMessage> Messages { get; init; } = [];

    public IReadOnlyList<ChatRecord> Records { get; init; } = [];

    public IReadOnlyList<ChatVisual> Visuals { get; init; } = [];

    public IReadOnlyList<GenerationRecord> Generations { get; init; } = [];
}
