// -----------------------------------------------------------------------
// <copyright file="PlanGaps.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Settles, in the implementation plan, what implementation finds the plan does not
/// settle. Questions belong to the plan phase: implementation agents cannot ask the
/// operator, so a gap one reports (<see cref="PlanGapException"/>) goes to
/// implementation-plan.md instead of becoming a question or a stage added mid-run.
///
/// <para>Only the workstream that found the gap waits. <see cref="RecordAsync"/>
/// records each gap as a steering directive on the implementation plan's work item
/// (an <see cref="OperatorPromptRow"/> by <see cref="Author"/>, which both plan agents
/// read on every iteration and the evaluator scores against), pauses that workstream,
/// and clears the plan's PR so the orchestrator revises the doc while every other
/// workstream keeps going. The plan agents may ask the operator questions there.</para>
///
/// <para>When the revision merged into the base branch, <see cref="FinishAsync"/>
/// dismisses the gaps, resumes the waiting workstreams, and leaves each other active
/// workstream a "plan revised" notice (by <see cref="RevisedAuthor"/>) in its next
/// prompt, which <see cref="ExpireNoticesAsync"/> removes once one iteration's generator
/// and evaluator have both read it. At the start of their next iteration those
/// workstreams also merge the base into their branch and rebuild their brief from the
/// reconciled stage, so the revision reaches them without disturbing a turn in progress.</para>
///
/// <para>A revision that passed while asking the operator something does not merge until
/// the operator answers (<see cref="UnansweredQuestionsAsync"/>). Answers given after the
/// plan passed reopen it (<see cref="ReopenForLateAnswersAsync"/>), so they are written into
/// the plan instead of a resume replaying the pass, and the stages that waited on them
/// resume when that revision merges.</para>
///
/// <para>The hold does not last overnight. A question nobody answers within
/// <see cref="OpenQuestionAutoAnswerOptions.PlanTimeout"/> takes the plan agent's
/// recommended option (<see cref="OpenQuestionAutoAnswer.FindDuePlanAsync"/>), which
/// reopens the plan the same way with the answer marked as a default. When the operator
/// later changes an answer, <see cref="ReopenForChangedAnswersAsync"/> reopens the plan
/// again to write the new answer in over the earlier one.</para>
/// </summary>
public static class PlanGaps
{
    /// <summary><see cref="OperatorPromptRow.CreatedBy"/> of a plan gap.</summary>
    public const string Author = "forge:plan-gap";

    /// <summary><see cref="OperatorPromptRow.CreatedBy"/> of the notice that the plan was revised.</summary>
    public const string RevisedAuthor = "forge:plan-revised";

    /// <summary>Start of the stall reason on a workstream waiting for the plan; marks it for <see cref="FinishAsync"/>.</summary>
    public const string WaitingReasonPrefix = "Waiting for the plan";

    /// <summary>Start of the spawn's LastError while a gap is open; the swarm banner shows it as a soft block.</summary>
    public const string SpawnNotePrefix = "Plan reopened";

    /// <summary>
    /// Start of the stall reason on a workstream waiting for an operator step the plan
    /// names (<see cref="OperatorStepPendingException"/>). <see cref="FinishAsync"/> resumes
    /// it too: the revision may carry the operator's answer, and a step still undone
    /// stalls it again at its next iteration.
    /// </summary>
    public const string OperatorWaitReasonPrefix = "Waiting for the operator";

    /// <summary>
    /// True when <paramref name="spawn"/>'s implementation plan is revised through plan gaps:
    /// a per-doc-branch plan whose story is past decomposition, so the orchestrator's
    /// implement, review and qa drives merge revisions (<c>DrivePlanRevisionAsync</c>).
    /// </summary>
    public static bool RevisedThroughGaps(StorySpawnRow spawn) =>
        PlanDocStateHelpers.IsSequentialMode(spawn)
        && spawn.Phase is StorySpawnPhases.Implement or StorySpawnPhases.Review or StorySpawnPhases.Qa;

    /// <summary>The implementation plan's work item: where gaps are recorded and which plan doc is revised.</summary>
    public static string DocWorkItemId(string spawnId) => $"plan-doc:{spawnId}:implementation-plan.md";

    /// <summary>What <see cref="RecordAsync"/> did.</summary>
    /// <param name="Recorded">False when the story's plan cannot be revised this way (a legacy single-branch plan).</param>
    public sealed record RecordResult(bool Recorded);

    /// <summary>What <see cref="FinishAsync"/> did.</summary>
    /// <param name="Resumed">The workstreams that were waiting for the plan or stalled on an operator step.</param>
    /// <param name="Notified">The other active workstreams told the plan changed.</param>
    public sealed record FinishResult(IReadOnlyList<string> Resumed, IReadOnlyList<string> Notified);

    /// <summary>True when <paramref name="spawnId"/> has a gap not yet settled.</summary>
    public static Task<bool> HasOpenAsync(ProductDbContext db, string spawnId, CancellationToken ct)
    {
        var docId = DocWorkItemId(spawnId);
        return db.OperatorPrompts.AnyAsync(p => p.WorkstreamId == docId && p.CreatedBy == Author && p.DismissedAt == null, ct);
    }

    /// <summary>
    /// True when <paramref name="docWorkItemId"/> has a plan gap, not yet dismissed,
    /// recorded after <paramref name="since"/> (its last passing iteration).
    /// </summary>
    public static async Task<bool> OpenSinceAsync(ProductDbContext db, string docWorkItemId, DateTimeOffset since, CancellationToken ct)
    {
        // SQLite cannot compare DateTimeOffset in SQL; a doc has few prompts.
        var open = await db.OperatorPrompts.AsNoTracking()
            .Where(p => p.WorkstreamId == docWorkItemId && p.CreatedBy == Author && p.DismissedAt == null)
            .Select(p => p.CreatedAt)
            .ToListAsync(ct);
        return open.Any(at => at > since);
    }

    /// <summary>
    /// The plan gaps of <paramref name="docWorkItemId"/> not yet dismissed, with when each
    /// was recorded, so a caller can tell the gaps a passed revision read from those that
    /// arrived after it passed.
    /// </summary>
    public static async Task<IReadOnlyList<DateTimeOffset>> OpenTimesAsync(ProductDbContext db, string docWorkItemId, CancellationToken ct) =>
        await db.OperatorPrompts.AsNoTracking()
            .Where(p => p.WorkstreamId == docWorkItemId && p.CreatedBy == Author && p.DismissedAt == null)
            .Select(p => p.CreatedAt)
            .ToListAsync(ct);

    /// <summary>
    /// Up to when the passing iteration <paramref name="pass"/> of
    /// <paramref name="docWorkItemId"/> read the plan gaps: the start of that iteration,
    /// when its agents' prompts carried every gap recorded so far. A gap recorded later,
    /// even before the pass was scored, was not read and goes into the next revision.
    /// Falls back to the pass itself when the iteration's start was not recorded.
    /// </summary>
    public static async Task<DateTimeOffset> ReadThroughAsync(
        ProductDbContext db, string docWorkItemId, DeliverableRow pass, CancellationToken ct)
    {
        // SQLite cannot compare DateTimeOffset in SQL; take the starts and pick here.
        var starts = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == docWorkItemId && e.Kind == "task.iteration.started")
            .Select(e => e.At)
            .ToListAsync(ct);
        var before = starts.Where(at => at <= pass.CreatedAt).ToList();
        return before.Count > 0 ? before.Max() : pass.CreatedAt;
    }

    /// <summary>How every gap <see cref="Body"/> writes for the stage <paramref name="workstreamName"/> begins.</summary>
    public static string GapPrefix(string workstreamName) =>
        $"PLAN GAP found during implementation of stage \"{workstreamName}\"";

    /// <summary>The steering text a plan agent reads for one gap.</summary>
    public static string Body(string workstreamName, string? planAnchor, string gap) =>
        GapPrefix(workstreamName)
        + (string.IsNullOrEmpty(planAnchor) ? string.Empty : $" ({planAnchor})")
        + $": {gap}\n"
        + "That stage waits until this revision merges; the other stages keep going. Settle the gap in "
        + "implementation-plan.md: record the decision or the prerequisite and whose step it is under "
        + "`# Prerequisites and Decisions`, correct the stage, or add the stage that does the missing work. "
        + "Change only what the gap needs, because stages in progress follow the revised plan. Whatever only "
        + "the operator can settle (whether or when they act, a value only they know) is an Open Question "
        + "now, never filled in by you; implementation cannot ask. No stage may wait for the operator once "
        + "this revision merges: a human step the gap names (a review or sign-off, a credential, a renewal, "
        + "a merge) is settled now through an Open Question, given to an agent or Forge's review crew, or "
        + "made a stage dependency.";

    /// <summary>
    /// The status a workstream that waited for the plan goes back to. A stage marked
    /// stalled can still report a gap: a run that started just before the stall was
    /// recorded keeps going. Putting "stalled" back after the revision merged left the
    /// stage with no stall reason and no run, because the claim sweep skips stalled
    /// stages (harness:DSH-M5 stage 1.4-e2e, 2026-12-13: stalled 56 minutes after its
    /// revision merged, until an operator Retry). The revision is what the stage waited
    /// for, so it resumes as active.
    /// </summary>
    internal static string ResumeStatus(string pausedFrom) =>
        string.Equals(pausedFrom, WorkstreamStatuses.Stalled, StringComparison.Ordinal) ? "active" : pausedFrom;

    /// <summary>
    /// Record <paramref name="gaps"/> reported by <paramref name="workstreamId"/> and pause
    /// that workstream until the revised plan merges. Saves the changes. Another gap while
    /// a revision is under way joins it: the revision picks up the new directive.
    /// </summary>
    public static async Task<RecordResult> RecordAsync(
        ProductDbContext db, string spawnId, string workstreamId, IReadOnlyList<string> gaps, CancellationToken ct)
    {
        var spawn = await db.StorySpawns.FirstAsync(s => s.Id == spawnId, ct);
        if (!PlanDocStateHelpers.IsSequentialMode(spawn))
        {
            return new RecordResult(false);
        }

        var reporter = await db.Workstreams.FirstOrDefaultAsync(w => w.Id == workstreamId, ct);
        var reporterName = reporter?.Name ?? workstreamId;
        var now = DateTimeOffset.UtcNow;
        var docId = DocWorkItemId(spawn.Id);
        foreach (var gap in gaps.Where(g => !string.IsNullOrWhiteSpace(g)))
        {
            db.OperatorPrompts.Add(new OperatorPromptRow
            {
                WorkstreamId = docId,
                Body = Body(reporterName, reporter?.PlanAnchor, gap.Trim()),
                CreatedAt = now,
                CreatedBy = Author,
            });
        }

        var firstGap = gaps.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g))?.Trim() ?? "(no detail)";
        if (reporter is not null && reporter.Status is not ("cancelled" or "complete" or "merging" or "paused" or WorkstreamStatuses.Historic))
        {
            reporter.PausedFromStatus = ResumeStatus(reporter.Status);
            reporter.Status = "paused";
            reporter.StallReason = $"{WaitingReasonPrefix}: implementation-plan.md is being revised to settle a gap this "
                + $"stage found: {Shorten(firstGap, 300)} It resumes when the revision merges.";

            var queueRows = await db.TaskQueue
                .Where(q => q.WorkItemId == reporter.Id && q.State != TaskQueueStates.Completed && q.State != TaskQueueStates.Cancelled)
                .ToListAsync(ct);
            foreach (var q in queueRows)
            {
                q.State = TaskQueueStates.Cancelled;
                q.CompletedAt = now;
                q.LastUpdatedAt = now;
                q.LastError = "Waiting for the plan to settle a gap this stage found.";
            }

            var wi = await db.WorkItems.FirstOrDefaultAsync(w => w.Id == reporter.Id, ct);
            if (wi is not null && wi.ExecutionStatus is not (ExecutionStatuses.Cancelled or ExecutionStatuses.Completed))
            {
                wi.ExecutionStatus = ExecutionStatuses.Idle;
                wi.UpdatedAt = now;
            }
        }

        ClearPlanPr(spawn);
        spawn.LastError = $"{SpawnNotePrefix}: \"{reporterName}\" found a gap the plan does not settle: {Shorten(firstGap, 500)} "
            + "implementation-plan.md is being revised; only that stage waits, the others continue.";
        spawn.LastErrorAt = now;
        spawn.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return new RecordResult(true);
    }

    /// <summary>
    /// The questions the implementation plan's iteration <paramref name="iter"/> asks that
    /// the operator has not answered, one text each. A revision that passed with these
    /// does not merge: only the operator can settle them, and a stage that needs the
    /// answer would otherwise stall on a plan that still says "unanswered".
    /// </summary>
    public static async Task<IReadOnlyList<string>> UnansweredQuestionsAsync(
        ProductDbContext db, string docWorkItemId, int iter, CancellationToken ct)
    {
        var rows = await db.DeliverableQuestions.AsNoTracking()
            .Where(q => q.WorkItemId == docWorkItemId)
            .ToListAsync(ct);

        // An id answered on any row stays answered (a re-asked question carries the answer).
        return rows
            .GroupBy(q => q.ExternalId, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Any(q => q.Iter == iter) && g.All(q => string.IsNullOrEmpty(q.Answer)))
            .Select(g => g.Where(q => q.Iter == iter).OrderByDescending(q => q.Id).First().Text)
            .ToList();
    }

    /// <summary>
    /// The operator answered questions on the implementation plan after its last passing
    /// iteration. Replaying that pass would leave the answers out of the plan, so record
    /// them as a gap: the orchestrator iterates the plan again with the answers, merges
    /// the revision, and <see cref="FinishAsync"/> resumes and notifies the stages.
    /// An answer Forge picked because nobody answered in time
    /// (<see cref="OpenQuestionAutoAnswer.Actor"/>) is recorded as a default, so the plan
    /// says the operator did not choose it. Returns false, changing nothing, when the plan is not revised through gaps, has no
    /// passing iteration, or got no answer after it. Saves the changes.
    /// </summary>
    public static async Task<bool> ReopenForLateAnswersAsync(ProductDbContext db, string spawnId, CancellationToken ct)
    {
        var spawn = await db.StorySpawns.FirstOrDefaultAsync(s => s.Id == spawnId, ct);
        if (spawn is null || !RevisedThroughGaps(spawn)) return false;

        var docId = DocWorkItemId(spawnId);

        // SQLite cannot order by DateTimeOffset in SQL; a doc has few iterations.
        var lastPass = (await db.Deliverables.AsNoTracking()
                .Where(d => d.WorkItemId == docId)
                .ToListAsync(ct))
            .OrderByDescending(d => d.CreatedAt)
            .FirstOrDefault();
        if (lastPass is null || !string.Equals(lastPass.Verdict, "pass", StringComparison.OrdinalIgnoreCase)) return false;

        var answered = (await db.DeliverableQuestions.AsNoTracking()
                .Where(q => q.WorkItemId == docId && q.AnsweredAt != null && q.Answer != null && q.Answer != "")
                .ToListAsync(ct))
            .Where(q => q.AnsweredAt > lastPass.CreatedAt)
            .GroupBy(q => q.ExternalId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(q => q.Id).First())
            .ToList();
        if (answered.Count == 0) return false;

        var now = DateTimeOffset.UtcNow;
        var list = string.Join(" ", answered.Select(AnswerLine));
        var defaults = answered.Count(q => OpenQuestionAutoAnswer.IsAutoAnswered(q.AnsweredBy));
        db.OperatorPrompts.Add(new OperatorPromptRow
        {
            WorkstreamId = docId,
            Body = $"ANSWERS ARRIVED after implementation-plan.md passed: {list}\n"
                + "Write each answer into the plan where the plan depends on it (`# Prerequisites and Decisions` and the "
                + "stages that wait on it) and take it out of Open Questions. Change only what the answers settle, because "
                + "stages in progress follow the revised plan.",
            CreatedAt = now,
            CreatedBy = Author,
        });

        ClearPlanPr(spawn);
        var who = defaults == answered.Count
            ? $"nobody answered {defaults} question(s) on implementation-plan.md in time, so Forge took the recommended option "
                + "for each (you can change an answer in the Questions panel)"
            : $"you answered {answered.Count - defaults} question(s) after implementation-plan.md passed"
                + (defaults > 0 ? $", and Forge took the recommended option for {defaults} more nobody answered in time" : string.Empty);
        spawn.LastError = $"{SpawnNotePrefix}: {who}; it is being revised to write the answers in. The stages keep going.";
        spawn.LastErrorAt = now;
        spawn.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// The operator changed answers on the implementation plan: usually ones Forge had
    /// picked because nobody answered in time
    /// (<see cref="OpenQuestionAutoAnswer.FindDuePlanAsync"/>), or their own earlier ones.
    /// The plan was revised, or is being revised, with the earlier answers, so record the
    /// new ones as a gap: the next revision writes them in over the earlier ones, and
    /// <see cref="FinishAsync"/> notifies the stages when it merges. Unlike
    /// <see cref="ReopenForLateAnswersAsync"/> this does not need the plan's last
    /// iteration to have passed, because the change must reach a revision in progress too.
    /// Returns false, changing nothing, when the plan is not revised through gaps or none
    /// of <paramref name="questionRowIds"/> is an answered question on it. Saves the changes.
    /// </summary>
    public static async Task<bool> ReopenForChangedAnswersAsync(
        ProductDbContext db, string spawnId, IReadOnlyCollection<long> questionRowIds, CancellationToken ct)
    {
        var spawn = await db.StorySpawns.FirstOrDefaultAsync(s => s.Id == spawnId, ct);
        if (spawn is null || !RevisedThroughGaps(spawn)) return false;

        var docId = DocWorkItemId(spawnId);
        var ids = questionRowIds.ToList();
        var changed = await db.DeliverableQuestions.AsNoTracking()
            .Where(q => q.WorkItemId == docId && ids.Contains(q.Id) && q.Answer != null && q.Answer != "")
            .ToListAsync(ct);
        if (changed.Count == 0) return false;

        var now = DateTimeOffset.UtcNow;
        var list = string.Join(" ", changed.OrderBy(q => q.ExternalId, StringComparer.OrdinalIgnoreCase).Select(AnswerLine));
        db.OperatorPrompts.Add(new OperatorPromptRow
        {
            WorkstreamId = docId,
            Body = $"THE OPERATOR CHANGED answers the plan already took: {list}\n"
                + "Each one replaces the answer, or the default Forge picked, that an earlier note or the plan records for that "
                + "question. Write it into the plan where the plan depends on it (`# Prerequisites and Decisions` and the stages "
                + "that follow it), and no longer call it a default. Change only what the answers settle, because stages in "
                + "progress follow the revised plan.",
            CreatedAt = now,
            CreatedBy = Author,
        });

        ClearPlanPr(spawn);
        spawn.LastError = $"{SpawnNotePrefix}: you changed {changed.Count} answer(s) on implementation-plan.md; "
            + "it is being revised to write them in. The stages keep going.";
        spawn.LastErrorAt = now;
        spawn.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// One answer as a plan gap states it. An answer Forge picked is marked, so the plan
    /// records it as a default the operator did not choose and can still change.
    /// </summary>
    private static string AnswerLine(DeliverableQuestionRow q) =>
        $"`{q.ExternalId}` ({q.Text}): {q.Answer}."
        + (OpenQuestionAutoAnswer.IsAutoAnswered(q.AnsweredBy)
            ? " (Nobody answered in time, so Forge took this recommended option. Record it in the plan as a default the operator can still change.)"
            : string.Empty);

    /// <summary>
    /// After the revision merged as <paramref name="revisionPrId"/>: dismiss the gaps it
    /// settled, resume the workstreams waiting for the plan, and tell every other active
    /// workstream the plan changed (replacing an earlier notice). Saves the changes; the
    /// caller reconciles the workstreams with the revised plan. Does nothing when no gap
    /// is open.
    ///
    /// <para>The revision settled the gaps recorded up to its passing iteration
    /// (<paramref name="settledThrough"/>; every open gap when null). A gap recorded after
    /// that pass stays open for the next revision, and the stage that reported it keeps
    /// waiting; the others resume now. Holding the merge for it instead let a stream of
    /// new gaps keep every passed revision from merging (harness:DSH-M5, 2026-12-09: a
    /// revision passed at 10:21:32, a gap arrived at 10:21:59, and nine stages stayed
    /// paused).</para>
    ///
    /// <para>With <paramref name="notify"/> false the revision changed nothing (the plan
    /// already settled every gap it read), so no stage is told the plan changed.</para>
    /// </summary>
    public static async Task<FinishResult> FinishAsync(
        ProductDbContext db, string spawnId, string? revisionPrId, CancellationToken ct, DateTimeOffset? settledThrough = null,
        bool notify = true)
    {
        var docId = DocWorkItemId(spawnId);
        var allOpen = await db.OperatorPrompts
            .Where(p => p.WorkstreamId == docId && p.CreatedBy == Author && p.DismissedAt == null)
            .ToListAsync(ct);

        // SQLite cannot compare DateTimeOffset in SQL; a doc has few prompts.
        var open = settledThrough is { } through ? allOpen.Where(p => p.CreatedAt <= through).ToList() : allOpen;
        var pending = allOpen.Except(open).ToList();
        if (open.Count == 0) return new FinishResult(Array.Empty<string>(), Array.Empty<string>());

        var now = DateTimeOffset.UtcNow;
        foreach (var p in open) p.DismissedAt = now;

        var workstreams = await db.Workstreams.Where(w => w.StorySpawnId == spawnId).ToListAsync(ct);
        var waitedForPlan = new List<string>();
        foreach (var w in workstreams.Where(w => w.Status == "paused"
            && w.StallReason is not null
            && w.StallReason.StartsWith(WaitingReasonPrefix, StringComparison.Ordinal)
            && !pending.Any(p => p.Body.StartsWith(GapPrefix(w.Name), StringComparison.Ordinal))))
        {
            w.Status = string.IsNullOrEmpty(w.PausedFromStatus) ? "planning" : ResumeStatus(w.PausedFromStatus);
            w.PausedFromStatus = null;
            w.StallReason = null;
            waitedForPlan.Add(w.Id);
        }

        // A stage stalled on an operator step goes again too, as a Retry would: the
        // revision may carry the operator's answer (harness:DSH-M5, 2026-12-08: a stage
        // waited for a security-review answer the operator gave after the plan merged).
        // Its waiting-operator verdict resumes at the next iteration; a step still undone
        // stalls it again there.
        var waitedForOperator = workstreams
            .Where(w => w.Status == WorkstreamStatuses.Stalled
                && w.StallReason is not null
                && w.StallReason.StartsWith(OperatorWaitReasonPrefix, StringComparison.Ordinal))
            .ToList();
        var waitedForOperatorIds = waitedForOperator.Select(w => w.Id).ToList();
        var waitedForOperatorItems = await db.WorkItems.Where(wi => waitedForOperatorIds.Contains(wi.Id)).ToListAsync(ct);
        foreach (var w in waitedForOperator)
        {
            w.Status = "active";
            w.StallReason = null;
        }

        foreach (var wi in waitedForOperatorItems.Where(wi => wi.ExecutionStatus is not (ExecutionStatuses.Cancelled or ExecutionStatuses.Completed)))
        {
            wi.ExecutionStatus = ExecutionStatuses.Queued;
            wi.UpdatedAt = now;
        }

        var resumed = waitedForPlan.Concat(waitedForOperatorIds).ToList();

        // Active = has work under way that was planned against the old text. A stage not
        // started yet reads the revised plan when it starts. A stage that waited for the
        // operator is told too: what it waited for may be settled in the revised plan.
        var notifiedRows = notify
            ? workstreams
                .Where(w => !waitedForPlan.Contains(w.Id) && w.Status is "active" or "review" or "blocked" or WorkstreamStatuses.Stalled)
                .ToList()
            : new List<WorkstreamRow>();
        var notifiedIds = notifiedRows.Select(w => w.Id).ToList();
        var earlier = await db.OperatorPrompts
            .Where(p => notifiedIds.Contains(p.WorkstreamId) && p.CreatedBy == RevisedAuthor && p.DismissedAt == null)
            .ToListAsync(ct);
        foreach (var p in earlier) p.DismissedAt = now;

        var settled = string.Join(" ", open.Select(p => p.Body.Split('\n')[0]));
        var notice = "PLAN REVISED: implementation-plan.md was revised"
            + (string.IsNullOrEmpty(revisionPrId) ? string.Empty : $" ({revisionPrId})")
            + $" while this stage was in progress, to settle: {Shorten(settled, 1200)} "
            + "Forge merges the updated base branch into this branch at the start of the next iteration and "
            + "rebuilds the brief from the revised stage. Re-read this stage and `# Prerequisites and Decisions` "
            + "in implementation-plan.md and follow the revised plan where it changed what this stage must do.";
        foreach (var w in notifiedRows)
        {
            db.OperatorPrompts.Add(new OperatorPromptRow
            {
                WorkstreamId = w.Id,
                Body = notice,
                CreatedAt = now,
                CreatedBy = RevisedAuthor,
            });
        }

        var spawn = await db.StorySpawns.FirstOrDefaultAsync(s => s.Id == spawnId, ct);
        if (spawn is not null && pending.Count > 0)
        {
            spawn.LastError = $"{SpawnNotePrefix}: the revision{(string.IsNullOrEmpty(revisionPrId) ? string.Empty : $" ({revisionPrId})")} "
                + $"merged; {pending.Count} gap(s) reported after it passed go into the next revision, and only the stages "
                + "that reported them wait.";
            spawn.LastErrorAt = now;
            spawn.UpdatedAt = now;
        }
        else if (spawn?.LastError is not null && spawn.LastError.StartsWith(SpawnNotePrefix, StringComparison.Ordinal))
        {
            spawn.LastError = null;
            spawn.LastErrorAt = null;
            spawn.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return new FinishResult(resumed, notifiedIds);
    }

    /// <summary>
    /// A revision of <paramref name="docKey"/> settled with no change: what is on the base
    /// branch is the doc's last merged PR, so record that PR as the doc's again. With no PR
    /// recorded, a passed doc reads "awaiting PR review" though nothing is left to review
    /// (harness:DSH-M5 implementation-plan.md, 2026-12-10, after PR #677). A later gap
    /// reopens it as after any merged revision. Saves the change; returns the PR recorded,
    /// or null when the branch has no merged PR.
    /// </summary>
    public static async Task<string?> RecordLastMergedPrAsync(
        ProductDbContext db, string spawnId, string docKey, string docBranch, CancellationToken ct)
    {
        var merged = await db.Prs.AsNoTracking()
            .Where(p => p.Branch == docBranch && p.Col == "merged")
            .Select(p => p.Id)
            .ToListAsync(ct);
        var prId = merged.OrderByDescending(PrNumber).ThenByDescending(id => id, StringComparer.Ordinal).FirstOrDefault();
        if (prId is null) return null;

        var spawn = await db.StorySpawns.FirstOrDefaultAsync(s => s.Id == spawnId, ct);
        if (spawn is null) return null;
        var states = PlanDocStateHelpers.GetPlanDocStates(spawn).ToList();
        var idx = states.FindIndex(e => string.Equals(e.Key, docKey, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) states[idx] = states[idx] with { PrId = prId };
        else states.Add(new PlanDocPrEntry(docKey, docBranch, prId));
        PlanDocStateHelpers.SetPlanDocStates(spawn, states);
        spawn.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return prId;
    }

    private static int PrNumber(string prId)
    {
        var hash = prId.LastIndexOf('#');
        return hash >= 0 && int.TryParse(prId.AsSpan(hash + 1), out var n) ? n : -1;
    }

    /// <summary>
    /// Dismiss <paramref name="workItemId"/>'s "plan revised" notices created at or before
    /// <paramref name="seenBy"/>: an iteration whose generator and evaluator both read them
    /// has finished, so they leave later prompts. A notice added after that iteration began
    /// stays for the next one. Returns how many were dismissed.
    /// </summary>
    public static async Task<int> ExpireNoticesAsync(ProductDbContext db, string workItemId, DateTimeOffset seenBy, CancellationToken ct)
    {
        // SQLite cannot compare DateTimeOffset in SQL; a workstream has few notices.
        var notices = (await db.OperatorPrompts
                .Where(p => p.WorkstreamId == workItemId && p.CreatedBy == RevisedAuthor && p.DismissedAt == null)
                .ToListAsync(ct))
            .Where(p => p.CreatedAt <= seenBy)
            .ToList();
        if (notices.Count == 0) return 0;
        var now = DateTimeOffset.UtcNow;
        foreach (var p in notices) p.DismissedAt = now;
        await db.SaveChangesAsync(ct);
        return notices.Count;
    }

    /// <summary>
    /// Clear the implementation plan's PR so the orchestrator drives the doc again. An open
    /// revision PR is found again by its branch, so a gap arriving mid-revision only adds
    /// its directive.
    /// </summary>
    private static void ClearPlanPr(StorySpawnRow spawn)
    {
        var states = PlanDocStateHelpers.GetPlanDocStates(spawn).ToList();
        var idx = states.FindIndex(e => string.Equals(e.Key, "implementation-plan", StringComparison.OrdinalIgnoreCase));
        var reset = new PlanDocPrEntry("implementation-plan", PlanDocStateHelpers.CanonicalDocBranch(spawn.StoryId, "implementation-plan"), PrId: null);
        if (idx >= 0) states[idx] = reset;
        else states.Add(reset);
        PlanDocStateHelpers.SetPlanDocStates(spawn, states);
    }

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..max].TrimEnd() + "…";
}

/// <summary>
/// A plan doc passed with nothing to merge: its branch holds no commit over the base
/// branch, so there is no PR to open (GitHub refuses one). A plan revision whose gaps the
/// plan already settles ends this way (harness:DSH-M5, 2026-12-09: a gap raised from a
/// stale brief, a pass with no change, then "No commits between" on every tick while the
/// stage that raised it stayed paused).
/// </summary>
public sealed class PlanDocUnchangedException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PlanDocUnchangedException"/> class.</summary>
    public PlanDocUnchangedException(string docKey, string docBranch, string baseBranch)
        : base($"plan-{docKey} passed with no change: {docBranch} has no commit over {baseBranch}.")
    {
        this.DocKey = docKey;
        this.DocBranch = docBranch;
    }

    /// <summary>The plan doc's key, e.g. <c>implementation-plan</c>.</summary>
    public string DocKey { get; }

    /// <summary>The doc's branch.</summary>
    public string DocBranch { get; }
}