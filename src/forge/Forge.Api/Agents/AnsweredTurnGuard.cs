// -----------------------------------------------------------------------
// <copyright file="AnsweredTurnGuard.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Agents;

using System;
using System.Collections.Generic;

/// <summary>
/// Decides when a Copilot turn has finished its answer but the session will
/// not go idle, because shell commands the agent started in the background
/// are still running.
/// <para>
/// The Copilot runtime reports a session idle only once no background shell is
/// left running: it keeps the session open so it can wake the agent with a
/// "shell completed" notification. A turn that ends its answer while a long
/// background job runs therefore produces no events at all, and the inactivity
/// watchdog used to read that silence as a dead transport. Observed
/// 2026-12-10 on hci:HUB-E2E stage 8.6 iteration 5: the agent answered at
/// 13:30:12 with the 6.4-6.6 patch tests still running in the background,
/// and at 13:40:37 Forge failed 51 minutes of work as "Copilot transport
/// silent", scored it 0 and skipped the evaluator.
/// </para>
/// <para>
/// The rule: the last top-level assistant message asked for no tool, its turn
/// ended, no tool call is in flight, and nothing happened for
/// <see cref="Grace"/>. A healthy runtime reports idle within a second of
/// such a turn end, so the grace only absorbs event delivery delays. Messages
/// and turns of sub-agents (a non-null parent tool call id) are ignored; the
/// sub-agent's own tool call keeps the guard blocked while it runs.
/// </para>
/// Thread-safe: the SDK event handler feeds it and the watchdog polls it.
/// </summary>
public sealed class AnsweredTurnGuard
{
    /// <summary>The grace Forge uses after an answered turn ends.</summary>
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromMinutes(1);

    private readonly object gate = new();
    private readonly HashSet<string> inFlight = new(StringComparer.Ordinal);
    private bool answered;
    private DateTimeOffset? answeredTurnEnd;

    /// <summary>Initializes a guard.</summary>
    /// <param name="grace">Quiet span after the answered turn ends before the guard trips; zero or negative disables it.</param>
    public AnsweredTurnGuard(TimeSpan grace)
    {
        this.Grace = grace;
    }

    /// <summary>Gets the quiet span after the answered turn ends before the guard trips.</summary>
    public TimeSpan Grace { get; }

    /// <summary>Records an assistant message.</summary>
    /// <param name="parentToolCallId">The sub-agent tool call that produced it, or null for the main agent.</param>
    /// <param name="requestsTools">True when the message asks for tool calls.</param>
    public void OnAssistantMessage(string? parentToolCallId, bool requestsTools)
    {
        if (!string.IsNullOrEmpty(parentToolCallId)) return;
        lock (this.gate)
        {
            this.answered = !requestsTools;
            this.answeredTurnEnd = null;
        }
    }

    /// <summary>Records a turn starting: the agent is working again.</summary>
    /// <param name="parentToolCallId">The sub-agent tool call that owns the turn, or null for the main agent.</param>
    public void OnTurnStart(string? parentToolCallId)
    {
        if (!string.IsNullOrEmpty(parentToolCallId)) return;
        lock (this.gate)
        {
            this.answered = false;
            this.answeredTurnEnd = null;
        }
    }

    /// <summary>Records a turn ending.</summary>
    /// <param name="parentToolCallId">The sub-agent tool call that owns the turn, or null for the main agent.</param>
    /// <param name="at">When the turn ended.</param>
    public void OnTurnEnd(string? parentToolCallId, DateTimeOffset at)
    {
        if (!string.IsNullOrEmpty(parentToolCallId)) return;
        lock (this.gate)
        {
            if (this.answered) this.answeredTurnEnd = at;
        }
    }

    /// <summary>Records a tool call starting.</summary>
    public void OnToolStart(string? callId)
    {
        lock (this.gate)
        {
            this.inFlight.Add(callId ?? string.Empty);
            this.answered = false;
            this.answeredTurnEnd = null;
        }
    }

    /// <summary>Records a tool call completing.</summary>
    public void OnToolComplete(string? callId)
    {
        lock (this.gate)
        {
            this.inFlight.Remove(callId ?? string.Empty);
        }
    }

    /// <summary>
    /// True when the answered turn ended at least <see cref="Grace"/> ago and
    /// nothing has happened since.
    /// </summary>
    /// <param name="now">The current time.</param>
    /// <param name="quietFor">How long the session has been quiet since the answered turn ended.</param>
    public bool ShouldEnd(DateTimeOffset now, out TimeSpan quietFor)
    {
        lock (this.gate)
        {
            quietFor = TimeSpan.Zero;
            if (this.Grace <= TimeSpan.Zero || this.answeredTurnEnd is not { } end || this.inFlight.Count > 0) return false;
            quietFor = now - end;
            return quietFor >= this.Grace;
        }
    }
}