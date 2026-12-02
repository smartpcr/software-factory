// -----------------------------------------------------------------------
// <copyright file="OpenQuestionAutoAnswer.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Which open questions are overdue for an automatic answer, and which option
/// that answer is. Used by <see cref="OpenQuestionAutoAnswerReconciler"/>, the
/// questions endpoint (to show when a question will be auto-answered) and the
/// prompt builder (to tell the agent an answer was a default).
/// </summary>
public static class OpenQuestionAutoAnswer
{
    /// <summary><see cref="DeliverableQuestionRow.AnsweredBy"/> of an answer Forge picked because the operator did not answer in time.</summary>
    public const string Actor = "forge:auto-answer";

    /// <summary>Chat/action receipt name for an automatic answer.</summary>
    public const string ReceiptAction = "question.auto-answer";

    /// <summary>Basis values recorded with each pick, in order of preference.</summary>
    public const string BasisRecommended = "recommended";
    public const string BasisBestJudgment = "best-judgment";
    public const string BasisFirstOption = "first-option";

    /// <summary>Stall reason of a workstream stalled on unanswered questions (matches OpenQuestionService's unstall check).</summary>
    internal const string StalledQuestionsReasonPrefix = "Evaluator terminal verdict 'stalled-questions'";

    // A List, not an array: EF cannot translate Contains on an array under C# 14 (it binds to the span overload).
    private static readonly List<string> LiveWorkItemStatuses = new()
    {
        ExecutionStatuses.Queued, ExecutionStatuses.Live, ExecutionStatuses.AwaitingAnswers,
    };

    /// <summary>True when <paramref name="answeredBy"/> marks an automatic answer.</summary>
    public static bool IsAutoAnswered(string? answeredBy) => string.Equals(answeredBy, Actor, StringComparison.Ordinal);

    /// <summary>
    /// The option to pick for a question nobody answered: the agent's recommended
    /// option, else "proceed with your best judgment", else the first option that is
    /// not "defer", else the first option. Options that park the workstream are never
    /// picked, because the point of the automatic answer is to let the work continue.
    /// Null when the question has no option that can be picked.
    /// </summary>
    /// <param name="rows">Every row of one question id on one work item (any order).</param>
    public static AutoAnswerPick? PickDefault(IReadOnlyCollection<DeliverableQuestionRow> rows)
    {
        if (rows.Count == 0) return null;
        var newestFirst = rows.OrderByDescending(q => q.Iter).ThenByDescending(q => q.Id).ToList();
        var choices = QuestionOptions.ParseChoices(newestFirst[0].ChoicesJson);
        if (choices.Count == 0) return null;

        // The explanation (recommendation, park choices) can be back-filled on any row.
        var explanation = newestFirst.Select(q => q.ExplanationJson).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
        var parks = QuestionOptions.ParkChoices(explanation);
        var usable = choices
            .Where(c => !string.IsNullOrWhiteSpace(c) && !parks.Any(p => Same(p, c)))
            .ToList();
        if (usable.Count == 0) return null;

        var recommendation = DeliverableLoop.TryGetRecommendation(explanation);
        if (!string.IsNullOrWhiteSpace(recommendation)
            && usable.FirstOrDefault(c => Same(c, recommendation)) is { } recommended)
        {
            return new AutoAnswerPick(recommended, BasisRecommended);
        }

        if (usable.FirstOrDefault(c => Same(c, QuestionOptions.BestJudgmentChoice)) is { } bestJudgment)
        {
            return new AutoAnswerPick(bestJudgment, BasisBestJudgment);
        }

        return new AutoAnswerPick(usable.FirstOrDefault(c => !Same(c, QuestionOptions.DeferChoice)) ?? usable[0], BasisFirstOption);
    }

    /// <summary>When the question was first asked: the earliest row of its id.</summary>
    public static DateTimeOffset FirstAskedAt(IEnumerable<DeliverableQuestionRow> rows) => rows.Min(q => q.CreatedAt);

    /// <summary>
    /// Unanswered questions on running work whose wait has reached
    /// <paramref name="timeout"/>, with the option to pick for each. A question id
    /// counts as unanswered only when no row of it has an answer (agents re-ask
    /// every iteration). Work counts as running when it is an <c>active</c>
    /// workstream, or a plain work item that is queued, live or awaiting answers.
    /// Plan-doc questions are left to the operator.
    /// </summary>
    public static async Task<IReadOnlyList<DueAutoAnswer>> FindDueAsync(
        ProductDbContext db, DateTimeOffset now, TimeSpan timeout, CancellationToken ct)
    {
        var waiting = await db.DeliverableQuestions.AsNoTracking()
            .Where(q => (q.Answer == null || q.Answer == string.Empty) && !q.WorkItemId.StartsWith("plan-doc:"))
            .Select(q => q.WorkItemId)
            .Distinct()
            .ToListAsync(ct);
        if (waiting.Count == 0) return Array.Empty<DueAutoAnswer>();

        var live = await LiveWorkItemIdsAsync(db, waiting, ct);
        if (live.Count == 0) return Array.Empty<DueAutoAnswer>();

        var rows = await db.DeliverableQuestions.AsNoTracking()
            .Where(q => live.Contains(q.WorkItemId))
            .ToListAsync(ct);
        var due = new List<DueAutoAnswer>();
        foreach (var group in rows.GroupBy(q => (q.WorkItemId, Id: q.ExternalId.ToLowerInvariant())))
        {
            var all = group.ToList();
            if (all.Any(q => !string.IsNullOrEmpty(q.Answer))) continue;
            var firstAsked = FirstAskedAt(all);
            if (now - firstAsked < timeout) continue;
            if (PickDefault(all) is not { } pick) continue;
            var latest = all.OrderByDescending(q => q.Iter).ThenByDescending(q => q.Id).First();
            due.Add(new DueAutoAnswer(group.Key.WorkItemId, latest.ExternalId, latest.Id, pick.Choice, pick.Basis, firstAsked, latest.Text));
        }

        return due;
    }

    /// <summary>The subset of <paramref name="workItemIds"/> that is running work (see <see cref="FindDueAsync"/>).</summary>
    public static async Task<HashSet<string>> LiveWorkItemIdsAsync(ProductDbContext db, IReadOnlyCollection<string> workItemIds, CancellationToken ct)
    {
        var workstreams = await db.Workstreams.AsNoTracking()
            .Where(w => workItemIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Status, w.StallReason })
            .ToListAsync(ct);

        // A workstream stalled only because its questions went unanswered is waiting
        // on them too; answering resumes it (OpenQuestionService.TryUnparkAndResumeAsync).
        var live = workstreams
            .Where(w => w.Status == "active"
                || (w.Status == "stalled" && w.StallReason != null && w.StallReason.StartsWith(StalledQuestionsReasonPrefix, StringComparison.Ordinal)))
            .Select(w => w.Id)
            .ToHashSet(StringComparer.Ordinal);

        var bare = workItemIds.Except(workstreams.Select(w => w.Id), StringComparer.Ordinal).ToList();
        if (bare.Count > 0)
        {
            live.UnionWith(await db.WorkItems.AsNoTracking()
                .Where(w => bare.Contains(w.Id) && LiveWorkItemStatuses.Contains(w.ExecutionStatus))
                .Select(w => w.Id)
                .ToListAsync(ct));
        }

        return live;
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>The option picked for an unanswered question and why it was chosen.</summary>
public sealed record AutoAnswerPick(string Choice, string Basis);

/// <summary>An overdue question and the option to answer it with. <paramref name="Revision"/> is the latest row's id.</summary>
public sealed record DueAutoAnswer(string WorkItemId, string ExternalId, long Revision, string Choice, string Basis, DateTimeOffset FirstAskedAt, string Text = "");