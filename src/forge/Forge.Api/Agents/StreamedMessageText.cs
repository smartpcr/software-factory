// -----------------------------------------------------------------------
// <copyright file="StreamedMessageText.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Agents;

using System.Text;

/// <summary>
/// Decides which assistant text is new when the Copilot SDK streams a message.
/// With streaming on, the SDK sends a message as delta chunks and then sends the
/// whole message again as one final event. Keeping both stored every message twice,
/// so generator summaries read "Next I'll check X.Next I'll check X." (observed
/// 2026-12-04 on harness:DSH-M4 stage 7.4-e2e). A message that arrives with no
/// deltas (streaming off) is kept whole.
/// </summary>
internal sealed class StreamedMessageText
{
    private readonly StringBuilder streamed = new();

    /// <summary>Records a streamed chunk; the chunk itself is always new text.</summary>
    /// <param name="chunk">The delta content.</param>
    /// <returns>The chunk, to append and emit.</returns>
    public string Delta(string chunk)
    {
        this.streamed.Append(chunk);
        return chunk;
    }

    /// <summary>
    /// Returns the part of a final message that its deltas did not already deliver,
    /// and starts tracking the next message.
    /// </summary>
    /// <param name="content">The final message content.</param>
    /// <returns>The text still to append and emit; empty when the deltas covered it.</returns>
    public string Message(string content)
    {
        var sent = this.streamed.ToString();
        this.streamed.Clear();
        if (sent.Length == 0)
        {
            return content;
        }

        if (content.StartsWith(sent, StringComparison.Ordinal))
        {
            return content[sent.Length..];
        }

        // The deltas and the final text differ only in surrounding whitespace:
        // the message was already delivered.
        if (string.Equals(content.Trim(), sent.Trim(), StringComparison.Ordinal))
        {
            return string.Empty;
        }

        // The final text does not match what was streamed. Keep it, so nothing is
        // lost, at the cost of showing both versions.
        return content;
    }
}