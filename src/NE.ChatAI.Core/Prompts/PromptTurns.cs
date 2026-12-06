using System;
using System.Collections.Generic;
using System.Text;

namespace NE.ChatAI.Prompts;

/// <summary>One normalized chat-completion message ready for wire serialization.</summary>
public sealed record ChatTurn(string Role, string Content);

/// <summary>Normalizes logical <see cref="PromptTurn"/> sequences into chat-completion messages and readable transcripts.</summary>
public static class PromptTurns
{
    /// <summary>Merges adjacent turns of the same <see cref="PromptRole"/> so strict alternating templates accept the conversation.</summary>
    public static IReadOnlyList<ChatTurn> Coalesce(IReadOnlyList<PromptTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);

        if (turns.Count == 0)
            return [];

        List<ChatTurn> merged = [with(turns.Count)];
        PromptRole? currentRole = null;
        StringBuilder buffer = new();

        for (var i = 0; i < turns.Count; i++)
        {
            PromptTurn turn = turns[i];

            if (turn.Text.Length == 0)
                continue;

            if (currentRole == turn.Role)
            {
                _ = buffer.Append("\n\n").Append(turn.Text);
                continue;
            }

            if (currentRole is PromptRole previous && buffer.Length > 0)
            {
                merged.Add(new ChatTurn(RoleName(previous), buffer.ToString()));
                _ = buffer.Clear();
            }

            currentRole = turn.Role;
            _ = buffer.Append(turn.Text);
        }

        if (currentRole is PromptRole last && buffer.Length > 0)
            merged.Add(new ChatTurn(RoleName(last), buffer.ToString()));

        return merged;
    }

    private static string RoleName(PromptRole role)
        => role switch
        {
            PromptRole.User => "user",
            PromptRole.Model => "assistant",
            _ => "system"
        };

    /// <summary>Returns <see cref="BuiltPrompt.Text"/> for text-completion prompts, or a role-headed transcript of coalesced chat messages.</summary>
    public static string FormatTranscript(BuiltPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        if (prompt.Text.Length > 0)
            return prompt.Text;

        IReadOnlyList<ChatTurn> turns = Coalesce(prompt.Turns);

        if (turns.Count == 0)
            return string.Empty;

        StringBuilder builder = new();

        for (var i = 0; i < turns.Count; i++)
        {
            if (i > 0)
                _ = builder.Append("\n\n");

            _ = builder.Append('[').Append(turns[i].Role).Append("]\n").Append(turns[i].Content);
        }

        return builder.ToString();
    }
}
