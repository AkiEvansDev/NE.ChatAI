using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Chats;

namespace NE.ChatAI.Prompts;

/// <summary>How many tokens a text makes, and whether the count is the model's own or an estimate.</summary>
public interface ITokenCounter
{
    TokenCounts Kind { get; }

    ValueTask<int> CountAsync(string text, CancellationToken cancellationToken);
}

/// <summary>An estimate where no tokenizer answers: about four characters a token in Latin text, fewer in Cyrillic.</summary>
public sealed class ApproximateTokenCounter : ITokenCounter
{
    public static ApproximateTokenCounter Instance { get; } = new();

    public TokenCounts Kind => TokenCounts.Approximate;

    public ValueTask<int> CountAsync(string text, CancellationToken cancellationToken)
        => ValueTask.FromResult(Estimate(text));

    /// <summary>Latin at four characters a token, any other letter at two and a half — Cyrillic splits finer in most tokenizers.</summary>
    public static int Estimate(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        double tokens = 0;

        foreach (var character in text)
            tokens += character < 0x0250 ? 0.25 : 0.4;

        return (int)Math.Ceiling(tokens);
    }

    /// <summary>Apportions <paramref name="estimatedBlocks"/> via largest-remainder rounding so their sum equals <paramref name="exactPromptTokens"/>.</summary>
    public static IReadOnlyDictionary<string, int> ScaleBlocks(IReadOnlyDictionary<string, int> estimatedBlocks, int exactPromptTokens)
    {
        ArgumentNullException.ThrowIfNull(estimatedBlocks);

        if (exactPromptTokens <= 0)
            return new Dictionary<string, int>(StringComparer.Ordinal);

        var estimatedSum = 0;
        var positiveCount = 0;

        foreach (KeyValuePair<string, int> pair in estimatedBlocks)
        {
            if (pair.Value > 0)
            {
                estimatedSum += pair.Value;
                positiveCount++;
            }
        }

        if (estimatedSum <= 0 || positiveCount == 0)
            return new Dictionary<string, int>(StringComparer.Ordinal) { [PromptBlocks.Story] = exactPromptTokens };

        (string Key, int Floor, double Fraction)[] shares = new (string Key, int Floor, double Fraction)[positiveCount];
        var index = 0;
        var assigned = 0;

        foreach (KeyValuePair<string, int> pair in estimatedBlocks)
        {
            if (pair.Value <= 0)
                continue;

            var exact = (double)pair.Value * exactPromptTokens / estimatedSum;
            var floor = (int)Math.Floor(exact);
            shares[index++] = (pair.Key, floor, exact - floor);
            assigned += floor;
        }

        var remainder = exactPromptTokens - assigned;

        if (remainder > 0)
        {
            Array.Sort(shares, static (left, right) => right.Fraction.CompareTo(left.Fraction));

            for (var i = 0; i < remainder && i < shares.Length; i++)
                shares[i] = (shares[i].Key, shares[i].Floor + 1, shares[i].Fraction);
        }

        Dictionary<string, int> scaled = new(shares.Length, StringComparer.Ordinal);

        for (var i = 0; i < shares.Length; i++)
        {
            if (shares[i].Floor > 0)
                scaled[shares[i].Key] = shares[i].Floor;
        }

        return scaled;
    }
}

/// <summary>Bounded in-memory cache of exact token counts keyed by SHA-256 text digest for the currently loaded model.</summary>
public sealed class TokenCache
{
    /// <summary>Longest string length cached by digest; pathological multi-megabyte inputs bypass hashing.</summary>
    public const int MaxCachedTextLength = 4 * 1024 * 1024;

    private const int MaxEntries = 20_000;
    private const int EvictBatch = 4_000;

    private readonly Dictionary<TextDigest, int> _counts = [];
    private readonly Queue<TextDigest> _order = new();
    private readonly Lock _gate = new();
    private string? _model;

    /// <summary>Keeps counts only while the server runs the same model; another model counts with another tokenizer.</summary>
    public void UseModel(string? model)
    {
        if (string.IsNullOrEmpty(model))
            return;

        lock (_gate)
        {
            if (_model is not null && !string.Equals(_model, model, StringComparison.Ordinal))
            {
                _counts.Clear();
                _order.Clear();
            }

            _model = model;
        }
    }

    public bool TryGet(string text, out int tokens)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length > MaxCachedTextLength)
        {
            tokens = 0;
            return false;
        }

        TextDigest key = DigestOf(text);

        lock (_gate)
            return _counts.TryGetValue(key, out tokens);
    }

    private static TextDigest DigestOf(string text)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        _ = SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan()), hash);

        return new TextDigest(
            BinaryPrimitives.ReadUInt64LittleEndian(hash[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(8, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(16, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(24, 8)),
            text.Length
        );
    }

    public void Add(string text, int tokens)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length > MaxCachedTextLength)
            return;

        TextDigest key = DigestOf(text);

        lock (_gate)
        {
            if (_counts.ContainsKey(key))
            {
                _counts[key] = tokens;
                return;
            }

            if (_counts.Count >= MaxEntries)
            {
                for (var i = 0; i < EvictBatch && _order.TryDequeue(out TextDigest oldest); i++)
                    _ = _counts.Remove(oldest);
            }

            _counts[key] = tokens;
            _order.Enqueue(key);
        }
    }

    private readonly record struct TextDigest(ulong A, ulong B, ulong C, ulong D, int Length);
}

/// <summary>The model's own counts through <paramref name="count"/>, each text asked once while <paramref name="cache"/> keeps it.</summary>
public sealed class CachedTokenCounter(Func<string, CancellationToken, Task<int>> count, TokenCache cache) : ITokenCounter
{
    public TokenCounts Kind => TokenCounts.Exact;

    public async ValueTask<int> CountAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length == 0)
            return 0;

        if (cache.TryGet(text, out var tokens))
            return tokens;

        tokens = await count(text, cancellationToken).ConfigureAwait(false);
        cache.Add(text, tokens);

        return tokens;
    }
}
