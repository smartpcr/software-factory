// -----------------------------------------------------------------------
// <copyright file="AnsweredTurnGuardTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using Forge.Api.Agents;
using Xunit;

/// <summary>
/// <see cref="AnsweredTurnGuard"/> ends a Copilot turn that finished its answer
/// while background shells keep the session from going idle. The first case
/// replays hci:HUB-E2E stage 8.6 iteration 5 (2026-12-10), which the inactivity
/// watchdog failed as a dead transport; the rest are shapes the guard must
/// leave alone.
/// </summary>
public sealed class AnsweredTurnGuardTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 21, 30, 0, TimeSpan.Zero);
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    [Fact]
    public void Trips_WhenTheAnsweredTurnEndsButTheSessionStaysBusy()
    {
        var guard = new AnsweredTurnGuard(Grace);
        guard.OnTurnStart(null);
        guard.OnAssistantMessage(null, requestsTools: true);
        guard.OnToolStart("edit-plan");
        guard.OnToolComplete("edit-plan");
        guard.OnTurnEnd(null, At(8));
        guard.OnTurnStart(null);
        guard.OnAssistantMessage(null, requestsTools: false);
        guard.OnTurnEnd(null, At(12));

        Assert.False(guard.ShouldEnd(At(60), out _));
        Assert.True(guard.ShouldEnd(At(72), out var quiet));
        Assert.Equal(TimeSpan.FromSeconds(60), quiet);
    }

    [Fact]
    public void DoesNotTrip_BeforeTheAnsweredTurnEnds()
    {
        var guard = new AnsweredTurnGuard(Grace);
        guard.OnTurnStart(null);
        guard.OnAssistantMessage(null, requestsTools: false);

        Assert.False(guard.ShouldEnd(At(600), out _));
    }

    [Fact]
    public void DoesNotTrip_WhenTheLastMessageAskedForTools()
    {
        // A turn that ends with tool requests is followed by the next turn;
        // the inactivity and per-tool watchdogs own any silence there.
        var guard = new AnsweredTurnGuard(Grace);
        guard.OnTurnStart(null);
        guard.OnAssistantMessage(null, requestsTools: true);
        guard.OnTurnEnd(null, At(5));

        Assert.False(guard.ShouldEnd(At(600), out _));
    }

    [Fact]
    public void Resets_WhenABackgroundNotificationWakesTheAgent()
    {
        // A shell finishing wakes the agent with a new turn: the clock starts
        // again from that turn's own answered end.
        var guard = new AnsweredTurnGuard(Grace);
        guard.OnAssistantMessage(null, requestsTools: false);
        guard.OnTurnEnd(null, At(0));
        guard.OnTurnStart(null);

        Assert.False(guard.ShouldEnd(At(120), out _));

        guard.OnAssistantMessage(null, requestsTools: true);
        guard.OnToolStart("read-shell");
        guard.OnToolComplete("read-shell");
        guard.OnTurnEnd(null, At(125));
        guard.OnTurnStart(null);
        guard.OnAssistantMessage(null, requestsTools: false);
        guard.OnTurnEnd(null, At(130));

        Assert.False(guard.ShouldEnd(At(180), out _));
        Assert.True(guard.ShouldEnd(At(190), out _));
    }

    [Fact]
    public void IgnoresSubAgentMessagesAndTurns()
    {
        // A sub-agent answering inside a task tool call is not the main
        // agent's answer, and its tool call keeps the guard blocked.
        var guard = new AnsweredTurnGuard(Grace);
        guard.OnAssistantMessage(null, requestsTools: true);
        guard.OnToolStart("task-1");
        guard.OnTurnStart("task-1");
        guard.OnAssistantMessage("task-1", requestsTools: false);
        guard.OnTurnEnd("task-1", At(10));
        guard.OnTurnEnd(null, At(10));

        Assert.False(guard.ShouldEnd(At(600), out _));
    }

    [Fact]
    public void DoesNotTrip_WhileAToolCallIsInFlight()
    {
        var guard = new AnsweredTurnGuard(Grace);
        guard.OnAssistantMessage(null, requestsTools: false);
        guard.OnTurnEnd(null, At(0));
        guard.OnToolStart("late");

        Assert.False(guard.ShouldEnd(At(600), out _));
    }

    [Fact]
    public void ZeroGrace_DisablesTheGuard()
    {
        var guard = new AnsweredTurnGuard(TimeSpan.Zero);
        guard.OnAssistantMessage(null, requestsTools: false);
        guard.OnTurnEnd(null, At(0));

        Assert.False(guard.ShouldEnd(At(600), out _));
    }

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);
}