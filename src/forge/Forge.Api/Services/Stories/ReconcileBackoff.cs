// -----------------------------------------------------------------------
// <copyright file="ReconcileBackoff.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Concurrent;

/// <summary>
/// How often the scheduler re-reads a spawn's plan. A reconcile fetches the
/// plan branch and reads the plan through git, behind the repository-wide git
/// lock that every worktree of the repo shares; run for every spawn on every
/// 15-second tick, the reconciles of finished stories queued ahead of real
/// work. harness:DSH-M5 implementation-plan.md (2026-12-07) waited 6 min 40 s
/// to commit iteration 1 behind DSH-M2, DSH-M3 and other stories' reconciles.
/// <para>
/// A reconcile that changes nothing (or finds no plan, or times out) doubles
/// that spawn's wait, from <see cref="First"/> up to <see cref="Max"/>; one that
/// changes anything resets it, so a spawn whose plan is moving reconciles every
/// tick. The plan-doc loop's own per-iteration reconcile does not go through
/// this, so a doc being written still reconciles at once.
/// </para>
/// </summary>
public sealed class ReconcileBackoff
{
    /// <summary>The wait after the first reconcile that changed nothing.</summary>
    public static readonly TimeSpan First = TimeSpan.FromMinutes(1);

    /// <summary>The longest wait between reconciles of an unchanged plan.</summary>
    public static readonly TimeSpan Max = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, (DateTimeOffset NextAt, TimeSpan Step)> state = new(StringComparer.Ordinal);

    /// <summary>True when the spawn's plan should be reconciled now.</summary>
    /// <param name="spawnId">The spawn.</param>
    /// <param name="now">The current time.</param>
    public bool IsDue(string spawnId, DateTimeOffset now) =>
        !this.state.TryGetValue(spawnId, out var s) || now >= s.NextAt;

    /// <summary>Records a reconcile's outcome and schedules the next one.</summary>
    /// <param name="spawnId">The spawn.</param>
    /// <param name="report">What the reconcile did; null when it found no plan or did not finish.</param>
    /// <param name="now">The current time.</param>
    public void Record(string spawnId, PlanReconciler.ReconciliationReport? report, DateTimeOffset now)
    {
        if (Changed(report))
        {
            this.state.TryRemove(spawnId, out _);
            return;
        }

        var step = this.state.TryGetValue(spawnId, out var s)
            ? TimeSpan.FromTicks(Math.Min(s.Step.Ticks * 2, Max.Ticks))
            : First;
        this.state[spawnId] = (now + step, step);
    }

    /// <summary>True when a reconcile changed any workstream or wrote the artifact.</summary>
    /// <param name="r">The reconcile's report.</param>
    public static bool Changed(PlanReconciler.ReconciliationReport? r) =>
        r is not null
        && (r.Added + r.Updated + r.DroppedNotStarted + r.CancelledInFlight + r.MarkedHistoric + r.SplitForDelta > 0
            || r.ArtifactWritten);
}