using System;
using System.Text;

namespace NE.ChatAI.Prompts;

/// <summary>Separates a streaming model reply into spoken <see cref="Text"/> and reasoning <see cref="Thought"/>.</summary>
public sealed class ReplyReader
{
    private const string ThinkOpen = "<think>";
    private const string ThinkClose = "</think>";

    private readonly ThoughtFormat _thought;
    private readonly string _marker;
    private readonly string _label;
    private readonly string _trimmedSuffix;
    private readonly bool _hasTrimmedSuffix;
    private readonly int _maxFormatSuffixLength;
    private readonly string _speakerPrefix;
    private readonly bool _speakerPreFilled;
    private readonly StringBuilder _raw = new();
    private readonly StringBuilder _channelThought = new();
    private string _cachedChannelThought = string.Empty;
    private string _closedInlineThought = string.Empty;
    private int _formatThoughtStart;
    private int _checkedFormatLength;
    private int _tagThoughtStart = -1;
    private int _checkedTagLength;
    private int _spokenOffset = -1;
    private bool _channelDirty;
    private bool _complete;

    public ReplyReader(ThoughtFormat thought, string? speaker = null, bool speakerPreFilled = false)
    {
        ArgumentNullException.ThrowIfNull(thought);

        _thought = thought;
        (_marker, _label) = SplitPrefix(thought.Prefix);
        _trimmedSuffix = thought.Suffix.Trim('\r', '\n');
        _hasTrimmedSuffix = _trimmedSuffix.Length > 0 && !string.Equals(_trimmedSuffix, thought.Suffix, StringComparison.Ordinal);
        _maxFormatSuffixLength = Math.Max(thought.Suffix.Length, _trimmedSuffix.Length);
        _speakerPrefix = string.IsNullOrWhiteSpace(speaker) ? string.Empty : $"{speaker.Trim()}:";
        _speakerPreFilled = speakerPreFilled;
        _formatThoughtStart = thought.OpenedByPrompt ? 0 : -1;
    }

    private static (string Marker, string Label) SplitPrefix(string prefix)
    {
        var trimmed = prefix.TrimStart();
        var close = trimmed.StartsWith('<', StringComparison.Ordinal) ? trimmed.IndexOf('>', StringComparison.Ordinal) : trimmed.StartsWith('[', StringComparison.Ordinal) ? trimmed.IndexOf(']', StringComparison.Ordinal) : -1;

        return close > 0 ? (trimmed[..(close + 1)], trimmed[(close + 1)..].Trim()) : (string.Empty, trimmed.Trim());
    }

    /// <summary>What the character says so far, without the thought.</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>What the model thought before it answered; empty for a model that does not.</summary>
    public string Thought { get; private set; } = string.Empty;

    /// <summary>Takes the next spoken or raw piece of the stream and answers whether <see cref="Text"/> or <see cref="Thought"/> changed.</summary>
    public bool Append(string piece)
    {
        ArgumentNullException.ThrowIfNull(piece);

        if (piece.Length == 0)
            return false;

        _ = _raw.Append(piece);

        return Split();
    }

    /// <summary>Takes an out-of-band reasoning delta from a chat-completion stream and answers whether <see cref="Thought"/> changed.</summary>
    public bool AppendThought(string piece)
    {
        ArgumentNullException.ThrowIfNull(piece);

        if (piece.Length == 0)
            return false;

        _ = _channelThought.Append(piece);
        _channelDirty = true;

        return Split();
    }

    /// <summary>Finalizes the stream, flushing any unfinished opening marker as text while keeping an unclosed thought in <see cref="Thought"/>.</summary>
    public bool Complete()
    {
        _complete = true;

        return Split();
    }

    private bool Split()
    {
        var text = Text;
        var thought = Thought;
        string nextText;
        string inlineThought;

        if (_spokenOffset >= 0)
        {
            nextText = _raw.ToString(_spokenOffset, _raw.Length - _spokenOffset).TrimStart();
            inlineThought = _closedInlineThought;
        }
        else if (_formatThoughtStart >= 0)
        {
            (nextText, inlineThought) = ReadOpenFormatThought();
        }
        else if (_tagThoughtStart >= 0)
        {
            (nextText, inlineThought) = ReadOpenTagThought();
        }
        else
        {
            var raw = _raw.ToString();
            (nextText, inlineThought) = (_thought.IsDefined ? ReadFormat(raw) : null) ?? ReadTags(raw);
        }

        if (_channelDirty)
        {
            _cachedChannelThought = _channelThought.ToString().Trim();
            _channelDirty = false;
        }

        var channel = _cachedChannelThought;
        nextText = StripSpeaker(nextText);
        Text = _complete ? nextText.TrimEnd('\r', '\n') : nextText;
        Thought = channel.Length == 0 ? inlineThought : inlineThought.Length == 0 ? channel : $"{channel}\n\n{inlineThought}";

        return !string.Equals(text, Text, StringComparison.Ordinal) || !string.Equals(thought, Thought, StringComparison.Ordinal);
    }

    private (string Text, string Thought) ReadOpenFormatThought()
    {
        var window = _raw.ToString(_formatThoughtStart, _raw.Length - _formatThoughtStart);
        var scanFrom = Math.Max(0, _checkedFormatLength - _maxFormatSuffixLength);
        var close = window.IndexOf(_thought.Suffix, scanFrom, StringComparison.Ordinal);

        if (close >= 0)
            return CloseInlineThought(window, close, _thought.Suffix.Length, _formatThoughtStart);

        // SillyTavern reasoning templates often wrap the closing tag in extra newlines the model itself may omit.
        if (_hasTrimmedSuffix)
        {
            var fallbackClose = window.IndexOf(_trimmedSuffix, scanFrom, StringComparison.Ordinal);

            if (fallbackClose >= 0)
                return CloseInlineThought(window, fallbackClose, _trimmedSuffix.Length, _formatThoughtStart);
        }

        _checkedFormatLength = window.Length;

        return (string.Empty, window.Trim());
    }

    private (string Text, string Thought) CloseInlineThought(string window, int closeIndex, int suffixLength, int windowStart)
    {
        var afterSuffix = closeIndex + suffixLength;
        var thought = window[..closeIndex].Trim();
        _closedInlineThought = thought;
        _spokenOffset = windowStart + afterSuffix;

        return (window[afterSuffix..].TrimStart(), thought);
    }

    private (string Text, string Thought) ReadOpenTagThought()
    {
        var window = _raw.ToString(_tagThoughtStart, _raw.Length - _tagThoughtStart);
        var scanFrom = Math.Max(0, _checkedTagLength - ThinkClose.Length);
        var close = window.IndexOf(ThinkClose, scanFrom, StringComparison.Ordinal);

        if (close >= 0)
            return CloseInlineThought(window, close, ThinkClose.Length, _tagThoughtStart);

        _checkedTagLength = window.Length;

        return (string.Empty, window.Trim());
    }

    private (string Text, string Thought)? ReadFormat(string raw)
    {
        var label = LabelEnd(raw);

        if (label == Opening.None)
            return null;

        if (label == Opening.Pending)
            return _complete ? (raw, string.Empty) : (string.Empty, string.Empty);

        _formatThoughtStart = label;

        return ReadOpenFormatThought();
    }

    private int LabelEnd(string raw)
    {
        ReadOnlySpan<char> trimmed = raw.AsSpan().TrimStart();
        var lead = raw.Length - trimmed.Length;

        if (trimmed.IsEmpty)
            return _marker.Length > 0 && !_complete ? Opening.Pending : Opening.None;

        // A marker with no label (<think>, [THINK]) stands whole after any leading whitespace.
        if (_label.Length == 0)
            return trimmed.StartsWith(_marker, StringComparison.Ordinal) ? lead + _marker.Length : !_complete && _marker.AsSpan().StartsWith(trimmed, StringComparison.Ordinal) ? Opening.Pending : Opening.None;

        // After leading whitespace, require the explicit marker (<|channel>) so indented prose ("  thought\n") stays text.
        if (lead > 0)
        {
            if (_marker.Length == 0)
                return Opening.None;

            if (!trimmed.StartsWith(_marker, StringComparison.Ordinal))
                return !_complete && _marker.AsSpan().StartsWith(trimmed, StringComparison.Ordinal) ? Opening.Pending : Opening.None;
        }
        else if (_marker.Length > 0 && raw.Length <= _marker.Length && _marker.StartsWith(raw, StringComparison.Ordinal))
        {
            return Opening.Pending;
        }

        var start = lead > 0 ? lead + _marker.Length : SkipPartialMarker(raw);
        ReadOnlySpan<char> rest = raw.AsSpan(start);

        if (rest.StartsWith(_label, StringComparison.Ordinal))
        {
            var end = start + _label.Length;

            // "thoughtful" is a word, not the label: the label is followed by a line break, the suffix, or nothing yet.
            if (end == raw.Length)
                return Opening.Pending;

            ReadOnlySpan<char> afterLabel = raw.AsSpan(end);

            if (raw[end] is '\n' or '\r'
                || afterLabel.StartsWith(_thought.Suffix, StringComparison.Ordinal)
                || (_trimmedSuffix.Length > 0 && afterLabel.StartsWith(_trimmedSuffix, StringComparison.Ordinal)))
            {
                return end;
            }

            // A space after a bare unprefixed word ("thought about it") is prose unless the format's own prefix ends with a space.
            if (raw[end] == ' ' && (start > 0 || _thought.Prefix.EndsWith(' ', StringComparison.Ordinal)))
                return end;

            return Opening.None;
        }

        return (start == 0 || rest.Length > 0) && _label.AsSpan().StartsWith(rest, StringComparison.Ordinal) ? Opening.Pending : Opening.None;
    }

    private int SkipPartialMarker(string raw)
    {
        if (_marker.Length == 0 || raw.Length == 0)
            return 0;

        if (raw.StartsWith(_marker, StringComparison.Ordinal))
            return _marker.Length;

        // koboldcpp may drop leading characters of a special token marker (<|channel>thought -> |channel>thought or channel>thought) or leave only '<'.
        var close = raw.IndexOf(_marker[^1], StringComparison.Ordinal);

        if (close >= 1 && close < _marker.Length && _marker.AsSpan().EndsWith(raw.AsSpan(0, close + 1), StringComparison.Ordinal))
            return close + 1;

        return raw[0] == _marker[0] ? 1 : 0;
    }

    private (string Text, string Thought) ReadTags(string raw)
    {
        ReadOnlySpan<char> rest = raw.AsSpan().TrimStart();
        var start = raw.Length - rest.Length;

        if (!rest.StartsWith(ThinkOpen, StringComparison.Ordinal))
        {
            var pending = !_complete && !rest.IsEmpty && ThinkOpen.AsSpan().StartsWith(rest, StringComparison.Ordinal);

            return pending ? (string.Empty, string.Empty) : (raw, string.Empty);
        }

        _tagThoughtStart = start + ThinkOpen.Length;

        return ReadOpenTagThought();
    }

    private string StripSpeaker(string text)
    {
        if (text.Length == 0)
            return text;

        if (_speakerPrefix.Length > 0)
        {
            ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();

            if (trimmed.IsEmpty)
                return string.Empty;

            if (trimmed.StartsWith(_speakerPrefix, StringComparison.OrdinalIgnoreCase))
                return trimmed[_speakerPrefix.Length..].TrimStart().ToString();

            if (!_complete && _speakerPrefix.AsSpan().StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
                return string.Empty;
        }

        return _speakerPreFilled ? text.TrimStart(' ') : text;
    }

    private static class Opening
    {
        public const int None = -1;
        public const int Pending = -2;
    }
}
