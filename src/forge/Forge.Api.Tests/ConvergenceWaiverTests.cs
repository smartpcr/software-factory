// -----------------------------------------------------------------------
// <copyright file="ConvergenceWaiverTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api;
using Forge.Api.Persistence;
using Forge.Api.Services;
using Forge.Api.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Items that repeat on the evaluator's list are not a convergence loop while
/// the stage waits on background work it declared, or while an implementation
/// stage is still working down its list. On harness:DSH-M5 (2026-12-17 to
/// 2026-12-21) fourteen stages were stalled `no-convergence` with a Windows
/// lane run, a WSL lane run and a records filing as their last steps: those
/// steps stayed on every review, at a flat 89, while the stage queued for the
/// one Windows lane or finished the steps before them.
/// </summary>
public class ConvergenceWaiverTests
{
    private const string Fence = "```";

    // The last steps of stage 3.13, as its reviews listed them in iterations
    // 34 to 36: they cannot start before the steps ahead of them end.
    private const string LaterSteps =
        "- [ ] Obtain qualifying Windows evidence on the confirmed replacement E through the wrapper and temporary-directory checks, using the fresh launcher, zero-wait ticket and 400-minute hold.\n"
        + "- [ ] After the Windows qualifying mark, obtain qualifying WSL evidence on the same E, including the prescribed temporary directory, 240/235-minute holds and successful rehearsal.\n"
        + "- [ ] Complete the records-only filing and failure settlement, using only the final E's qualifying records.\n";

    private const string CorrectSummary =
        "- [ ] Correct the pull request's Lanes summary stating that Windows used 2 of 3 attempts; the plan's facts state 3 of 3.\n";

    private const string RecordRepairHash =
        "- [ ] Replace the pending repair hash in the Main repairs entry with the commit that shortened the browser preflight timeout.\n";

    private const string CheckEvidenceCommit =
        "- [ ] Complete the separate evidence commit check and record the candidate as provisional with no harness-gate section.\n";

    private const string ClassifyLogCommits =
        "- [ ] Explicitly classify the three gate-log commits by their rule; their historical entries still use the former descriptions.\n";

    // Stage 3.16 in iterations 19 and 20: the same first step, reworded.
    private const string RetryWindowsA =
        "- [ ] Retry Windows attempt 2 on aa05b1dd with ticket aa05b1d-win and the 240-minute hold. The latest holder has ended; preserve existing refusal and attempt counts.\n";

    private const string RetryWindowsB =
        "- [ ] Retry Windows attempt 2 on aa05b1dd using ticket aa05b1d-win and the 240-minute hold. Preserve the three held refusals and existing span; apply the refusal bound if a subsequent refusal reaches it.\n";

    private static (int Iter, int Score, string Verdict, string Notes) Review(int iter, string items) =>
        (iter, 89, "iterate", "Still needs improvement:\n" + items);

    private static string EvalJson(int score, string notes) =>
        Fence + "json\n" + JsonSerializer.Serialize(new { score, notes }) + "\n" + Fence;

    [Fact]
    public void AStageThatClosesItsFirstItemEachReview_IsNotLooping()
    {
        var chain = new List<(int, int, string, string)>
        {
            Review(33, CorrectSummary + LaterSteps),
            Review(34, RecordRepairHash + LaterSteps),
            Review(35, CheckEvidenceCommit + LaterSteps),
            Review(36, ClassifyLogCommits + LaterSteps),
        };

        var (recurs, recurring) = DeliverableLoop.DetectConvergenceLoop(chain);

        Assert.True(recurs, "the later steps repeat at a flat score, which is what stalled stage 3.13 at iteration 36");
        Assert.Equal(3, recurring.Count);
        Assert.True(DeliverableLoop.LeadItemMoved(chain));
        Assert.Equal(
            DeliverableLoop.WaiverLeadItemMoved,
            DeliverableLoop.ConvergenceWaiver(chain, heldOnBackgroundWork: false, orderedSteps: true));
    }

    [Fact]
    public void ADocumentRevision_IsStillStopped_WhenItsFirstItemIsNew()
    {
        // A document revision answers every listed item each iteration, so the
        // items behind a new first one were tried and stayed open.
        var chain = new List<(int, int, string, string)>
        {
            Review(33, CorrectSummary + LaterSteps),
            Review(34, RecordRepairHash + LaterSteps),
            Review(35, CheckEvidenceCommit + LaterSteps),
            Review(36, ClassifyLogCommits + LaterSteps),
        };

        Assert.Null(DeliverableLoop.ConvergenceWaiver(chain, heldOnBackgroundWork: false, orderedSteps: false));
    }

    [Fact]
    public void AListThatOnlyRepeats_IsALoop()
    {
        var chain = Enumerable.Range(1, 4).Select(i => Review(i, RetryWindowsA + LaterSteps)).ToList();

        var (recurs, _) = DeliverableLoop.DetectConvergenceLoop(chain);

        Assert.True(recurs);
        Assert.False(DeliverableLoop.LeadItemMoved(chain));
        Assert.Null(DeliverableLoop.ConvergenceWaiver(chain, heldOnBackgroundWork: false, orderedSteps: true));
    }

    [Fact]
    public void AFirstItemTheEvaluatorOnlyReworded_HasNotMoved()
    {
        var chain = new List<(int, int, string, string)>
        {
            Review(17, RetryWindowsA + LaterSteps),
            Review(18, RetryWindowsB + LaterSteps),
            Review(19, RetryWindowsA + LaterSteps),
            Review(20, RetryWindowsB + LaterSteps),
        };

        Assert.False(DeliverableLoop.LeadItemMoved(chain));
    }

    [Fact]
    public void AListThatShrinksFromTheTop_HasMoved_ThoughItsFirstItemWasListedBefore()
    {
        // Stage 5.11 at iteration 43: the step ahead of the Windows lane was
        // closed in iteration 42, so the lane step now leads the list it was
        // already on.
        var chain = new List<(int, int, string, string)>
        {
            Review(40, CorrectSummary + RecordRepairHash + CheckEvidenceCommit + LaterSteps),
            Review(41, RecordRepairHash + CheckEvidenceCommit + LaterSteps),
            Review(42, CheckEvidenceCommit + LaterSteps),
            Review(43, LaterSteps),
        };

        var (recurs, _) = DeliverableLoop.DetectConvergenceLoop(chain);

        Assert.True(recurs);
        Assert.True(DeliverableLoop.LeadItemMoved(chain));
    }

    [Fact]
    public void TheIterationAfterTheListStopsShrinking_IsALoopAgain()
    {
        var chain = new List<(int, int, string, string)>
        {
            Review(41, RecordRepairHash + CheckEvidenceCommit + LaterSteps),
            Review(42, CheckEvidenceCommit + LaterSteps),
            Review(43, LaterSteps),
            Review(44, LaterSteps),
        };

        Assert.False(DeliverableLoop.LeadItemMoved(chain));
        Assert.Null(DeliverableLoop.ConvergenceWaiver(chain, heldOnBackgroundWork: false, orderedSteps: true));
    }

    [Fact]
    public void AReviewWithoutAList_HasNotMoved()
    {
        var chain = new List<(int, int, string, string)>
        {
            Review(1, RetryWindowsA + LaterSteps),
            Review(2, RetryWindowsA + LaterSteps),
            Review(3, RetryWindowsA + LaterSteps),
            (4, 89, "iterate", "The stage still lacks its Windows lane record and its WSL lane record, and the filing waits for both."),
        };

        Assert.False(DeliverableLoop.LeadItemMoved(chain));
    }

    [Fact]
    public void AnIterationForgeHeldOnDeclaredWork_IsNotJudged()
    {
        var chain = Enumerable.Range(1, 4).Select(i => Review(i, RetryWindowsA + LaterSteps)).ToList();

        Assert.Equal(
            DeliverableLoop.WaiverBackgroundWait,
            DeliverableLoop.ConvergenceWaiver(chain, heldOnBackgroundWork: true, orderedSteps: true));
    }

    [Fact]
    public async Task TheLoop_StallsARepeatingList_UnlessForgeHeldTheIterationOnDeclaredWork()
    {
        var stalled = await RunRepeatingLoopAsync("wi-waiver-none", heldFromIteration: int.MaxValue);
        var waiting = await RunRepeatingLoopAsync("wi-waiver-held", heldFromIteration: 4);

        Assert.Equal("stalled-no-convergence", stalled.FinalVerdict);
        Assert.Equal(4, stalled.Iterations);
        Assert.NotEqual("stalled-no-convergence", waiting.FinalVerdict);
    }

    private static async Task<DeliverableLoopResult> RunRepeatingLoopAsync(string workItemId, int heldFromIteration)
    {
        var f = new ForgeWebApplicationFactory();
        try
        {
            using (f.CreateClient())
            {
                // Boots the host so its services exist.
            }

            using var scope = f.Services.CreateScope();
            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            db.WorkItems.Add(new WorkItemRow
            {
                Id = workItemId,
                Type = "step",
                State = "active",
                Title = "T",
                ExecutionStatus = ExecutionStatuses.Idle,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await control.SaveChangesAsync();
            await db.SaveChangesAsync();

            var loop = new DeliverableLoop(control, db);
            var iters = 0;
            var notes = "Still needs improvement:\n" + RetryWindowsA + LaterSteps;
            var request = new DeliverableLoopRequest(
                workItemId, "crew-x", "gen-1", "eval-1",
                Generator: (_, _, _) =>
                {
                    iters++;
                    return Task.FromResult(new GeneratorRunOutput(
                        "queued for the lane", 0.1m, HeldOnBackgroundWork: iters >= heldFromIteration));
                },
                Evaluator: (_, _, _) => Task.FromResult(new EvaluatorRunOutput(EvalJson(89, notes), 0.2m)),
                MaxIterations: 4,
                OnIterationCommit: (_, _, _) => Task.FromResult<IterCommitInfo?>(new IterCommitInfo(
                    CommitSha: "abc123",
                    CommitMessage: "iter",
                    FilesAdded: 1,
                    FilesModified: 0,
                    FilesDeleted: 0)),
                PlanGapsInsteadOfQuestions: true);

            return await loop.RunAsync(request, CancellationToken.None);
        }
        finally
        {
            f.Dispose();
        }
    }
}