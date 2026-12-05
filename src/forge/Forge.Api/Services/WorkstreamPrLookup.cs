// -----------------------------------------------------------------------
// <copyright file="WorkstreamPrLookup.cs" company="Microsoft Corp.">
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
using Forge.Api.Services.Stories;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// The pull requests a workstream already has, read from the PR table. Two
/// drivers deliver a workstream: the crew queue worker records the PR it
/// opens as a PR row (work item id and branch), while the story orchestrator
/// also tracks it in <see cref="WorkstreamRow.PrsJson"/>. A check that reads
/// only one of them can decide no PR exists and re-run a pass that already
/// shipped (harness:DSH-M4 stage 7.4-e2e, 2026-12-04: the queue worker opened
/// PR #505 at score 96, the orchestrator saw an empty PrsJson, demoted the
/// pass and ran three more iterations after the merge).
/// </summary>
internal static class WorkstreamPrLookup
{
    /// <summary>
    /// True for a PR that stands for delivered work: merged, or still open.
    /// A PR an operator Restart closed is marked abandoned and inactive, and
    /// does not count.
    /// </summary>
    internal static bool IsLiveOrMerged(PrRow pr)
    {
        if (string.Equals(pr.Col, "merged", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(pr.Col, "abandoned", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pr.Col, "closed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return pr.IsActive;
    }

    /// <summary>
    /// The ids of each workstream's merged or open PRs, matched on the PR's
    /// workstream column, its work item id or its branch. A PR row opened by
    /// the queue worker carries no workstream column, and the PR sync can clear
    /// it, so the work item id and the branch are needed too.
    /// </summary>
    internal static async Task<Dictionary<string, List<string>>> ByWorkstreamAsync(
        ProductDbContext db, IReadOnlyCollection<WorkstreamRow> workstreams, CancellationToken ct)
    {
        var ids = workstreams.Select(w => w.Id).ToList();
        var branches = workstreams
            .Where(w => !string.IsNullOrEmpty(w.Branch))
            .Select(w => w.Branch)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var rows = await db.Prs.AsNoTracking()
            .Where(p => ids.Contains(p.Workstream)
                || (p.WorkItemId != null && ids.Contains(p.WorkItemId))
                || branches.Contains(p.Branch))
            .ToListAsync(ct);

        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var w in workstreams)
        {
            var prIds = rows
                .Where(p => string.Equals(p.Workstream, w.Id, StringComparison.Ordinal)
                    || string.Equals(p.WorkItemId, w.Id, StringComparison.Ordinal)
                    || (!string.IsNullOrEmpty(w.Branch) && string.Equals(p.Branch, w.Branch, StringComparison.Ordinal)))
                .Where(IsLiveOrMerged)
                .Select(p => p.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (prIds.Count > 0)
            {
                result[w.Id] = prIds;
            }
        }

        return result;
    }

    /// <summary>
    /// Why the work of <paramref name="workItemId"/> is already finished
    /// elsewhere, or null when it is not: its workstream is complete or
    /// cancelled, or a PR from its branch has merged. Null for a work item
    /// that is not a workstream.
    /// </summary>
    internal static async Task<string?> FinishedElsewhereAsync(
        ProductDbContext db, string? workItemId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(workItemId))
        {
            return null;
        }

        var ws = await db.Workstreams.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workItemId, ct);
        if (ws is null)
        {
            return null;
        }

        if (ws.Status is "complete" or "cancelled" or WorkstreamStatuses.Historic)
        {
            return $"workstream {ws.Id} is {ws.Status}";
        }

        if (string.IsNullOrEmpty(ws.Branch))
        {
            return null;
        }

        var merged = await db.Prs.AsNoTracking()
            .Where(p => p.Branch == ws.Branch && (p.Col == "merged" || p.Col == "Merged"))
            .Select(p => p.Id)
            .FirstOrDefaultAsync(ct);
        return merged is null ? null : $"{merged} from {ws.Branch} has merged";
    }
}