using System;
using System.Collections.Generic;

namespace NE.ChatAI.Chats;

/// <summary>One role-tagged message parsed from the chat composer draft.</summary>
public readonly record struct ChatDraftSegment(MessageRole Role, string Text);

/// <summary>Splits composer input into role-tagged <c>/scene</c>, <c>/user</c> and <c>/char</c> message segments.</summary>
public static class ChatComposer
{
    public const string SceneCommand = "scene";
    public const string UserCommand = "user";
    public const string CharacterCommand = "char";

    /// <summary>Parses <paramref name="draft"/> into ordered non-empty message segments; untagged leading text uses <paramref name="defaultRole"/>.</summary>
    public static IReadOnlyList<ChatDraftSegment> Parse(string? draft, MessageRole defaultRole = MessageRole.User)
    {
        if (string.IsNullOrWhiteSpace(draft))
            return [];

        ReadOnlySpan<char> span = draft.AsSpan().Trim();
        List<ChatDraftSegment> segments = [];
        MessageRole currentRole = defaultRole;
        var segmentStart = 0;
        var cursor = 0;

        while (cursor < span.Length)
        {
            if (span[cursor] == '/' && (cursor == 0 || char.IsWhiteSpace(span[cursor - 1])) && TryMatchTag(span[cursor..], out MessageRole nextRole, out var tagLength))
            {
                AddIfNonEmpty(segments, currentRole, span[segmentStart..cursor]);
                currentRole = nextRole;
                cursor += tagLength;
                segmentStart = cursor;
                continue;
            }

            cursor++;
        }

        AddIfNonEmpty(segments, currentRole, span[segmentStart..]);

        return segments;
    }

    private static bool TryMatchTag(ReadOnlySpan<char> slice, out MessageRole role, out int consumedLength)
    {
        ReadOnlySpan<char> afterSlash = slice[1..];

        if (MatchesWord(afterSlash, SceneCommand))
        {
            role = MessageRole.System;
            consumedLength = 1 + SceneCommand.Length;
            return true;
        }

        if (MatchesWord(afterSlash, UserCommand))
        {
            role = MessageRole.User;
            consumedLength = 1 + UserCommand.Length;
            return true;
        }

        if (MatchesWord(afterSlash, CharacterCommand))
        {
            role = MessageRole.Character;
            consumedLength = 1 + CharacterCommand.Length;
            return true;
        }

        role = default;
        consumedLength = 0;
        return false;
    }

    private static bool MatchesWord(ReadOnlySpan<char> text, string word)
        => text.StartsWith(word, StringComparison.OrdinalIgnoreCase)
            && (text.Length == word.Length || char.IsWhiteSpace(text[word.Length]));

    private static void AddIfNonEmpty(List<ChatDraftSegment> segments, MessageRole role, ReadOnlySpan<char> rawText)
    {
        ReadOnlySpan<char> trimmed = rawText.Trim();

        if (!trimmed.IsEmpty)
            segments.Add(new ChatDraftSegment(role, trimmed.ToString()));
    }
}
