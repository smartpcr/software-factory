// -----------------------------------------------------------------------
// <copyright file="WorkstreamGate.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Which stages a workstream must wait for before the scheduler may start it.
/// Shared by the claim sweep and the story view so the view says exactly what
/// the scheduler waits for.
/// <para>
/// A stage that depends on "X — E2E" also waits for X itself, because the E2E
/// stage tests what X builds and an E2E that ran ahead of X must not let the
/// next stages start on code that is not on the base branch yet
/// (harness:DSH-M5 Stage 3.4). That extra wait applies only to a stage that has
/// not started: one already under way keeps going when X is reopened, rather
/// than being frozen mid-work (harness:DSH-M5, 2026-12-08: 14 stages with 1-6
/// iterations each stopped behind "M5 Architecture Rules" when a plan revision
/// reopened it).
/// </para>
/// </summary>
public static class WorkstreamGate
{
    /// <summary>
    /// The dependency ids that gate <paramref name="ws"/>: its own, plus the stage
    /// behind each "— E2E" dependency when <paramref name="started"/> is false.
    /// </summary>
    public static HashSet<string> EffectiveDeps(
        WorkstreamRow ws,
        IReadOnlyList<WorkstreamRow> all,
        IReadOnlyDictionary<string, HashSet<string>> depsByWs,
        bool started)
    {
        var deps = depsByWs.TryGetValue(ws.Id, out var own)
            ? new HashSet<string>(own, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        if (started)
        {
            return deps;
        }

        foreach (var depId in deps.ToList())
        {
            var depRow = all.FirstOrDefault(w => w.Id == depId);
            var anchor = depRow?.PlanAnchor?.Split('@')[0];
            if (anchor is null || !anchor.EndsWith(CrewStoryArtifactStrategy.QaE2eAnchorSuffix, StringComparison.Ordinal))
            {
                continue;
            }

            var stageAnchor = anchor[..^CrewStoryArtifactStrategy.QaE2eAnchorSuffix.Length];
            var stageRow = all.FirstOrDefault(w => w.Id != ws.Id
                && w.Status is not "cancelled" and not WorkstreamStatuses.Historic
                && string.Equals(w.PlanAnchor?.Split('@')[0], stageAnchor, StringComparison.Ordinal));
            if (stageRow is not null)
            {
                deps.Add(stageRow.Id);
            }
        }

        return deps;
    }

    /// <summary>The gating stages that have not finished: complete, historic and cancelled ones count as done.</summary>
    public static List<WorkstreamRow> Blocking(IEnumerable<string> depIds, IReadOnlyList<WorkstreamRow> all) =>
        depIds
            .Select(id => all.FirstOrDefault(w => w.Id == id))
            .Where(w => w is not null && w.Status is not "complete" and not WorkstreamStatuses.Historic and not "cancelled")
            .Select(w => w!)
            .ToList();

    /// <summary>Workstreams that have started: a scored iteration, or an implementation run that began.</summary>
    public static async Task<HashSet<string>> StartedIdsAsync(ProductDbContext db, IReadOnlyCollection<string> wsIds, CancellationToken ct)
    {
        var scored = await db.Deliverables.AsNoTracking()
            .Where(d => wsIds.Contains(d.WorkItemId))
            .Select(d => d.WorkItemId)
            .Distinct()
            .ToListAsync(ct);
        var runs = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => wsIds.Contains(e.WorkItemId) && e.Kind == ImplSpawnGuard.SpawnStartedKind)
            .Select(e => e.WorkItemId)
            .Distinct()
            .ToListAsync(ct);
        return scored.Concat(runs).ToHashSet(StringComparer.Ordinal);
    }
}