// -----------------------------------------------------------------------
// <copyright file="TranscriptTimeline.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Picks the transcript events that a timeline needs. A model answer streams
/// as hundreds of <c>task.reasoning</c> and <c>task.token</c> fragments, which
/// are about nine in ten of a workstream's events, so a page of the newest
/// events covers only the last minutes of a long turn and the trajectory's
/// swimlanes showed the rest of the turn as empty. Only a run's first and last
/// fragment carry its timing (when the model started reasoning, when the reply
/// began, when it ended), so the timeline keeps those two and every other event.
/// </summary>
public static class TranscriptTimeline
{
    private const int IdChunk = 500;

    /// <summary>
    /// Reads the work item's timeline after event <paramref name="afterId"/>: the
    /// kept events in id order, and how many events there were before thinning.
    /// </summary>
    public static async Task<(List<TaskTranscriptEventRow> Rows, int TotalCount)> LoadAsync(
        ProductDbContext db,
        string workItemId,
        long afterId,
        CancellationToken ct)
    {
        var heads = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == workItemId && e.Id > afterId)
            .OrderBy(e => e.Id)
            .Select(e => new { e.Id, e.Kind, e.AgentId })
            .ToListAsync(ct);
        var keep = KeepIds(heads.Select(h => (h.Id, h.Kind, h.AgentId)).ToList());
        var rows = new List<TaskTranscriptEventRow>(keep.Count);
        for (var i = 0; i < keep.Count; i += IdChunk)
        {
            // A List, not an array: on .NET 10 array.Contains binds to the span
            // overload, which EF Core cannot translate.
            var ids = keep.GetRange(i, Math.Min(IdChunk, keep.Count - i));
            rows.AddRange(await db.TaskTranscriptEvents.AsNoTracking()
                .Where(e => e.WorkItemId == workItemId && ids.Contains(e.Id))
                .ToListAsync(ct));
        }

        rows.Sort((a, b) => a.Id.CompareTo(b.Id));
        return (rows, heads.Count);
    }

    /// <summary>
    /// The streamed model output kinds, thinned to the edges of each run. The
    /// story crew writes them as <c>story.agent-*</c>, the impl loop as <c>task.*</c>.
    /// </summary>
    public static bool IsFragment(string kind) =>
        kind is "task.reasoning" or "task.token" or "story.agent-reasoning" or "story.agent-token";

    /// <summary>
    /// Returns the ids to keep, in the given order: every event that is not a
    /// fragment, and each fragment that starts or ends a run of the same kind
    /// from the same agent. Runs are taken per agent so two agents streaming at
    /// once (parallel reviewers) do not cut each other's runs short.
    /// </summary>
    /// <param name="rows">The work item's events in id order.</param>
    public static List<long> KeepIds(IReadOnlyList<(long Id, string Kind, string? AgentId)> rows)
    {
        var keep = new bool[rows.Count];
        var lastByAgent = new Dictionary<string, int>();
        for (var i = 0; i < rows.Count; i++)
        {
            var (_, kind, agent) = rows[i];
            var key = agent ?? string.Empty;
            if (!IsFragment(kind))
            {
                keep[i] = true;
            }
            else if (!lastByAgent.TryGetValue(key, out var prev) || rows[prev].Kind != kind)
            {
                keep[i] = true;
            }

            // The agent's previous event ends its run when this one differs in kind.
            if (lastByAgent.TryGetValue(key, out var before) && IsFragment(rows[before].Kind) && rows[before].Kind != kind)
            {
                keep[before] = true;
            }

            lastByAgent[key] = i;
        }

        // Each agent's last event ends whatever run it was in.
        foreach (var last in lastByAgent.Values)
        {
            keep[last] = true;
        }

        var ids = new List<long>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (keep[i])
            {
                ids.Add(rows[i].Id);
            }
        }

        return ids;
    }
}