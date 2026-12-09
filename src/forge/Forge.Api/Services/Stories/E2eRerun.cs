// -----------------------------------------------------------------------
// <copyright file="E2eRerun.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Runs a finished E2E stage again, after its implementation. harness:DSH-M5 stage
/// 1.3-e2e (PR #627, 2026-12-08) and two others merged with their scenarios red: they
/// ran before their implementation stages, and the evaluator deferred the missing
/// implementation. A merged workstream cannot be restarted, so the re-run is an amend
/// of it (<see cref="WorkstreamRow.AmendsWorkstreamId"/>), a new qa-e2e workstream on
/// its own branch:
/// <list type="bullet">
///   <item>It inherits the stage's dependencies, so it waits for the implementation
///   stage, and every stage that waits for the original also waits for it
///   (<see cref="PlanReconciler.LinkAmendments"/>).</item>
///   <item>It runs the scenarios already on the base branch, fixes the tests where they
///   are wrong, and passes only when Forge's post-pass gate runs them green.</item>
///   <item>When it passes, the items the original deferred close; with no change
///   needed it completes without a PR.</item>
/// </list>
/// </summary>
public static class E2eRerun
{
    /// <summary>The marker in the re-run's work item brief.</summary>
    internal const string BriefMarker = "E2E RE-RUN of finished workstream";

    /// <summary>The outcome: the re-run workstream, or why there is none.</summary>
    public sealed record Result(WorkstreamRow? Rerun, bool Created, string? Problem);

    /// <summary>
    /// Adds the re-run of <paramref name="originalId"/>, or returns the one already open.
    /// Saves the changes. <paramref name="reason"/> goes into the brief.
    /// </summary>
    public static async Task<Result> AddAsync(ProductDbContext db, string originalId, string? reason, CancellationToken ct)
    {
        var original = await db.Workstreams.FirstOrDefaultAsync(w => w.Id == originalId, ct);
        if (original is null) return new Result(null, false, $"Workstream {originalId} not found.");
        if (original.Category != WorkstreamCategories.QaE2e)
            return new Result(null, false, $"Workstream {originalId} is not an E2E stage.");
        if (!string.IsNullOrEmpty(original.AmendsWorkstreamId))
            return new Result(null, false, $"Workstream {originalId} is itself an amend; re-run {original.AmendsWorkstreamId}.");
        if (original.Status != "complete")
            return new Result(null, false, $"Workstream {originalId} is {original.Status}; only a finished E2E stage is re-run (use Retry or Restart).");
        if (string.IsNullOrEmpty(original.PlanAnchor)
            || !original.PlanAnchor.EndsWith(CrewStoryArtifactStrategy.QaE2eAnchorSuffix, StringComparison.Ordinal)
            || string.IsNullOrEmpty(original.StorySpawnId))
            return new Result(null, false, $"Workstream {originalId} has no plan anchor to re-run.");

        var open = await db.Workstreams.FirstOrDefaultAsync(
            w => w.AmendsWorkstreamId == original.Id && w.Status != "cancelled" && w.Status != "complete"
                && w.Status != WorkstreamStatuses.Historic, ct);
        if (open is not null) return new Result(open, false, null);

        var spawn = await db.StorySpawns.FirstOrDefaultAsync(s => s.Id == original.StorySpawnId, ct);
        if (spawn is null) return new Result(null, false, $"Story spawn {original.StorySpawnId} not found.");

        var stageAnchor = original.PlanAnchor[..^CrewStoryArtifactStrategy.QaE2eAnchorSuffix.Length];
        var n = await db.Workstreams.CountAsync(w => w.AmendsWorkstreamId == original.Id, ct) + 1;
        string anchor, id;
        while (true)
        {
            anchor = $"{stageAnchor}{PlanRevisionService.AmendAnchorMarker}{n}{CrewStoryArtifactStrategy.QaE2eAnchorSuffix}";
            id = PlanReconciler.WorkstreamIdFor(spawn.StoryId, anchor);
            if (!await db.Workstreams.AnyAsync(w => w.Id == id, ct) && !await db.WorkItems.AnyAsync(w => w.Id == id, ct)) break;
            n++;
        }

        var now = DateTimeOffset.UtcNow;
        var name = $"{original.Name} — re-run {n}";
        var prs = Forge.Api.Endpoints.StoriesJsonHelpers.Deserialize(original.PrsJson) ?? new System.Collections.Generic.List<string>();
        var maxSort = await db.Workstreams.Select(w => (int?)w.Sort).MaxAsync(ct) ?? -1;
        var row = new WorkstreamRow
        {
            Id = id,
            Sort = maxSort + 1,
            RepoId = original.RepoId ?? spawn.RepoId,
            Name = name,
            Branch = $"ws/{StoryPaths.Safe(spawn.StoryId)}/{anchor.Replace('/', '-').Replace('@', '-')}",
            Base = string.IsNullOrEmpty(spawn.BaseBranch) ? "main" : spawn.BaseBranch,
            Epic = spawn.StoryId,
            Status = "planning",
            WorktreeJson = "[\"(not yet created)\"]",
            AgentsJson = "[]",
            PrsJson = "[]",
            CardsJson = "[]",
            Summary = $"Runs {original.Name} again once its implementation is in.",
            BarStart = 0,
            BarEnd = 5,
            Planned = true,
            StorySpawnId = spawn.Id,
            PlanAnchor = anchor,
            PlanContentHash = original.PlanContentHash,
            PlanScopeHash = original.PlanScopeHash,
            DepsJson = original.DepsJson,
            PhaseAnchor = original.PhaseAnchor,
            Category = original.Category,
            AmendsWorkstreamId = original.Id,
        };
        db.Workstreams.Add(row);

        var originalItem = await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == original.Id, ct);
        db.WorkItems.Add(new WorkItemRow
        {
            Id = id,
            ParentId = originalItem?.ParentId ?? spawn.StoryId,
            FeatureRef = originalItem?.FeatureRef ?? spawn.StoryId,
            RepoId = row.RepoId,
            Provider = "local",
            Track = originalItem?.Track ?? "dev",
            Type = originalItem?.Type ?? "task",
            State = "active",
            Title = name,
            DescriptionMd = Brief(original, prs, reason, originalItem?.DescriptionMd, now),
            Points = originalItem?.Points is > 0 ? originalItem.Points : Math.Max(1, spawn.StoryPoints),
            Priority = originalItem?.Priority ?? "med",
            CreatedAt = now,
            UpdatedAt = now,
            PlanAnchor = anchor,
            PlanContentHash = originalItem?.PlanContentHash,
        });

        PlanReconciler.LinkAmendments(db.Workstreams.Local.Where(w => w.StorySpawnId == spawn.Id));
        await db.SaveChangesAsync(ct);
        return new Result(row, true, null);
    }

    /// <summary>
    /// The re-run's brief: why it runs, what is already on the base branch, and the
    /// original stage's brief (its <c>## Test Scenarios</c> section drives the prompt).
    /// </summary>
    internal static string Brief(WorkstreamRow original, System.Collections.Generic.IReadOnlyList<string> prs, string? reason, string? originalBrief, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        sb.Append(BriefMarker).Append(" `").Append(original.Id).Append("` (").Append(original.Name).AppendLine(").");
        sb.AppendLine();
        sb.Append("Its feature file and step definitions are already on the base branch");
        if (prs.Count > 0) sb.Append(" (").Append(string.Join(", ", prs)).Append(')');
        sb.Append(". On ").Append(now.ToString("yyyy-MM-dd")).Append(" the operator asked for this re-run");
        if (!string.IsNullOrWhiteSpace(reason)) sb.Append(": ").Append(reason.Trim().TrimEnd('.')).Append('.');
        else sb.Append('.');
        sb.AppendLine();
        sb.AppendLine("Run this stage's scenarios against the implementation now on the base branch. Keep the scenarios")
            .AppendLine("and step definitions that are right; fix a test only where it is wrong, never to make it pass")
            .AppendLine("over a real implementation defect. Every scenario must pass for this stage to pass. Leave the")
            .AppendLine("tree unchanged when every scenario already passes.");
        if (!string.IsNullOrWhiteSpace(originalBrief))
        {
            sb.AppendLine().AppendLine("---").AppendLine().Append(originalBrief.TrimEnd()).AppendLine();
        }

        return sb.ToString();
    }
}