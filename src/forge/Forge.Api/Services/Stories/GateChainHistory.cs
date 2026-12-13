// -----------------------------------------------------------------------
// <copyright file="GateChainHistory.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// How long a stage's recent gate chains took, so a stage whose gates are known
/// to be light runs them while another stage holds the machine for its lanes,
/// instead of waiting for those lanes to end.
/// <para>
/// The lane slot exists to keep CPU load off another stage's load-sensitive lane
/// tests (<see cref="MachineLaneSlot"/>). A chain of a few seconds adds no load
/// that matters, but it waited all the same: hci:HUB-E2E 8.6a1 (2026-12-11), whose
/// whole cargo chain ran in 1 to 20 seconds, waited 87 minutes in iteration 5 and
/// 130 minutes in iteration 7's post-pass gates for the harness DSH-M5 lanes.
/// </para>
/// <para>
/// Every gate chain that reaches its end (its test command ran, passed or failed,
/// or the repo has no test command) records its wall-clock time as a transcript
/// row of kind <see cref="TimedKind"/>. A chain that stopped at a build or quality
/// failure, or skipped its tests, records nothing, since it says nothing about how
/// long the tests take. A stage is light when it has at least one recorded chain
/// and the longest of its last <see cref="Samples"/> took no longer than the limit.
/// A stage with no record, or a record that does not parse, waits as before.
/// </para>
/// </summary>
public static class GateChainHistory
{
    /// <summary>The transcript kind of a finished gate chain's timing.</summary>
    public const string TimedKind = "task.gate.chain-timed";

    /// <summary>The transcript kind emitted when a light chain runs beside another stage's lanes.</summary>
    public const string LanesWaitSkippedKind = "task.gate.lanes-wait-skipped";

    /// <summary>How many recent chains are compared with the limit.</summary>
    public const int Samples = 3;

    /// <summary>The default limit, in seconds (<c>Forge:LaneSlot:LightGateChainSeconds</c>).</summary>
    public const double DefaultLightSeconds = 60;

    /// <summary>
    /// The longest of <paramref name="workItemId"/>'s last <see cref="Samples"/>
    /// recorded gate chains, or null when it has none or one does not parse.
    /// </summary>
    /// <param name="db">The product database.</param>
    /// <param name="workItemId">The stage whose gates are about to run.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The longest recent chain and how many chains it was taken over.</returns>
    public static async Task<(TimeSpan Longest, int Count)?> LongestRecentAsync(
        ProductDbContext db, string workItemId, CancellationToken ct)
    {
        var payloads = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == workItemId && e.Kind == TimedKind)
            .OrderByDescending(e => e.Id)
            .Take(Samples)
            .Select(e => e.PayloadJson)
            .ToListAsync(ct);
        if (payloads.Count == 0)
        {
            return null;
        }

        var longest = TimeSpan.Zero;
        foreach (var json in payloads)
        {
            if (ReadSeconds(json) is not { } seconds)
            {
                return null;
            }

            longest = TimeSpan.FromSeconds(Math.Max(longest.TotalSeconds, seconds));
        }

        return (longest, payloads.Count);
    }

    /// <summary>
    /// True when <paramref name="longestRecent"/> is known and within
    /// <paramref name="limit"/>; a zero limit turns the exemption off.
    /// </summary>
    /// <param name="longestRecent">The longest recent chain, from <see cref="LongestRecentAsync"/>.</param>
    /// <param name="limit">The longest chain that still counts as light.</param>
    /// <returns>Whether the stage's gates may run beside another stage's lanes.</returns>
    public static bool IsLight(TimeSpan? longestRecent, TimeSpan limit) =>
        limit > TimeSpan.Zero && longestRecent is { } longest && longest <= limit;

    private static double? ReadSeconds(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("durationSec", out var d)
                && d.ValueKind == JsonValueKind.Number
                && d.TryGetDouble(out var seconds)
                && seconds >= 0
                ? seconds
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}