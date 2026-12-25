// -----------------------------------------------------------------------
// <copyright file="SloppyDetector.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

using System.Text.Json;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 52 — pure detection of "sloppy" deliverable patterns. Called by
/// <see cref="DeliverableLoop"/> immediately after persisting an
/// evaluator-scored row; returns the structured sloppy reason (if any) so
/// the loop can rewrite the deliverable verdict to <c>sloppy</c> and park
/// the work item for the reassignment reconciler.
///
/// <para>Two independent triggers — whichever fires first wins. Both are
/// pure SQL + scalar math; the detector is stateless across calls.</para>
/// </summary>
public static class SloppyDetector
{
    /// <summary>Result of one detection pass.</summary>
    /// <param name="IsSloppy">True when at least one trigger fired.</param>
    /// <param name="Reason">
    /// <see cref="SloppyReasons"/> value when sloppy; null otherwise.
    /// Token cap takes precedence over score plateau on tie (the meter is
    /// monotonically increasing; deterministically the earliest-fired
    /// trigger to be true).
    /// </param>
    /// <param name="BestIter">Iter holding the personal-best score; 0 when score-plateau didn't fire.</param>
    /// <param name="BestScore">Personal-best score; 0 when score-plateau didn't fire.</param>
    /// <param name="TotalTokens">Generator's cumulative input+output tokens since the budget window start.</param>
    public sealed record SloppyCheckResult(
        bool IsSloppy,
        string? Reason,
        int BestIter,
        int BestScore,
        long TotalTokens);

    /// <summary>
    /// Q52.1 — score plateau. A deliverable is sloppy on iter N when N >= 4
    /// AND the personal-best score lies at an iter STRICTLY BEFORE the
    /// trailing-3 window — i.e. no new best was reached in the last 3
    /// iterations.
    ///
    /// <para>Tie-breaking: when multiple iters tie for the max score,
    /// <c>argmax</c> picks the EARLIEST iter. A flat plateau {78, 78, 78, 78}
    /// resolves <c>bestIter=1</c> and the trigger fires at iter 4.</para>
    ///
    /// <para>Pure function over the deliverable scores in 1-indexed iter
    /// order. Caller supplies the scores; the helper does not query the DB.</para>
    /// </summary>
    /// <param name="scoresInOrder">
    /// Scores from iter 1 (index 0) through iter N (index N-1). Must be
    /// length &gt;= 1. Less than 4 returns <c>(false, 0, 0)</c>.
    /// </param>
    public static (bool IsSloppy, int BestIter, int BestScore) CheckScorePlateau(
        IReadOnlyList<int> scoresInOrder)
    {
        if (scoresInOrder is null) throw new ArgumentNullException(nameof(scoresInOrder));
        var n = scoresInOrder.Count;
        if (n < 4) return (false, 0, 0);

        // argmax over the whole chain; ties broken by EARLIEST iter (first
        // strict-greater wins; equal does not displace). This is what
        // makes a flat plateau {78, 78, 78, 78} fire at iter 4 — best stays
        // pinned at iter 1, which is at N-3=1 (just barely BEFORE the
        // trailing-3 window {2,3,4}).
        var best = scoresInOrder[0];
        var bestIter = 1; // 1-indexed
        for (var i = 1; i < n; i++)
        {
            if (scoresInOrder[i] > best)
            {
                best = scoresInOrder[i];
                bestIter = i + 1;
            }
        }

        // Trigger when the peak is at iter <= N - 3, i.e. strictly outside
        // the trailing-3 window {N-2, N-1, N}.
        var sloppy = bestIter <= n - 3;
        return (sloppy, bestIter, best);
    }

    /// <summary>
    /// Phase 61 — pure helper. Returns <c>true</c> when the last
    /// <paramref name="threshold"/> scores in
    /// <paramref name="scoresInOrder"/> are ALL <c>0</c>. Operates on the
    /// trailing window only; earlier non-zero scores do not save the loop
    /// once it bottoms out. Returns <c>false</c> when the chain is shorter
    /// than <paramref name="threshold"/> (cannot fire from iter 1 / 2).
    ///
    /// <para>Pure function — caller supplies the scores in 1-indexed iter
    /// order. Score values are clamped 0..points-elsewhere; here we only
    /// care about the boolean "is this zero?" per slot.</para>
    /// </summary>
    /// <param name="scoresInOrder">
    /// Scores from iter 1 (index 0) through iter N (index N-1).
    /// </param>
    /// <param name="threshold">
    /// Number of trailing zeros required to fire. Defaults to
    /// <see cref="ScoringConstants.SloppyConsecutiveZeroThreshold"/> (3).
    /// </param>
    public static bool CheckConsecutiveScoreZero(
        IReadOnlyList<int> scoresInOrder,
        int threshold = -1)
    {
        if (scoresInOrder is null) throw new ArgumentNullException(nameof(scoresInOrder));
        if (threshold < 0) threshold = ScoringConstants.SloppyConsecutiveZeroThreshold;
        if (threshold <= 0) return false;
        var n = scoresInOrder.Count;
        if (n < threshold) return false;
        for (var i = n - threshold; i < n; i++)
        {
            if (scoresInOrder[i] != 0) return false;
        }

        return true;
    }

    /// <summary>
    /// Phase 90 — pure helper. Returns <c>true</c> when the trailing
    /// <paramref name="windowSize"/> scores in
    /// <paramref name="scoresInOrder"/> are ALL IDENTICAL and ALL
    /// non-zero, AND the chain length is at or above
    /// <paramref name="minIters"/>. Captures the "stuck at score X for
    /// many iters" non-convergence pattern that the disabled Q52.1
    /// plateau trigger was originally meant to catch but did too loosely.
    ///
    /// <para>The window must be entirely <em>non-zero</em> because
    /// trailing zeros are handled by <see cref="CheckConsecutiveScoreZero"/>
    /// (Phase 61) with a tighter threshold (3 vs. 6) — splitting the two
    /// classes lets each trigger be tuned independently.</para>
    ///
    /// <para>Pure function — caller supplies the scores in 1-indexed iter
    /// order. Returns <c>false</c> for chains shorter than
    /// <paramref name="minIters"/> (cannot fire from early iters).</para>
    /// </summary>
    /// <param name="scoresInOrder">
    /// Scores from iter 1 (index 0) through iter N (index N-1).
    /// </param>
    /// <param name="minIters">
    /// Minimum chain length. Defaults to
    /// <see cref="ScoringConstants.SloppyFlatPlateauMinIters"/> (8).
    /// </param>
    /// <param name="windowSize">
    /// Width of the trailing identical-score window. Defaults to
    /// <see cref="ScoringConstants.SloppyFlatPlateauWindow"/> (6).
    /// </param>
    /// <returns>
    /// A tuple of <c>(IsSloppy, PlateauScore, WindowLength)</c>. When
    /// the trigger does not fire <c>PlateauScore=0</c> and
    /// <c>WindowLength=0</c>; on fire they hold the identical score and
    /// the configured window size, useful for telemetry / UI display.
    /// </returns>
    public static (bool IsSloppy, int PlateauScore, int WindowLength) CheckFlatPlateau(
        IReadOnlyList<int> scoresInOrder,
        int minIters = -1,
        int windowSize = -1)
    {
        if (scoresInOrder is null) throw new ArgumentNullException(nameof(scoresInOrder));
        if (minIters < 0) minIters = ScoringConstants.SloppyFlatPlateauMinIters;
        if (windowSize < 0) windowSize = ScoringConstants.SloppyFlatPlateauWindow;
        if (windowSize <= 1) return (false, 0, 0);
        var n = scoresInOrder.Count;
        if (n < minIters) return (false, 0, 0);
        if (n < windowSize) return (false, 0, 0);

        var anchor = scoresInOrder[n - windowSize];
        if (anchor <= 0) return (false, 0, 0);
        for (var i = n - windowSize + 1; i < n; i++)
        {
            if (scoresInOrder[i] != anchor) return (false, 0, 0);
        }

        return (true, anchor, windowSize);
    }

    /// <summary>
    /// Q52.2 — generator token cap. Sums
    /// <c>agent_usage.InputTokens + OutputTokens</c> for the generator
    /// agent's invocations against this work item since
    /// <paramref name="budgetWindowStartUtc"/>. When the sum exceeds
    /// <see cref="ScoringConstants.SloppyGeneratorTokenCap"/>, returns true.
    ///
    /// <para>Generator-only (Q52.2): the evaluator's tokens are bounded by
    /// rubric size and don't bloat. Pre-window usage is excluded so a
    /// reassignment (which resets the window) grants a fresh meter to the
    /// new pair.</para>
    /// </summary>
    public static async Task<(bool IsSloppy, long TotalTokens)> CheckTokenCapAsync(
        ControlDbContext control,
        ProductDbContext db,
        string workItemId,
        string generatorAgentId,
        DateTimeOffset? budgetWindowStartUtc,
        CancellationToken ct)
    {
        if (db is null) throw new ArgumentNullException(nameof(db));
        if (string.IsNullOrEmpty(workItemId)) return (false, 0);
        if (string.IsNullOrEmpty(generatorAgentId)) return (false, 0);

        // Filter materialization to the (taskId, agentId) tuple; the
        // existing AgentUsage index covers AgentId-scoped scans. The
        // generator-side filter also keeps the row count tight even on
        // long chains.
        var rows = await control.AgentUsage.AsNoTracking()
            .Where(u => u.TaskId == workItemId && u.AgentId == generatorAgentId)
            .Select(u => new { u.StartedAt, u.InputTokens, u.OutputTokens })
            .ToListAsync(ct);

        long sum = 0;
        foreach (var r in rows)
        {
            if (budgetWindowStartUtc is DateTimeOffset ws && r.StartedAt < ws) continue;
            sum += r.InputTokens + r.OutputTokens;
        }

        return (sum > ScoringConstants.SloppyGeneratorTokenCap, sum);
    }

    /// <summary>
    /// Combined check. As of 2026-05-13, the original Phase 52 sloppy
    /// triggers (Q52.1 score-plateau and Q52.2 generator-token cap) are
    /// DISABLED at the operator's direction — the cumulative-token meter
    /// doesn't reflect actual context size (the protocol re-reads context
    /// each turn, so cumulative input balloons naturally on long tasks
    /// without indicating runaway behavior), and the broad Q52.1
    /// plateau-against-best signal had too many false positives on
    /// benign single-iter downgrades.
    /// <para>
    /// Phase 61 (2026-05-14) re-enabled a NARROWER trigger:
    /// <see cref="CheckConsecutiveScoreZero"/>. When the last
    /// <see cref="ScoringConstants.SloppyConsecutiveZeroThreshold"/>
    /// deliverable scores are all 0, the deliverable is sloppy with
    /// <see cref="SloppyReasons.ConsecutiveScoreZero"/>. This catches the
    /// "generator can't converge under its turn/context budget"
    /// pattern (Phase 58 synthesized score=0 from terminal SDK failure)
    /// without the false positives of the cumulative-token meter, and
    /// aborts the loop early instead of paying for the full 5-iter / 10-
    /// iter cap chain.
    /// </para>
    /// <para>
    /// Phase 90 (2026-05-27) re-enabled a SECOND narrower trigger:
    /// <see cref="CheckFlatPlateau"/>. When the trailing
    /// <see cref="ScoringConstants.SloppyFlatPlateauWindow"/> deliverable
    /// scores are ALL IDENTICAL and non-zero AND the chain length is at
    /// least <see cref="ScoringConstants.SloppyFlatPlateauMinIters"/>,
    /// the deliverable is sloppy with <see cref="SloppyReasons.FlatPlateau"/>.
    /// Reference: <c>local:HTTP-MEMORY:bounded-trace-primitives-...-stream-
    /// evaluator-e2e</c> (2026-05-27) burned ~$1,080 across 3 reassignments
    /// at flat score 68 before the 40-iter cap fired; Phase 90 would
    /// have caught each attempt at iter 8 for ~$50 ≈ ~$150 total.
    /// </para>
    /// <para>
    /// The helper methods <see cref="CheckTokenCapAsync"/> and
    /// <see cref="CheckScorePlateau"/> remain available — the UI and debug
    /// endpoints still consume them to display "tokens used / cap" ratios
    /// and "personal best" stats. Those two helpers deliberately report
    /// <c>IsSloppy=false</c> regardless. The remaining stall paths also
    /// still apply:
    /// </para>
    /// <list type="bullet">
    ///   <item>Legacy 5-iter cap (<see cref="DeliverableLoop"/> rewrites
    ///   the last deliverable's verdict to <c>sloppy</c> with
    ///   <see cref="SloppyReasons.IterCap"/> when iter exhaustion is
    ///   reached without a pass).</item>
    ///   <item>Phase 51 dollar cap (<c>crew.MaxTaskBudgetUsd</c>) emits
    ///   <c>stalled-budget</c> with auto-resume on cap raise / cooldown
    ///   elapse — the actual economic guardrail.</item>
    ///   <item><see cref="NoProgressException"/>, build-gate failure, and
    ///   evaluator <c>reject</c> verdicts all still mark the workstream
    ///   stalled for operator triage.</item>
    /// </list>
    /// </summary>
    /// <summary>
    /// The trailing scores that belong to the current attempt: the iterations
    /// scored after the operator last answered or dismissed a question, or
    /// steered the work item. Operator input changes what the loop is working
    /// toward, so scores from before it do not make a plateau.
    /// <para>
    /// harness:DSH stage 1.4 (2026-11-20): scores 89 ×3 while the generator waited
    /// on an operator question, then 89 ×3 after the answer while the requested PR
    /// review was pending. The flat-plateau rule counted all six as one stuck run,
    /// marked the loop sloppy one minute after the answer, and the reassignment
    /// discarded a finished, CI-verified implementation.
    /// </para>
    /// </summary>
    /// <param name="db">Product DB holding deliverables, questions and operator prompts.</param>
    /// <param name="workItemId">Work item (workstream) id.</param>
    /// <param name="scoresInOrder">Scores of the loop's chain, oldest first, including the latest iteration.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>All scores when there was no operator input; otherwise the trailing scores scored after it.</returns>
    public static async Task<IReadOnlyList<int>> ScoresSinceOperatorInputAsync(
        ProductDbContext db,
        string workItemId,
        IReadOnlyList<int> scoresInOrder,
        CancellationToken ct)
    {
        // SQLite cannot compare DateTimeOffset in SQL; the per-item sets are small.
        var answeredAt = await db.DeliverableQuestions.AsNoTracking()
            .Where(q => q.WorkItemId == workItemId && q.AnsweredAt != null)
            .Select(q => q.AnsweredAt!.Value)
            .ToListAsync(ct);
        var steeredAt = await db.OperatorPrompts.AsNoTracking()
            .Where(p => p.WorkstreamId == workItemId)
            .Select(p => p.CreatedAt)
            .ToListAsync(ct);
        var inputs = answeredAt.Concat(steeredAt).ToList();
        if (inputs.Count == 0) return scoresInOrder;

        var lastInput = inputs.Max();
        var scoredAt = await db.Deliverables.AsNoTracking()
            .Where(d => d.WorkItemId == workItemId)
            .Select(d => d.CreatedAt)
            .ToListAsync(ct);
        var since = scoredAt.Count(t => t > lastInput);
        return since >= scoresInOrder.Count ? scoresInOrder : scoresInOrder.Skip(scoresInOrder.Count - since).ToList();
    }

    /// <summary>
    /// Transcript kind written when Forge starts to hold an iteration on
    /// background work its generator declared in <c>.forge/waiting.json</c>.
    /// </summary>
    public const string BackgroundHoldKind = "task.waiting.background";

    /// <summary>
    /// The iterations of <paramref name="workItemId"/> that Forge held on
    /// background work the generator declared: one
    /// <see cref="BackgroundHoldKind"/> event each, read by its <c>iter</c>.
    /// </summary>
    /// <param name="db">Product DB holding the transcript.</param>
    /// <param name="workItemId">Work item (workstream) id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The held iteration numbers; empty when none was held.</returns>
    public static async Task<IReadOnlySet<int>> HeldIterationsAsync(
        ProductDbContext db,
        string workItemId,
        CancellationToken ct)
    {
        var payloads = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == workItemId && e.Kind == BackgroundHoldKind)
            .Select(e => e.PayloadJson)
            .ToListAsync(ct);
        var held = new HashSet<int>();
        foreach (var payload in payloads)
        {
            try
            {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("iter", out var iter)
                    && iter.ValueKind == JsonValueKind.Number
                    && iter.TryGetInt32(out var number))
                {
                    held.Add(number);
                }
            }
            catch (JsonException)
            {
                // An unreadable payload names no iteration; that iteration is judged as before.
            }
        }

        return held;
    }

    /// <summary>
    /// The scores that count toward a flat score: every iteration's, except
    /// one Forge held on background work the generator declared and that left
    /// the score where the iteration before had it. Such an iteration waited,
    /// by declaration and under that declaration's limit, so its unchanged
    /// score says nothing about whether the pair is stuck. A held iteration
    /// whose score did move is kept, so leaving held iterations out can
    /// shorten a run of equal scores but never join two runs into one.
    /// <para>
    /// harness:DSH-M5, 2026-12-24: stage 8.2 (Automatic Tool Call Review)
    /// scored 45 and then 89 six times, in iterations 2 to 7, while its last
    /// steps waited for the lane lock other stages held; Forge held iterations
    /// 4 and 6 for 3 h 15 min and 2 h 20 min, and was holding iteration 8.
    /// Scored 89 again, iteration 8 made eight scores with the last six the
    /// same, which ends the pair as flat-plateau, removes the stage's
    /// transcript, reviews and agent memory, and re-queues it. Stage 8.5 was
    /// one score behind it. Stage 3.13 was ended that way at 11:47 AM at
    /// iteration 35 (score 89) with the same steps left, lost 25,193
    /// transcript events and 35 reviews, and then ran 11 iterations in 51
    /// minutes on the crew queue, which holds nothing.
    /// </para>
    /// </summary>
    /// <param name="chain">The loop's iterations and scores, oldest first.</param>
    /// <param name="heldIterations">The iterations Forge held (<see cref="HeldIterationsAsync"/>).</param>
    /// <returns>The scores that count, in order.</returns>
    public static IReadOnlyList<int> ScoresOfWorkedIterations(
        IReadOnlyList<(int Iter, int Score)> chain,
        IReadOnlySet<int> heldIterations)
    {
        var scores = new List<int>(chain.Count);
        for (var i = 0; i < chain.Count; i++)
        {
            var waitedAtTheSameScore = i > 0
                && heldIterations.Contains(chain[i].Iter)
                && chain[i].Score == chain[i - 1].Score;
            if (!waitedAtTheSameScore) scores.Add(chain[i].Score);
        }

        return scores;
    }

    public static async Task<SloppyCheckResult> CheckAsync(
        ControlDbContext control,
        ProductDbContext db,
        string workItemId,
        string generatorAgentId,
        DateTimeOffset? budgetWindowStartUtc,
        IReadOnlyList<int> scoresInOrder,
        CancellationToken ct)
    {
        // Still compute the meters so the result carries display data for
        // any caller that wants the numbers (UI score panel, debug
        // endpoints) — but never flip IsSloppy from Q52.1 / Q52.2.
        var (_, totalTokens) =
            await CheckTokenCapAsync(control, db, workItemId, generatorAgentId, budgetWindowStartUtc, ct);
        var (_, bestIter, bestScore) = CheckScorePlateau(scoresInOrder);

        // Phase 61 — only ACTIVE trigger today. Fires on K trailing zeros.
        if (CheckConsecutiveScoreZero(scoresInOrder))
        {
            return new SloppyCheckResult(
                IsSloppy: true,
                Reason: SloppyReasons.ConsecutiveScoreZero,
                BestIter: bestIter,
                BestScore: bestScore,
                TotalTokens: totalTokens);
        }

        // Phase 90 — flat non-zero plateau. Catches the "stuck at score X
        // for K iters with no improvement" pattern. Strictly narrower than
        // the disabled Q52.1 plateau check: requires K=6 IDENTICAL scores
        // in the trailing window AND chain length >= 8 iters. Fires before
        // the iter-cap so we don't burn the full 40-iter budget.
        var (flatSloppy, _, _) = CheckFlatPlateau(scoresInOrder);
        if (flatSloppy)
        {
            return new SloppyCheckResult(
                IsSloppy: true,
                Reason: SloppyReasons.FlatPlateau,
                BestIter: bestIter,
                BestScore: bestScore,
                TotalTokens: totalTokens);
        }

        return new SloppyCheckResult(false, null, bestIter, bestScore, totalTokens);
    }
}
