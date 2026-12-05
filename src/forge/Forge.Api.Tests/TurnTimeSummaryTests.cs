// -----------------------------------------------------------------------
// <copyright file="TurnTimeSummaryTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using Forge.Api.Agents;
using Forge.Api.Realtime;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// A generator turn's time split (<see cref="TurnTimeSummary"/>), emitted as
/// the never-evicted <c>task.turn-summary</c> so the trajectory can say what a
/// long turn did after its tool calls and tokens were evicted.
/// </summary>
public sealed class TurnTimeSummaryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 4, 0, 0, TimeSpan.Zero);

    private static AgentEvent At(AgentEventKind kind, double minutes, string? tool = null, string? payload = null) =>
        new(kind, T0.AddMinutes(minutes), ToolName: tool, ToolPayload: payload);

    [Fact]
    public void Splits_A_Turn_Into_Tool_Time_And_Model_Time_And_Keeps_The_Longest_Calls()
    {
        var s = new TurnTimeSummary();
        s.Add(At(AgentEventKind.Started, 0));
        s.Add(At(AgentEventKind.ToolCall, 1, "view", "{\"path\":\"a.go\"}"));
        s.Add(At(AgentEventKind.ToolResult, 1.5));
        s.Add(At(AgentEventKind.Token, 2));
        s.Add(At(AgentEventKind.ToolCall, 3, "powershell", "{\"command\":\"go test ./internal/boot/...\"}"));
        s.Add(At(AgentEventKind.ToolResult, 6));
        s.Add(At(AgentEventKind.ToolCall, 7, "powershell", "{\"command\":\"go build ./...\"}"));
        s.Add(At(AgentEventKind.ToolResult, 8));
        s.Add(At(AgentEventKind.Finished, 10));

        var b = s.Build();

        Assert.Equal(10 * 60_000, b.DurationMs);
        Assert.Equal(3, b.ToolCalls);
        Assert.Equal((long)(4.5 * 60_000), b.ToolMs);
        Assert.Equal((long)(5.5 * 60_000), b.ModelMs);
        Assert.Equal(new[] { 180_000L, 60_000L, 30_000L }, b.Longest.Select(c => c.Ms));
        Assert.Equal("powershell", b.Longest[0].Tool);
        Assert.Contains("go test ./internal/boot/...", b.Longest[0].Input);
    }

    [Fact]
    public void Overlapping_Calls_Count_Once_And_A_Call_Cut_Off_By_The_End_Runs_To_It()
    {
        var s = new TurnTimeSummary();
        s.Add(At(AgentEventKind.ToolCall, 0, "a"));
        s.Add(At(AgentEventKind.ToolCall, 1, "b"));
        s.Add(At(AgentEventKind.ToolResult, 4));
        s.Add(At(AgentEventKind.ToolResult, 5));
        s.Add(At(AgentEventKind.ToolCall, 8, "c"));
        s.Add(At(AgentEventKind.Failed, 10));

        var b = s.Build();

        Assert.Equal(3, b.ToolCalls);
        Assert.Equal(7 * 60_000, b.ToolMs);
        Assert.Equal(3 * 60_000, b.ModelMs);
    }

    [Fact]
    public void A_Long_Input_Is_Clipped_And_An_Empty_Turn_Is_Zero()
    {
        var s = new TurnTimeSummary();
        s.Add(At(AgentEventKind.ToolCall, 0, "powershell", new string('x', 500)));
        s.Add(At(AgentEventKind.ToolResult, 1));
        Assert.Equal(TurnTimeSummary.InputChars + 1, s.Build().Longest[0].Input.Length);

        var empty = new TurnTimeSummary().Build();
        Assert.Equal(0, empty.DurationMs);
        Assert.Equal(0, empty.ToolCalls);
        Assert.Empty(empty.Longest);
    }

    [Fact]
    public void Run_Boundaries_And_The_Turn_Summary_Are_Never_Evicted()
    {
        Assert.Contains("task.started", TaskChannel.NeverEvictKinds);
        Assert.Contains("task.finished", TaskChannel.NeverEvictKinds);
        Assert.Contains("task.turn-summary", TaskChannel.NeverEvictKinds);
    }
}