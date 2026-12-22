using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NE.ChatAI.Characters;

public static partial class BlueprintEngine
{
    private enum ClauseOperator
    {
        None,
        Equals,
        NotEquals,
        GreaterOrEqual,
        LessOrEqual,
        Greater,
        Less
    }

    /// <summary>Tests whether <paramref name="expression"/> holds against <paramref name="activeTokens"/> (<c>||</c> over <c>;</c>/<c>&amp;&amp;</c> clauses with <c>=</c>, <c>!=</c>, <c>&gt;=</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&lt;</c>).</summary>
    public static bool EvaluateWhen(string? expression, IReadOnlyDictionary<string, IReadOnlyList<string>> activeTokens)
    {
        ArgumentNullException.ThrowIfNull(activeTokens);

        if (string.IsNullOrWhiteSpace(expression))
            return true;

        ReadOnlySpan<char> remainingBranches = expression.AsSpan();
        var sawNonEmptyBranch = false;

        while (!remainingBranches.IsEmpty)
        {
            var orIndex = remainingBranches.IndexOf("||", StringComparison.Ordinal);
            ReadOnlySpan<char> branch = (orIndex >= 0 ? remainingBranches[..orIndex] : remainingBranches).Trim();
            remainingBranches = orIndex >= 0 ? remainingBranches[(orIndex + 2)..] : [];

            if (branch.IsEmpty)
                continue;

            sawNonEmptyBranch = true;

            if (EvaluateConjunction(branch, activeTokens))
                return true;
        }

        return !sawNonEmptyBranch;
    }

    private static bool EvaluateConjunction(ReadOnlySpan<char> branch, IReadOnlyDictionary<string, IReadOnlyList<string>> activeTokens)
    {
        ReadOnlySpan<char> remaining = branch;

        while (!remaining.IsEmpty)
        {
            ReadOnlySpan<char> clause = NextAndClause(ref remaining);

            if (!clause.IsEmpty && !EvaluateClause(clause, activeTokens))
                return false;
        }

        return true;
    }

    private static ReadOnlySpan<char> NextAndClause(ref ReadOnlySpan<char> span)
    {
        var semi = span.IndexOf(';');
        var amp = span.IndexOf("&&", StringComparison.Ordinal);

        if (semi < 0 && amp < 0)
        {
            ReadOnlySpan<char> tail = span.Trim();
            span = [];
            return tail;
        }

        if (semi >= 0 && (amp < 0 || semi < amp))
        {
            ReadOnlySpan<char> head = span[..semi].Trim();
            span = span[(semi + 1)..];
            return head;
        }

        ReadOnlySpan<char> ampHead = span[..amp].Trim();
        span = span[(amp + 2)..];
        return ampHead;
    }

    private static bool EvaluateClause(ReadOnlySpan<char> clause, IReadOnlyDictionary<string, IReadOnlyList<string>> activeTokens)
    {
        (ClauseOperator op, var operatorIndex, var operatorLength) = FindClauseOperator(clause);

        if (op == ClauseOperator.None || operatorIndex <= 0)
            return true;

        var key = clause[..operatorIndex].Trim().ToString();
        ReadOnlySpan<char> rhs = clause[(operatorIndex + operatorLength)..].Trim();
        IReadOnlyList<string> current = LookupTokens(activeTokens, key);

        if (op is ClauseOperator.GreaterOrEqual or ClauseOperator.LessOrEqual or ClauseOperator.Greater or ClauseOperator.Less)
            return EvaluateNumericClause(current, rhs, op);

        var negated = op == ClauseOperator.NotEquals;

        if (IsNonEmptyCheck(rhs, negated, out var mustBeNonEmpty))
            return mustBeNonEmpty ? current.Count > 0 : current.Count == 0;

        var matched = MatchesAnyValue(current, rhs);

        return negated ? !matched : matched;
    }

    private static (ClauseOperator Op, int Index, int Length) FindClauseOperator(ReadOnlySpan<char> clause)
    {
        for (var i = 0; i < clause.Length; i++)
        {
            var ch = clause[i];
            var next = i + 1 < clause.Length ? clause[i + 1] : '\0';

            if (ch == '!' && next == '=')
                return (ClauseOperator.NotEquals, i, 2);

            if (ch == '>' && next == '=')
                return (ClauseOperator.GreaterOrEqual, i, 2);

            if (ch == '<' && next == '=')
                return (ClauseOperator.LessOrEqual, i, 2);

            if (ch == '=')
                return (ClauseOperator.Equals, i, 1);

            if (ch == '>')
                return (ClauseOperator.Greater, i, 1);

            if (ch == '<')
                return (ClauseOperator.Less, i, 1);
        }

        return (ClauseOperator.None, -1, 0);
    }

    private static bool EvaluateNumericClause(IReadOnlyList<string> current, ReadOnlySpan<char> rhs, ClauseOperator op)
    {
        if (current.Count == 0 || !double.TryParse(Unquote(rhs), NumberStyles.Float, CultureInfo.InvariantCulture, out var bound) || double.IsNaN(bound))
            return false;

        for (var i = 0; i < current.Count; i++)
        {
            if (!double.TryParse(current[i].AsSpan().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var actual) || double.IsNaN(actual))
                continue;

            var matched = op switch
            {
                ClauseOperator.GreaterOrEqual => actual >= bound,
                ClauseOperator.LessOrEqual => actual <= bound,
                ClauseOperator.Greater => actual > bound,
                ClauseOperator.Less => actual < bound,
                _ => false
            };

            if (matched)
                return true;
        }

        return false;
    }

    private static IReadOnlyList<string> LookupTokens(IReadOnlyDictionary<string, IReadOnlyList<string>> activeTokens, string key)
    {
        if (activeTokens.TryGetValue(key, out IReadOnlyList<string>? direct))
            return direct;

        foreach (KeyValuePair<string, IReadOnlyList<string>> pair in activeTokens)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }

        return [];
    }

    private static bool IsNonEmptyCheck(ReadOnlySpan<char> rhs, bool negated, out bool mustBeNonEmpty)
    {
        if (rhs.SequenceEqual("*"))
        {
            mustBeNonEmpty = !negated;
            return true;
        }

        if (rhs.IsEmpty || rhs.SequenceEqual("\"\"") || rhs.SequenceEqual("''"))
        {
            mustBeNonEmpty = negated;
            return true;
        }

        mustBeNonEmpty = false;
        return false;
    }

    private static bool MatchesAnyValue(IReadOnlyList<string> current, ReadOnlySpan<char> rhs)
    {
        if (current.Count == 0)
            return false;

        ReadOnlySpan<char> rest = rhs;

        while (!rest.IsEmpty)
        {
            var pipe = rest.IndexOf('|');
            ReadOnlySpan<char> candidate = Unquote((pipe >= 0 ? rest[..pipe] : rest).Trim());
            rest = pipe >= 0 ? rest[(pipe + 1)..] : [];

            if (candidate.IsEmpty)
                continue;

            for (var i = 0; i < current.Count; i++)
            {
                if (candidate.Equals(current[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> Unquote(ReadOnlySpan<char> span)
        => span.Length >= 2 && ((span[0] == '"' && span[^1] == '"') || (span[0] == '\'' && span[^1] == '\''))
            ? span[1..^1]
            : span;
}
