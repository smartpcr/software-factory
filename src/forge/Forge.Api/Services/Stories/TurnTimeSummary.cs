// -----------------------------------------------------------------------
// <copyright file="TurnTimeSummary.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.Linq;
using Forge.Api.Agents;

/// <summary>
/// Where one agent turn spent its time: how long it ran, how much of that was
/// inside tool calls (shell commands, builds, test runs, file reads) and how
/// much was the model itself, plus the longest calls. Forge emits it once per
/// generator turn as <c>task.turn-summary</c>, a kind the transcript never
/// evicts, so the trajectory can say what a long turn did even after its
/// tool-call and token events were evicted (harness:DSH-M4 stage 8.7,
/// 2026-12-05: 30-minute iterations drew as empty gaps; half of each was shell
/// commands such as `go test` and browser runs, the rest the model).
/// </summary>
/// <remarks>
/// Tool events carry no call id, so a result closes the oldest open call, as
/// the trajectory pairs them. Time inside tool calls is the union of the calls'
/// intervals, so calls that overlap are not counted twice.
/// </remarks>
public sealed class TurnTimeSummary
{
    /// <summary>The longest calls a summary keeps.</summary>
    public const int LongestKept = 3;

    /// <summary>The characters of a call's input a summary keeps.</summary>
    public const int InputChars = 160;

    private readonly Queue<(DateTimeOffset At, string Tool, string Input)> open = new();
    private readonly List<(DateTimeOffset From, DateTimeOffset To, string Tool, string Input)> calls = new();
    private DateTimeOffset? first;
    private DateTimeOffset? last;

    /// <summary>Records one event of the turn, in the order it arrived.</summary>
    /// <param name="evt">The runner's event.</param>
    public void Add(AgentEvent evt)
    {
        this.first ??= evt.At;
        if (this.last is null || evt.At > this.last) this.last = evt.At;
        switch (evt.Kind)
        {
            case AgentEventKind.ToolCall:
                this.open.Enqueue((evt.At, evt.ToolName ?? "tool", Clip(evt.ToolPayload)));
                break;
            case AgentEventKind.ToolResult when this.open.Count > 0:
                var (at, tool, input) = this.open.Dequeue();
                this.calls.Add((at, evt.At < at ? at : evt.At, tool, input));
                break;
        }
    }

    /// <summary>
    /// The summary of the turn so far; a call still open (the turn ended inside
    /// it) runs to the turn's last event.
    /// </summary>
    /// <returns>The time split and the longest calls.</returns>
    public TurnTimeBreakdown Build()
    {
        var end = this.last ?? DateTimeOffset.MinValue;
        var all = this.calls
            .Concat(this.open.Select(c => (From: c.At, To: end < c.At ? c.At : end, c.Tool, c.Input)))
            .ToList();
        var durationMs = this.first is null ? 0L : (long)(end - this.first.Value).TotalMilliseconds;
        var toolMs = UnionMs(all.Select(c => (c.From, c.To)));
        var longest = all
            .OrderByDescending(c => c.To - c.From)
            .Take(LongestKept)
            .Select(c => new TurnLongCall(c.Tool, (long)(c.To - c.From).TotalMilliseconds, c.Input))
            .ToList();
        return new TurnTimeBreakdown(durationMs, all.Count, toolMs, Math.Max(durationMs - toolMs, 0L), longest);
    }

    private static long UnionMs(IEnumerable<(DateTimeOffset From, DateTimeOffset To)> intervals)
    {
        long total = 0;
        DateTimeOffset? curFrom = null, curTo = null;
        foreach (var (from, to) in intervals.OrderBy(i => i.From))
        {
            if (curTo is null || from > curTo)
            {
                if (curFrom is not null) total += (long)(curTo!.Value - curFrom.Value).TotalMilliseconds;
                (curFrom, curTo) = (from, to);
            }
            else if (to > curTo)
            {
                curTo = to;
            }
        }

        if (curFrom is not null) total += (long)(curTo!.Value - curFrom.Value).TotalMilliseconds;
        return total;
    }

    private static string Clip(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var one = s.Replace('\r', ' ').Replace('\n', ' ');
        return one.Length <= InputChars ? one : one[..InputChars] + "…";
    }
}

/// <summary>Where one turn spent its time (<see cref="TurnTimeSummary"/>).</summary>
/// <param name="DurationMs">First event to last.</param>
/// <param name="ToolCalls">Calls made.</param>
/// <param name="ToolMs">Time inside at least one call.</param>
/// <param name="ModelMs">The rest: the model reading, reasoning and writing.</param>
/// <param name="Longest">The longest calls, longest first.</param>
public sealed record TurnTimeBreakdown(long DurationMs, int ToolCalls, long ToolMs, long ModelMs, IReadOnlyList<TurnLongCall> Longest);

/// <summary>One long tool call of a turn.</summary>
/// <param name="Tool">The tool's name.</param>
/// <param name="Ms">How long it ran.</param>
/// <param name="Input">The start of its input (the command, the path).</param>
public sealed record TurnLongCall(string Tool, long Ms, string Input);