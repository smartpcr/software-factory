// -----------------------------------------------------------------------
// <copyright file="ConvergenceAfterOperatorRetryTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Collections.Generic;
using System.Linq;
using Forge.Api.Services;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// After an operator Retry the convergence detector judges only the reviews
/// the retried loop wrote. On harness:DSH-M5 stage 3.9 (2026-12-17) the
/// detector read the whole chain, so the stage was stalled again one
/// iteration after each Retry: its later steps (WSL lane, settlement, final
/// check) could not start before its Windows lane ended, stayed on the
/// evaluator's list, and matched the reviews from before the Retry.
/// </summary>
public class ConvergenceAfterOperatorRetryTests
{
    // Two items that stay open in every review, as the later ordered steps of
    // stage 3.9 did.
    private const string RepeatedItems =
        "Still needs improvement:\n"
        + "- [ ] 1. Complete the WSL step once the Windows lanerun on E has ended, using the wsl ticket and the prescribed outer and inner holds.\n"
        + "- [ ] 2. Complete settlement once each lane's latest record of E is qualifying, checking every commit after E up to the last records commit.\n";

    private static (int Iter, int Score, string Verdict, string Notes) Review(int iter, string notes = RepeatedItems) =>
        (iter, 89, "iterate", notes);

    private static string Recovered(string notes) =>
        notes + "\n\n" + WorkstreamRecovery.RecoveryNotePrefix
        + "operator) — verdict demoted from 'stalled-no-convergence' to 'iterate'.";

    [Fact]
    public void WholeChainCounts_WhenTheOperatorNeverRecovered()
    {
        var chain = Enumerable.Range(1, 5).Select(i => Review(i)).ToList();

        var since = DeliverableLoop.ReviewsSinceOperatorRecovery(chain);

        Assert.Equal(chain, since);
    }

    [Fact]
    public void OnlyReviewsAfterTheLatestRecoveryCount()
    {
        var chain = new List<(int, int, string, string)>
        {
            Review(1),
            Review(2, Recovered(RepeatedItems)),
            Review(3),
            Review(4, Recovered(RepeatedItems)),
            Review(5),
            Review(6),
        };

        var since = DeliverableLoop.ReviewsSinceOperatorRecovery(chain);

        Assert.Equal(new[] { 5, 6 }, since.Select(r => r.Iter));
    }

    [Fact]
    public void NoReviewCounts_RightAfterTheRecovery()
    {
        var chain = new List<(int, int, string, string)>
        {
            Review(1),
            Review(2),
            Review(3, Recovered(RepeatedItems)),
        };

        Assert.Empty(DeliverableLoop.ReviewsSinceOperatorRecovery(chain));
    }

    [Fact]
    public void AReviewThatOnlyQuotesTheWords_IsNotARecovery()
    {
        var quoting = RepeatedItems
            + "- [ ] 3. The summary still says " + WorkstreamRecovery.RecoveryNotePrefix
            + "operator) happened twice; it happened once.\n";
        var chain = new List<(int, int, string, string)> { Review(1), Review(2, quoting), Review(3) };

        Assert.Equal(3, DeliverableLoop.ReviewsSinceOperatorRecovery(chain).Count);
    }

    [Fact]
    public void ARetriedLoop_IsNotStoppedOnTheReviewsFromBeforeTheRetry()
    {
        // Iterations 37-40 repeat the items at a flat score and the loop is
        // stalled; the operator retries; iteration 41 still lists the items.
        var chain = new List<(int, int, string, string)>
        {
            Review(37),
            Review(38),
            Review(39),
            Review(40, Recovered(RepeatedItems)),
            Review(41),
        };

        var (loopingOnWholeChain, _) = DeliverableLoop.DetectConvergenceLoop(chain);
        var since = DeliverableLoop.ReviewsSinceOperatorRecovery(chain);

        Assert.True(loopingOnWholeChain, "the whole chain is what stopped stage 3.9 one iteration after its Retry");
        Assert.Single(since);
        Assert.True(since.Count < 4, "the loop runs the detector only on four or more reviews");
    }

    [Fact]
    public void ARetriedLoop_IsStoppedAgainAfterFourReviewsOfItsOwnThatRepeat()
    {
        var chain = new List<(int, int, string, string)>
        {
            Review(39),
            Review(40, Recovered(RepeatedItems)),
            Review(41),
            Review(42),
            Review(43),
            Review(44),
        };

        var since = DeliverableLoop.ReviewsSinceOperatorRecovery(chain);
        var (looping, recurring) = DeliverableLoop.DetectConvergenceLoop(since);

        Assert.Equal(4, since.Count);
        Assert.True(looping, "four flat reviews after the Retry that repeat the same items are a loop again");
        Assert.Equal(2, recurring.Count);
    }
}