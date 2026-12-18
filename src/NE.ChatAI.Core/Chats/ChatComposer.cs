using System;
using System.Collections.Generic;

namespace NE.ChatAI.Chats;

/// <summary>One role-tagged message parsed from the chat composer draft.</summary>
public readonly record struct ChatDraftSegment(MessageRole Role, string Text);

/// <summary>Parsed composer input: outgoing message segments, cleaned draft text without trailing reply directives, and optional <c>/npc</c> reply routing.</summary>
public sealed record ChatParsedDraft(IReadOnlyList<ChatDraftSegment> Segments, string CleanDraft, bool NpcReply = false, string? ReplySpeaker = null);

/// <summary>Splits composer input into role-tagged <c>/scene</c>, <c>/user</c> and <c>/char</c> message segments and optional trailing <c>/npc</c> reply directives.</summary>
public static class ChatComposer
{
    public const string SceneCommand = "scene";
    public const string UserCommand = "user";
    public const string CharacterCommand = "char";
    public const string NpcCommand = "npc";

    /// <summary>Parses <paramref name="draft"/> into ordered non-empty message segments; untagged leading text uses <paramref name="defaultRole"/>.</summary>
    public static IReadOnlyList<ChatDraftSegment> Parse(string? draft, MessageRole defaultRole = MessageRole.User)
        => string.IsNullOrWhiteSpace(draft) ? [] : ParseSegments(draft.AsSpan().Trim(), defaultRole);

    private static List<ChatDraftSegment> ParseSegments(ReadOnlySpan<char> span, MessageRole defaultRole)
    {
        if (span.IsEmpty)
            return [];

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

    /// <summary>Parses <paramref name="draft"/> into outgoing message segments while extracting any trailing <c>/npc [Name]</c> reply directive.</summary>
    public static ChatParsedDraft ParseDraft(string? draft, MessageRole defaultRole = MessageRole.User)
    {
        if (string.IsNullOrWhiteSpace(draft))
            return new ChatParsedDraft([], string.Empty);

        ReadOnlySpan<char> span = draft.AsSpan().Trim();
        var npcReply = TryStripTrailingNpc(span, out ReadOnlySpan<char> cleanSpan, out var replySpeaker);

        return new ChatParsedDraft(ParseSegments(cleanSpan, defaultRole), cleanSpan.ToString(), npcReply, replySpeaker);
    }

    private static bool TryStripTrailingNpc(ReadOnlySpan<char> span, out ReadOnlySpan<char> cleanSpan, out string? replySpeaker)
    {
        for (var cursor = span.Length - 1; cursor >= 0; cursor--)
        {
            if (span[cursor] != '/' || (cursor > 0 && !char.IsWhiteSpace(span[cursor - 1])))
                continue;

            ReadOnlySpan<char> afterSlash = span[(cursor + 1)..];

            if (!MatchesWord(afterSlash, NpcCommand))
                continue;

            ReadOnlySpan<char> rest = afterSlash[NpcCommand.Length..];

            if (rest.IndexOfAny('\r', '\n') >= 0 || HasKnownTag(rest))
                break;

            ReadOnlySpan<char> trimmedSpeaker = rest.Trim().TrimEnd(':').Trim();
            cleanSpan = span[..cursor].TrimEnd();
            replySpeaker = trimmedSpeaker.IsEmpty ? null : trimmedSpeaker.ToString();
            return true;
        }

        cleanSpan = span;
        replySpeaker = null;
        return false;
    }

    private static bool HasKnownTag(ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] != '/' || (i > 0 && !char.IsWhiteSpace(span[i - 1])))
                continue;

            if (TryMatchTag(span[i..], out _, out _) || MatchesWord(span[(i + 1)..], NpcCommand))
                return true;
        }

        return false;
    }
}
