// -----------------------------------------------------------------------
// <copyright file="PlanRevisionBackoff.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.Linq;
using Forge.Api.Persistence;

/// <summary>
/// Spaces out a plan revision whose generator keeps failing before it can work.
///
/// <para>A non-transient generator failure (the model refused, the prompt over the
/// runtime's budget) stops the revision's loop at once with <c>stalled</c>, but the
/// orchestrator drives the revision again on its next tick while the plan gap stays
/// open. Each retry then failed the same way about 20 s later and used up one
/// iteration of the cap: harness:IMPLEMENT-E2E-USING-'s implementation plan went
/// from iteration 31 to its cap of 135 in 105 failed calls between 9:05 and 10:32
/// on 2026-12-10, during a Copilot outage, and then sat stalled at the cap.</para>
///
/// <para>The hold is read from the doc's own deliverables, so it survives a restart
/// and ends by itself once a run records anything but a failure: after
/// <c>n</c> such failures in a row the next run waits <c>2^(n-1)</c> minutes from
/// the last one, up to <see cref="MaxDelay"/>.</para>
/// </summary>
public static class PlanRevisionBackoff
{
    /// <summary>The wait after the first failure.</summary>
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);

    /// <summary>The longest wait between two runs.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The failures that ended the doc's latest runs, in a row, and when the next run
    /// may start. <c>RetryAt</c> is null when the latest run did not end that way.
    /// </summary>
    public static (int Failures, DateTimeOffset? RetryAt, string? LastReason) Compute(IEnumerable<DeliverableRow> deliverables)
    {
        var failures = 0;
        DeliverableRow? latest = null;
        foreach (var row in deliverables.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Iter))
        {
            if (!IsGeneratorStall(row))
            {
                break;
            }

            latest ??= row;
            failures++;
        }

        if (latest is null)
        {
            return (0, null, null);
        }

        return (failures, latest.CreatedAt + DelayAfter(failures), latest.FailureReason);
    }

    /// <summary>The wait after <paramref name="failures"/> failures in a row.</summary>
    public static TimeSpan DelayAfter(int failures)
    {
        if (failures <= 0)
        {
            return TimeSpan.Zero;
        }

        // 2^5 minutes already passes the cap; stop doubling there.
        var minutes = FirstDelay.TotalMinutes * Math.Pow(2, Math.Min(failures - 1, 6));
        return TimeSpan.FromMinutes(Math.Min(minutes, MaxDelay.TotalMinutes));
    }

    /// <summary>
    /// The operator-facing note for a held revision. It names the retry time, not a
    /// countdown, so it stays the same on every tick of the hold.
    /// </summary>
    public static string HoldNote(int failures, DateTimeOffset retryAt, string? lastReason)
    {
        var reason = string.IsNullOrWhiteSpace(lastReason) ? "no reason recorded" : lastReason.Trim();
        if (reason.Length > 300)
        {
            reason = reason[..300].TrimEnd() + "...";
        }

        return $"{PlanGaps.SpawnNotePrefix}: revising implementation-plan.md failed {failures} time(s) in a row before "
            + $"the agent could work ({reason}). Forge waits before the next attempt so a provider outage does not "
            + $"use up the doc's iterations; next attempt at {retryAt.ToLocalTime():h:mm tt}.";
    }

    private static bool IsGeneratorStall(DeliverableRow row) =>
        !string.IsNullOrEmpty(row.FailureKind)
        && string.Equals(row.Verdict, "stalled", StringComparison.OrdinalIgnoreCase);
}