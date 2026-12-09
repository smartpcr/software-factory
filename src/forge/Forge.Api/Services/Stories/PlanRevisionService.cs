// -----------------------------------------------------------------------
// <copyright file="PlanRevisionService.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Forge.Api.Agents;
using Forge.Api.Persistence;
using Forge.Api.Realtime;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Applies an operator's own revision of <c>implementation-plan.md</c> on the base
/// branch to the workstreams it affects, after the operator has reviewed them.
///
/// <para>Forge's own plan revisions (<see cref="PlanGaps"/>) resume and notify the
/// stages they affect when they merge. An operator's revision used to reach only the
/// scheduler's reconcile, which rewrote a running stage's brief silently and never
/// resumed a stalled one. Now the scheduler holds a revision to started work
/// (<see cref="PlanReconciler.ReconcileAsync"/>, <c>holdStartedRevisions</c>), and
/// this service lists it (<see cref="PreviewAsync"/>) and applies what the operator
/// picks (<see cref="ApplyAsync"/>):</para>
/// <list type="bullet">
/// <item><b>Started, not finished</b> (active, review, paused): the stage takes the
/// revised brief and gets a "plan revised" notice for one iteration.</item>
/// <item><b>Stalled</b>: the same, then Retry, so it resumes at its next iteration.</item>
/// <item><b>Finished</b>: the finished workstream is not touched. A new amend
/// workstream (anchor <c>{stage}@amend-{n}</c>) implements only what changed.</item>
/// <item><b>Started, stage removed</b>: cancelled, with the reason recorded.</item>
/// </list>
/// <para>Stages not started yet take the revision on every reconcile, new stages are
/// added, and not-started workstreams whose stage was removed are cancelled with a
/// reason; the preview lists those for information. Workstreams are append-only:
/// nothing here deletes a row.</para>
/// </summary>
public sealed class PlanRevisionService
{
    /// <summary><see cref="OperatorPromptRow.CreatedBy"/> of the notice to a stage the operator's revision changed.</summary>
    public const string RevisedAuthor = PlanGaps.RevisedAuthor;

    /// <summary>Marks an amend's anchor: <c>{stage}@amend-{n}</c> (and <c>…/e2e</c> for an E2E amend).</summary>
    internal const string AmendAnchorMarker = "@amend-";

    /// <summary>The heading in an amend's brief above the stage as it read when the amend took it.</summary>
    internal const string AmendStageHeading = "## The stage as it reads now";

    private readonly ProductDbContext db;
    private readonly IStoryGitOps git;
    private readonly PlanReconciler reconciler;
    private readonly IOperatorActionService actions;
    private readonly IAgentRunner runner;
    private readonly StorySpawnOrchestrator? orchestrator;
    private readonly IHubContext<ForgeHub>? hub;
    private readonly ILogger<PlanRevisionService>? logger;

    public PlanRevisionService(
        ProductDbContext db,
        IStoryGitOps git,
        PlanReconciler reconciler,
        IOperatorActionService actions,
        IAgentRunner runner,
        StorySpawnOrchestrator? orchestrator = null,
        IHubContext<ForgeHub>? hub = null,
        ILogger<PlanRevisionService>? logger = null)
    {
        this.db = db;
        this.git = git;
        this.reconciler = reconciler;
        this.actions = actions;
        this.runner = runner;
        this.orchestrator = orchestrator;
        this.hub = hub;
        this.logger = logger;
    }

    /// <summary>What applying a revision does to one workstream.</summary>
    public static class Kinds
    {
        /// <summary>Started, not finished: take the revised brief and get a notice.</summary>
        public const string Notify = "notify";

        /// <summary>Stalled: take the revised brief, get a notice, and Retry.</summary>
        public const string Resume = "resume";

        /// <summary>Finished: append an amend workstream for what changed.</summary>
        public const string Amend = "amend";

        /// <summary>Started, stage removed: cancel with a reason.</summary>
        public const string Cancel = "cancel";
    }

    /// <summary>One workstream the revision affects and what applying it would do.</summary>
    public sealed record Impact(
        string WorkstreamId,
        string Name,
        string Category,
        string Status,
        string? PlanAnchor,
        string Kind,
        string Action,
        bool DefaultSelected,
        string? StallReason,
        IReadOnlyList<PlanScope.DiffLine> Diff);

    /// <summary>A workstream the reconcile changes on its own, listed for information.</summary>
    public sealed record AutoChange(string? WorkstreamId, string Name, string Change);

    /// <summary>The revision as read from the base branch, and what it affects.</summary>
    public sealed record Preview(
        string StoryId,
        string BaseBranch,
        string PlanPath,
        string PlanHash,
        DateTimeOffset ReadAt,
        IReadOnlyList<Impact> Impacted,
        IReadOnlyList<AutoChange> Automatic);

    /// <summary>The operator's choice.</summary>
    public sealed record ApplyRequest(
        string PlanHash,
        IReadOnlyList<string> Selected,
        bool MarkOthersReviewed = false);

    /// <summary>What applying did, per workstream.</summary>
    public sealed record ApplyResult(
        string StoryId,
        IReadOnlyList<string> Notified,
        IReadOnlyList<string> Resumed,
        IReadOnlyList<string> Amended,
        IReadOnlyList<string> AmendWorkstreams,
        IReadOnlyList<string> Cancelled,
        IReadOnlyList<string> MarkedReviewed,
        IReadOnlyList<string> Problems,
        PlanReconciler.ReconciliationReport? Reconcile);

    /// <summary>Thrown when the plan cannot be read or changed since the preview; maps to 404/409.</summary>
    public sealed class PlanRevisionException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    /// <summary>
    /// Read <c>implementation-plan.md</c> from the remote base branch (fetched) and list
    /// the workstreams whose stage it revised since they last took it on.
    /// </summary>
    public async Task<Preview> PreviewAsync(string storyId, CancellationToken ct)
    {
        var plan = await this.ReadPlanAsync(storyId, ct);
        var (impacted, automatic) = await this.AnalyzeAsync(plan, ct);
        return new Preview(storyId, plan.BaseBranch, plan.PlanPath, plan.PlanHash, DateTimeOffset.UtcNow, impacted, automatic);
    }

    /// <summary>
    /// Apply the reviewed revision: reconcile (new stages, not-started stages), then act
    /// on each selected workstream. Refuses with 409 when the plan on the base branch
    /// changed since the preview the operator chose from.
    /// </summary>
    public async Task<ApplyResult> ApplyAsync(string storyId, ApplyRequest request, string actor, CancellationToken ct)
    {
        var plan = await this.ReadPlanAsync(storyId, ct);
        if (!string.Equals(plan.PlanHash, request.PlanHash, StringComparison.Ordinal))
        {
            throw new PlanRevisionException(409,
                "implementation-plan.md changed on the base branch since this list was loaded. Load it again and review the new list.");
        }

        // New stages and stages not started yet follow the plan; started ones are held
        // for the choices below.
        var report = await this.reconciler.ReconcileAsync(plan.Spawn.Id, ct, holdStartedRevisions: true);

        // The reconcile wrote through its own context; read the rows fresh.
        this.db.ChangeTracker.Clear();
        var (impacted, _) = await this.AnalyzeAsync(plan, ct);
        var selected = new HashSet<string>(request.Selected ?? Array.Empty<string>(), StringComparer.Ordinal);

        var notified = new List<string>();
        var resumed = new List<string>();
        var amended = new List<string>();
        var amendRows = new List<string>();
        var cancelled = new List<string>();
        var reviewed = new List<string>();
        var problems = new List<string>();
        var toRetry = new List<string>();
        var implAmendNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;

        // Impl amends first, so an E2E amend of the same stage can wait for its impl amend.
        foreach (var impact in impacted.OrderBy(i => i.Category == WorkstreamCategories.QaE2e ? 1 : 0))
        {
            var row = await this.db.Workstreams.FirstOrDefaultAsync(w => w.Id == impact.WorkstreamId, ct);
            if (row is null)
            {
                continue;
            }

            var stage = plan.StageFor(row);
            if (!selected.Contains(impact.WorkstreamId))
            {
                if (request.MarkOthersReviewed && stage is not null && impact.Kind != Kinds.Cancel)
                {
                    // Reviewed, no action: a finished row keeps its work and gets no
                    // amend; a started row takes the brief at the next reconcile, silently.
                    var reviewedScope = PlanScope.Hash(BriefFor(row, stage));
                    row.PlanScopeHash = reviewedScope;
                    if (impact.Kind == Kinds.Amend)
                    {
                        // The review compares with what shipped last, the latest amend.
                        foreach (var a in await this.db.Workstreams
                            .Where(w => w.AmendsWorkstreamId == row.Id && w.Status != "cancelled")
                            .ToListAsync(ct))
                        {
                            a.PlanScopeHash = reviewedScope;
                        }
                    }

                    reviewed.Add(row.Id);
                }

                continue;
            }

            switch (impact.Kind)
            {
                case Kinds.Notify:
                case Kinds.Resume:
                    if (stage is null)
                    {
                        problems.Add($"{row.Name}: its stage is no longer in the plan; nothing applied.");
                        break;
                    }

                    if (string.IsNullOrEmpty(row.AmendsWorkstreamId))
                    {
                        await this.TakeBriefAsync(row, stage, now, ct);
                    }
                    else
                    {
                        await this.TakeAmendBriefAsync(row, stage, impact, now, ct);
                    }

                    this.db.OperatorPrompts.Add(new OperatorPromptRow
                    {
                        WorkstreamId = row.Id,
                        Body = Notice(plan, impact),
                        CreatedAt = now,
                        CreatedBy = RevisedAuthor,
                    });
                    notified.Add(row.Id);
                    if (impact.Kind == Kinds.Resume)
                    {
                        toRetry.Add(row.Id);
                    }

                    break;

                case Kinds.Amend:
                    if (stage is null)
                    {
                        problems.Add($"{row.Name}: its stage is no longer in the plan; no amend created.");
                        break;
                    }

                    var amend = await this.AppendAmendAsync(plan, row, stage, impact, implAmendNames, now, ct);
                    row.PlanScopeHash = PlanScope.Hash(BriefFor(row, stage));
                    amended.Add(row.Id);
                    amendRows.Add(amend.Id);
                    break;

                case Kinds.Cancel:
                    await this.CancelAsync(row, PlanReconciler.RemovedReason(plan.BaseBranch), now, ct);
                    cancelled.Add(row.Id);
                    break;
            }
        }

        await this.db.SaveChangesAsync(ct);

        if (amendRows.Count > 0)
        {
            // Link the amends into the graph now (PlanReconciler.LinkAmendments): each
            // waits for the amends of the stages it builds on, and stages not started
            // yet wait for it. Without this pass they ran with no edges until the next
            // scheduler tick, and the first drive below started them all at once.
            await this.reconciler.ReconcileAsync(plan.Spawn.Id, ct, holdStartedRevisions: true);
        }

        foreach (var id in toRetry)
        {
            // The operator chose this in the review; Retry runs on that decision
            // without asking again (as ParkStageService does).
            var outcome = this.actions is OperatorActionService concrete
                ? await concrete.RetryAuthorizedAsync(id, actor, ct)
                : await this.actions.RetryAsync(id, actor, ct);
            if (outcome.Ok)
            {
                resumed.Add(id);
            }
            else
            {
                problems.Add($"{id}: Retry was refused ({outcome.Title}); the revised brief and notice are in place, so Retry it once the cause is fixed.");
            }
        }

        if (this.hub is not null)
        {
            foreach (var id in notified.Concat(amendRows).Concat(cancelled).Concat(amended).Distinct())
            {
                await this.hub.Clients.All.SendAsync("workstream.changed", new { kind = "updated", id }, ct);
            }

            await this.hub.Clients.All.SendAsync("story-spawn.changed",
                new { kind = "plan-revised", storyId, spawnId = plan.Spawn.Id }, ct);
        }

        if (this.orchestrator is not null && (amendRows.Count > 0 || notified.Count > 0))
        {
            // The amend rows and the stages that took the brief start on the next
            // drive; run it now rather than at the next scheduler tick.
            _ = Task.Run(async () =>
            {
                try { await this.orchestrator.DriveAsync(storyId, forceResume: false, CancellationToken.None); }
                catch (Exception ex) { this.logger?.LogWarning(ex, "Plan revision: drive after apply failed for {StoryId}.", storyId); }
            });
        }

        this.logger?.LogInformation(
            "Plan revision applied to {StoryId} by {Actor}: notified={Notified} resumed={Resumed} amended={Amended} cancelled={Cancelled} reviewed={Reviewed}",
            storyId, actor, notified.Count, resumed.Count, amended.Count, cancelled.Count, reviewed.Count);

        return new ApplyResult(storyId, notified, resumed, amended, amendRows, cancelled, reviewed, problems, report);
    }

    // ── analysis ──────────────────────────────────────────────────────────

    private async Task<(List<Impact> Impacted, List<AutoChange> Automatic)> AnalyzeAsync(PlanRead plan, CancellationToken ct)
    {
        var rows = await this.db.Workstreams.AsNoTracking()
            .Where(w => w.StorySpawnId == plan.Spawn.Id
                && w.Status != "cancelled"
                && w.Status != WorkstreamStatuses.Historic)
            .OrderBy(w => w.Sort)
            .ToListAsync(ct);
        var rowIds = rows.Select(r => r.Id).ToList();
        var briefs = await this.db.WorkItems.AsNoTracking()
            .Where(w => rowIds.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.DescriptionMd, ct);
        var ran = (await this.db.Deliverables.AsNoTracking()
                .Where(d => rowIds.Contains(d.WorkItemId))
                .Select(d => d.WorkItemId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var amendsOf = rows.Where(r => !string.IsNullOrEmpty(r.AmendsWorkstreamId))
            .GroupBy(r => r.AmendsWorkstreamId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        // Who changed a stage since a workstream took it: Forge's own PRs (evidence,
        // retargets, the plan agent's gap revisions) are not the operator's revision.
        PlanAuthorship? authorship = null;
        async Task<bool> OnlyForgeChangedAsync(WorkstreamRow scopeRow, string? taken, PlanParser.CanonicalStage stage)
        {
            authorship ??= await PlanAuthorship.ForSpawnAsync(this.db, this.git, plan.Spawn, plan.Repo, plan.BaseBranch, plan.PlanPath, ct);
            return await authorship.OnlyForgeChangedAsync(stage.Anchor, taken, s => ScopeBrief(scopeRow, s), ct);
        }

        bool Started(WorkstreamRow r) =>
            !IsFinished(r) && (ran.Contains(r.Id) || r.Status is "active" or "review" or "paused" or WorkstreamStatuses.Stalled);

        var impacted = new List<Impact>();
        var automatic = new List<AutoChange>();
        foreach (var row in rows)
        {
            if (!string.IsNullOrEmpty(row.AmendsWorkstreamId) || string.IsNullOrEmpty(row.PlanAnchor))
            {
                continue;
            }

            var finished = IsFinished(row);
            var started = Started(row);
            var stage = plan.StageFor(row);
            briefs.TryGetValue(row.Id, out var oldBrief);

            // A finished stage's amends, oldest first. While one is still to finish, it
            // carries the stage: a further revision goes to it, never to a second amend.
            amendsOf.TryGetValue(row.Id, out var amends);
            var openAmend = finished ? amends?.LastOrDefault(a => !IsFinished(a)) : null;

            if (stage is null)
            {
                if (finished)
                {
                    automatic.Add(new AutoChange(row.Id, row.Name, "Finished; its stage was removed. It stays as shipped (historic)."));
                    if (openAmend is not null)
                    {
                        briefs.TryGetValue(openAmend.Id, out var openBrief);
                        impacted.Add(new Impact(openAmend.Id, openAmend.Name, openAmend.Category, openAmend.Status, openAmend.PlanAnchor, Kinds.Cancel,
                            "Cancel this amend: its stage was removed from the plan. Its branch, PR and history are kept.",
                            DefaultSelected: true, openAmend.StallReason, PlanScope.Diff(AmendStageText(openBrief), null)));
                    }
                }
                else if (started)
                {
                    impacted.Add(new Impact(row.Id, row.Name, row.Category, row.Status, row.PlanAnchor, Kinds.Cancel,
                        "Cancel it: its stage was removed from the plan. Its branch, PR and history are kept.",
                        DefaultSelected: true, row.StallReason, PlanScope.Diff(oldBrief, null)));
                }
                else
                {
                    automatic.Add(new AutoChange(row.Id, row.Name, "Not started; its stage was removed. It is cancelled with that reason."));
                }

                continue;
            }

            var brief = BriefFor(row, stage);
            var current = PlanScope.Hash(brief);

            if (openAmend is not null)
            {
                if (string.Equals(openAmend.PlanScopeHash, current, StringComparison.Ordinal)
                    || await OnlyForgeChangedAsync(openAmend, openAmend.PlanScopeHash, stage))
                {
                    continue;
                }

                briefs.TryGetValue(openAmend.Id, out var amendBrief);
                var amendStalled = openAmend.Status == WorkstreamStatuses.Stalled || IsWaitingForPlan(openAmend);
                impacted.Add(new Impact(openAmend.Id, openAmend.Name, openAmend.Category, openAmend.Status, openAmend.PlanAnchor,
                    amendStalled ? Kinds.Resume : Kinds.Notify,
                    amendStalled
                        ? "Stalled amend: give it the revised stage and a notice, then Retry so it resumes at its next iteration."
                        : "Amend not finished yet: give it the revised stage and a notice; it takes both at its next iteration.",
                    DefaultSelected: true, openAmend.StallReason, PlanScope.Diff(AmendStageText(amendBrief), brief)));
                continue;
            }

            // What shipped last: the latest amend of a finished stage, or the stage itself.
            var head = finished && amends is { Count: > 0 } ? amends[^1] : row;
            briefs.TryGetValue(head.Id, out var headBrief);
            var shippedBrief = ReferenceEquals(head, row) ? oldBrief : AmendStageText(headBrief);
            var taken = !string.IsNullOrEmpty(head.PlanScopeHash) ? head.PlanScopeHash : PlanScope.Hash(shippedBrief);
            if (string.Equals(taken, current, StringComparison.Ordinal))
            {
                continue;
            }

            if ((finished || started) && await OnlyForgeChangedAsync(row, taken, stage))
            {
                // Edited only by Forge's own PRs since it was taken: its own evidence, a
                // sibling's retarget, the plan agent's gap revision. A started stage takes
                // that at the next reconcile, as it always did.
                continue;
            }

            var diff = PlanScope.Diff(shippedBrief, brief);
            if (finished)
            {
                impacted.Add(new Impact(row.Id, row.Name, row.Category, row.Status, row.PlanAnchor, Kinds.Amend,
                    "Finished: leave it as shipped and add an amend workstream that implements only what changed.",
                    DefaultSelected: false, row.StallReason, diff));
            }
            else if (!started)
            {
                automatic.Add(new AutoChange(row.Id, row.Name, "Not started; it takes the revised brief when it starts."));
            }
            else if (row.Status == WorkstreamStatuses.Stalled || IsWaitingForPlan(row))
            {
                impacted.Add(new Impact(row.Id, row.Name, row.Category, row.Status, row.PlanAnchor, Kinds.Resume,
                    "Stalled: give it the revised brief and a notice, then Retry so it resumes at its next iteration.",
                    DefaultSelected: true, row.StallReason, diff));
            }
            else
            {
                impacted.Add(new Impact(row.Id, row.Name, row.Category, row.Status, row.PlanAnchor, Kinds.Notify,
                    "Running: give it the revised brief and a notice; it takes both at its next iteration.",
                    DefaultSelected: true, row.StallReason, diff));
            }
        }

        var known = rows.Select(r => r.PlanAnchor).Where(a => a is not null).ToHashSet(StringComparer.Ordinal);
        var everKnown = (await this.db.Workstreams.AsNoTracking()
                .Where(w => w.StorySpawnId == plan.Spawn.Id && w.PlanAnchor != null)
                .Select(w => w.PlanAnchor!)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var stage in plan.Stages)
        {
            if (known.Contains(stage.Anchor))
            {
                continue;
            }

            automatic.Add(everKnown.Contains(stage.Anchor)
                ? new AutoChange(null, stage.Name, "Back in the plan, but its earlier workstream was cancelled; it is not recreated.")
                : new AutoChange(null, stage.Name, "New stage: a workstream is added for it."));
        }

        return (impacted, automatic);
    }

    private static bool IsWaitingForPlan(WorkstreamRow row) =>
        row.Status == "paused"
        && row.StallReason is not null
        && row.StallReason.StartsWith(PlanGaps.WaitingReasonPrefix, StringComparison.Ordinal);

    private static bool IsFinished(WorkstreamRow row) => row.Status is "complete" or "merging";

    private static string BriefFor(WorkstreamRow row, PlanParser.CanonicalStage stage) =>
        row.Category == WorkstreamCategories.QaE2e
            ? PlanReconciler.QaE2eStageDescription(stage)
            : PlanReconciler.StageDescription(stage);

    /// <summary>The brief a workstream would take from <paramref name="stage"/>; null for E2E when the stage has no scenarios.</summary>
    internal static string? ScopeBrief(WorkstreamRow row, PlanParser.CanonicalStage stage) =>
        row.Category == WorkstreamCategories.QaE2e && stage.TestScenarios.Count == 0 ? null : BriefFor(row, stage);

    /// <summary>The stage an amend's brief carries (the part under <see cref="AmendStageHeading"/>).</summary>
    internal static string? AmendStageText(string? amendBrief)
    {
        if (string.IsNullOrEmpty(amendBrief))
        {
            return amendBrief;
        }

        var at = amendBrief.IndexOf(AmendStageHeading, StringComparison.Ordinal);
        return at < 0 ? amendBrief : amendBrief[(at + AmendStageHeading.Length)..].TrimStart('\r', '\n');
    }

    /// <summary>
    /// An amend's brief after a further revision of its stage: the original request stays,
    /// what changed again is listed under its own heading, and the stage is replaced.
    /// </summary>
    internal static string ReviseAmendBrief(string? amendBrief, IReadOnlyList<PlanScope.DiffLine> diff, string brief, DateTimeOffset now)
    {
        var text = amendBrief ?? string.Empty;
        var at = text.IndexOf(AmendStageHeading, StringComparison.Ordinal);
        var sb = new StringBuilder((at < 0 ? text : text[..at]).TrimEnd());
        sb.AppendLine().AppendLine();
        sb.Append("## Revised again on ").AppendLine(now.ToString("yyyy-MM-dd"));
        sb.AppendLine("The operator revised the stage while this amend was under way. Implement these changes too:");
        foreach (var line in diff)
        {
            sb.Append(line.Op == '+' ? "* added: " : "* removed: ").AppendLine(line.Text);
        }

        sb.AppendLine();
        sb.AppendLine(AmendStageHeading);
        sb.AppendLine();
        sb.Append(brief);
        return sb.ToString();
    }

    // ── actions ───────────────────────────────────────────────────────────

    private async Task TakeBriefAsync(WorkstreamRow row, PlanParser.CanonicalStage stage, DateTimeOffset now, CancellationToken ct)
    {
        var qa = row.Category == WorkstreamCategories.QaE2e;
        var brief = BriefFor(row, stage);
        row.Name = qa ? $"{stage.Name} — E2E" : stage.Name;
        row.Summary = qa ? PlanReconciler.QaE2eStageSummary(stage) : PlanReconciler.StageSummary(stage);
        row.PlanContentHash = stage.ContentHash;
        row.PlanScopeHash = PlanScope.Hash(brief);

        var wi = await this.db.WorkItems.FirstOrDefaultAsync(w => w.Id == row.Id, ct);
        if (wi is not null)
        {
            wi.Title = row.Name;
            wi.DescriptionMd = brief;
            wi.PlanContentHash = stage.ContentHash;
            wi.UpdatedAt = now;
        }

        await this.DismissEarlierNoticesAsync(row, now, ct);
    }

    /// <summary>
    /// An amend still under way takes a further revision of its stage: it keeps its name and
    /// what it was asked to amend, adds what changed again, and carries the revised stage.
    /// </summary>
    private async Task TakeAmendBriefAsync(WorkstreamRow row, PlanParser.CanonicalStage stage, Impact impact, DateTimeOffset now, CancellationToken ct)
    {
        var brief = BriefFor(row, stage);
        row.PlanContentHash = stage.ContentHash;
        row.PlanScopeHash = PlanScope.Hash(brief);

        var wi = await this.db.WorkItems.FirstOrDefaultAsync(w => w.Id == row.Id, ct);
        if (wi is not null)
        {
            wi.DescriptionMd = ReviseAmendBrief(wi.DescriptionMd, impact.Diff, brief, now);
            wi.PlanContentHash = stage.ContentHash;
            wi.UpdatedAt = now;
        }

        await this.DismissEarlierNoticesAsync(row, now, ct);
    }

    private async Task DismissEarlierNoticesAsync(WorkstreamRow row, DateTimeOffset now, CancellationToken ct)
    {
        // Earlier unread "plan revised" notices are superseded by this one.
        var earlier = await this.db.OperatorPrompts
            .Where(p => p.WorkstreamId == row.Id && p.CreatedBy == RevisedAuthor && p.DismissedAt == null)
            .ToListAsync(ct);
        foreach (var p in earlier)
        {
            p.DismissedAt = now;
        }
    }

    private async Task<WorkstreamRow> AppendAmendAsync(
        PlanRead plan, WorkstreamRow original, PlanParser.CanonicalStage stage, Impact impact,
        Dictionary<string, string> implAmendNames, DateTimeOffset now, CancellationToken ct)
    {
        var spawn = plan.Spawn;
        var qa = original.Category == WorkstreamCategories.QaE2e;
        var count = await this.db.Workstreams.CountAsync(w => w.AmendsWorkstreamId == original.Id, ct);
        var n = count + 1;
        string anchor, id;
        do
        {
            anchor = qa
                ? $"{stage.Anchor}@amend-{n}{CrewStoryArtifactStrategy.QaE2eAnchorSuffix}"
                : $"{stage.Anchor}@amend-{n}";
            id = PlanReconciler.WorkstreamIdFor(spawn.StoryId, anchor);
            n++;
        }
        while (await this.db.Workstreams.AnyAsync(w => w.Id == id, ct) || await this.db.WorkItems.AnyAsync(w => w.Id == id, ct));
        n--;

        var name = qa ? $"{stage.Name} — E2E — amend {n}" : $"{stage.Name} — amend {n}";
        var safeStory = StoryPaths.Safe(spawn.StoryId);
        var branchSlug = anchor.Replace('/', '-').Replace('@', '-');
        var brief = BriefFor(original, stage);

        // An E2E amend waits for the impl amend of the same stage when this apply made one.
        string? depsJson = null;
        if (qa && implAmendNames.TryGetValue(stage.Anchor, out var implAmend))
        {
            depsJson = JsonSerializer.Serialize(new[] { implAmend });
        }

        var maxSort = await this.db.Workstreams.Select(w => (int?)w.Sort).MaxAsync(ct) ?? -1;
        var row = new WorkstreamRow
        {
            Id = id,
            Sort = maxSort + 1,
            RepoId = original.RepoId ?? spawn.RepoId,
            Name = name,
            Branch = $"ws/{safeStory}/{branchSlug}",
            Base = string.IsNullOrEmpty(spawn.BaseBranch) ? "main" : spawn.BaseBranch,
            Epic = spawn.StoryId,
            Status = "planning",
            WorktreeJson = "[\"(not yet created)\"]",
            AgentsJson = "[]",
            PrsJson = "[]",
            CardsJson = "[]",
            Summary = $"Amends {original.Name} for the plan revision of {now:yyyy-MM-dd}.",
            BarStart = 0,
            BarEnd = 5,
            Planned = true,
            StorySpawnId = spawn.Id,
            PlanAnchor = anchor,
            PlanContentHash = stage.ContentHash,
            PlanScopeHash = PlanScope.Hash(brief),
            DepsJson = depsJson,
            PhaseAnchor = original.PhaseAnchor,
            Category = original.Category,
            AmendsWorkstreamId = original.Id,
        };
        this.db.Workstreams.Add(row);

        var prs = Forge.Api.Endpoints.StoriesJsonHelpers.Deserialize(original.PrsJson) ?? new List<string>();
        this.db.WorkItems.Add(new WorkItemRow
        {
            Id = id,
            ParentId = spawn.StoryId,
            FeatureRef = spawn.StoryId,
            RepoId = row.RepoId,
            Provider = "local",
            Track = "dev",
            Type = "task",
            State = "active",
            Title = name,
            DescriptionMd = AmendBrief(original, prs, impact.Diff, brief, now),
            Points = Math.Max(1, spawn.StoryPoints),
            Priority = "med",
            CreatedAt = now,
            UpdatedAt = now,
            PlanAnchor = anchor,
            PlanContentHash = stage.ContentHash,
        });

        if (!qa)
        {
            implAmendNames[stage.Anchor] = name;
        }

        return row;
    }

    private static string AmendBrief(
        WorkstreamRow original, IReadOnlyList<string> prs, IReadOnlyList<PlanScope.DiffLine> diff, string brief, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        sb.Append("Amends finished workstream `").Append(original.Id).Append("` (").Append(original.Name).AppendLine(").");
        sb.AppendLine();
        sb.Append("That stage already shipped");
        if (prs.Count > 0)
        {
            sb.Append(" (").Append(string.Join(", ", prs)).Append(')');
        }

        sb.Append(". The operator revised its stage in `implementation-plan.md` on ").Append(now.ToString("yyyy-MM-dd"))
            .AppendLine(" after it shipped. Do not redo or revert the finished work: on top of the base branch, implement only")
            .AppendLine("what the revision changed below, and update the tests and the plan's evidence for the changed steps.");
        sb.AppendLine();
        sb.AppendLine("## What the revision changed");
        if (diff.Count == 0)
        {
            sb.AppendLine("(no line-level change recorded; compare the stage below with what shipped)");
        }

        foreach (var line in diff)
        {
            sb.Append(line.Op == '+' ? "* added: " : "* removed: ").AppendLine(line.Text);
        }

        sb.AppendLine();
        sb.AppendLine(AmendStageHeading);
        sb.AppendLine();
        sb.Append(brief);
        return sb.ToString();
    }

    private static string Notice(PlanRead plan, Impact impact)
    {
        var changes = impact.Diff.Take(12).Select(d => (d.Op == '+' ? "added: " : "removed: ") + d.Text);
        var more = impact.Diff.Count > 12 ? $" (and {impact.Diff.Count - 12} more lines)" : string.Empty;
        return "PLAN REVISED: the operator revised this stage in implementation-plan.md on "
            + $"{plan.BaseBranch} while it was in progress. Changes: {string.Join(" | ", changes)}{more}. "
            + "Your brief now holds the revised stage. Forge merges the updated base branch into this branch at the "
            + "start of the next iteration. Re-read this stage and `# Prerequisites and Decisions` in "
            + "implementation-plan.md and follow the revised plan where it changed what this stage must do.";
    }

    private async Task CancelAsync(WorkstreamRow row, string reason, DateTimeOffset now, CancellationToken ct)
    {
        // The reconciler's cancel shape (PlanReconciler.CancelInFlightAsync): stop the
        // agent, cancel open queue rows, mark the work item cancelled. The row, its
        // branch, PR and history stay; nothing is deleted.
        try { await this.runner.CancelByTaskAsync(row.Id, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { this.logger?.LogDebug(ex, "Plan revision: cancel of {Id}'s agent failed.", row.Id); }

        foreach (var q in await this.db.TaskQueue
            .Where(q => q.WorkItemId == row.Id && q.State != "completed" && q.State != "cancelled")
            .ToListAsync(ct))
        {
            q.State = "cancelled";
            q.CompletedAt = now;
            q.LastUpdatedAt = now;
        }

        var wi = await this.db.WorkItems.FirstOrDefaultAsync(w => w.Id == row.Id, ct);
        if (wi is not null)
        {
            wi.ExecutionStatus = ExecutionStatuses.Cancelled;
            wi.UpdatedAt = now;
        }

        row.Status = "cancelled";
        row.StallReason = null;
        row.CancelReason = reason;
    }

    // ── plan read ─────────────────────────────────────────────────────────

    private async Task<PlanRead> ReadPlanAsync(string storyId, CancellationToken ct)
    {
        var spawn = await this.db.StorySpawns.AsNoTracking().FirstOrDefaultAsync(s => s.StoryId == storyId, ct)
            ?? throw new PlanRevisionException(404, $"No spawn for story {storyId}.");
        if (!spawn.DecompositionApproved)
        {
            throw new PlanRevisionException(409, "The plan is still being written; there is no merged plan to revise yet.");
        }

        var repo = spawn.RepoId is null
            ? null
            : await this.db.Repos.AsNoTracking().FirstOrDefaultAsync(r => r.Id == spawn.RepoId, ct);
        var planPath = $"{StoryPaths.PlanDocDir(repo?.PlanDocBaseDir, spawn.StoryId)}/implementation-plan.md";
        var baseBranch = string.IsNullOrEmpty(spawn.BaseBranch) ? "main" : spawn.BaseBranch;

        string? planMd;
        try
        {
            planMd = await this.git.ReadFileAsync(repo, baseBranch, planPath, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PlanRevisionException(502, $"Could not read {planPath} from origin/{baseBranch}: {ex.Message}");
        }

        if (string.IsNullOrEmpty(planMd))
        {
            throw new PlanRevisionException(404, $"{planPath} is not on origin/{baseBranch}.");
        }

        var parsed = PlanParser.Parse(planMd);
        if (parsed.ParseErrors.Count > 0)
        {
            throw new PlanRevisionException(422, $"implementation-plan.md on {baseBranch} does not parse: {string.Join(", ", parsed.ParseErrors)}");
        }

        var stages = parsed.AllStages().ToList();
        if (stages.Count == 0)
        {
            throw new PlanRevisionException(422, $"implementation-plan.md on {baseBranch} has no stages.");
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(planMd.Replace("\r\n", "\n"))))[..16].ToLowerInvariant();
        return new PlanRead(spawn, repo, baseBranch, planPath, hash, stages);
    }

    private sealed record PlanRead(
        StorySpawnRow Spawn,
        RepoRow? Repo,
        string BaseBranch,
        string PlanPath,
        string PlanHash,
        IReadOnlyList<PlanParser.CanonicalStage> Stages)
    {
        private readonly Dictionary<string, PlanParser.CanonicalStage> byAnchor =
            Stages.GroupBy(s => s.Anchor, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        /// <summary>
        /// The stage a workstream belongs to (an amend, <c>{stage}@amend-{n}</c>, belongs to
        /// its original's stage); null when the plan no longer has it (or, for E2E, no scenarios).
        /// </summary>
        public PlanParser.CanonicalStage? StageFor(WorkstreamRow row)
        {
            var anchor = row.PlanAnchor;
            if (string.IsNullOrEmpty(anchor))
            {
                return null;
            }

            var qa = row.Category == WorkstreamCategories.QaE2e;
            if (qa && anchor.EndsWith(CrewStoryArtifactStrategy.QaE2eAnchorSuffix, StringComparison.Ordinal))
            {
                anchor = anchor[..^CrewStoryArtifactStrategy.QaE2eAnchorSuffix.Length];
            }

            var amend = anchor.IndexOf(AmendAnchorMarker, StringComparison.Ordinal);
            if (amend > 0)
            {
                anchor = anchor[..amend];
            }

            if (!this.byAnchor.TryGetValue(anchor, out var stage))
            {
                return null;
            }

            return qa && stage.TestScenarios.Count == 0 ? null : stage;
        }
    }
}
