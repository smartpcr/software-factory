// -----------------------------------------------------------------------
// <copyright file="PlanDocRunHistory.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Whether a plan doc already started a run in its current spawn: an agent
/// run or an iteration recorded after the spawn was created.
/// <para>
/// The plan-doc path used to decide "first drive" from deliverables alone. A
/// run interrupted before its first verdict (a Forge.Api restart mid-evaluator)
/// has none, so the next drive treated it as a new spawn: it force-reset the
/// doc branch to base, re-created the worktree and purged the doc's transcript
/// and work. harness:DSH-M5 tech-spec.md (2026-12-07): a restart at 21:55Z
/// threw away a 17-minute first iteration and its 3,167 transcript rows.
/// With run history, the next drive resumes on the existing branch and
/// worktree instead. An operator Restart wipes the transcript first, so it
/// still starts from scratch.
/// </para>
/// </summary>
public static class PlanDocRunHistory
{
    private static readonly string[] RunStartKinds =
    {
        "task.started", "story.agent-started", "task.iteration.started",
    };

    /// <summary>
    /// True when any doc whose work item id starts with
    /// <paramref name="workItemIdPrefix"/> recorded a run start at or after
    /// <paramref name="since"/> (the spawn's creation, so history a deleted
    /// earlier spawn left behind does not count).
    /// </summary>
    /// <param name="db">The product database.</param>
    /// <param name="workItemIdPrefix">A doc's work item id, or the spawn's <c>plan-doc:{spawnId}:</c> prefix.</param>
    /// <param name="since">The spawn's creation time.</param>
    /// <param name="ct">Cancels the query.</param>
    public static async Task<bool> HasRunSinceAsync(
        ProductDbContext db, string workItemIdPrefix, DateTimeOffset since, CancellationToken ct)
    {
        // SQLite cannot compare DateTimeOffset in SQL; the run-start rows are
        // few, so filter their times here.
        var starts = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId.StartsWith(workItemIdPrefix) && RunStartKinds.Contains(e.Kind))
            .Select(e => e.At)
            .ToListAsync(ct);
        return starts.Any(at => at >= since);
    }
}