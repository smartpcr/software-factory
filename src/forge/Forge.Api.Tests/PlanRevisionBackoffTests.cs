// -----------------------------------------------------------------------
// <copyright file="PlanRevisionBackoffTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// A plan revision whose generator keeps failing before it can work waits between
/// attempts (harness:IMPLEMENT-E2E-USING-, 2026-12-10: 105 failed calls in 87
/// minutes used up iterations 31 to 135).
/// </summary>
public sealed class PlanRevisionBackoffTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NoHold_WhenTheLatestRunDidNotFail()
    {
        var rows = new List<DeliverableRow>
        {
            Failure(31, T0),
            Row(32, "pass", T0.AddMinutes(5)),
        };

        var (failures, retryAt, _) = PlanRevisionBackoff.Compute(rows);

        Assert.Equal(0, failures);
        Assert.Null(retryAt);
    }

    [Fact]
    public void NoHold_WithoutDeliverables()
    {
        var (failures, retryAt, _) = PlanRevisionBackoff.Compute(new List<DeliverableRow>());

        Assert.Equal(0, failures);
        Assert.Null(retryAt);
    }

    [Fact]
    public void OneFailure_WaitsOneMinuteFromIt()
    {
        var rows = new List<DeliverableRow> { Row(30, "pass", T0.AddMinutes(-60)), Failure(31, T0) };

        var (failures, retryAt, reason) = PlanRevisionBackoff.Compute(rows);

        Assert.Equal(1, failures);
        Assert.Equal(T0.AddMinutes(1), retryAt);
        Assert.Equal("Model \"claude-opus-5.5\" is not available.", reason);
    }

    [Fact]
    public void FailuresInARow_DoubleTheWait_FromTheLatestFailure()
    {
        var rows = new List<DeliverableRow>
        {
            Row(30, "pass", T0.AddMinutes(-60)),
            Failure(31, T0),
            Failure(32, T0.AddMinutes(1)),
            Failure(33, T0.AddMinutes(3)),
        };

        var (failures, retryAt, _) = PlanRevisionBackoff.Compute(rows);

        Assert.Equal(3, failures);
        Assert.Equal(T0.AddMinutes(3 + 4), retryAt);
    }

    [Fact]
    public void Wait_StopsGrowingAtThirtyMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(16), PlanRevisionBackoff.DelayAfter(5));
        Assert.Equal(TimeSpan.FromMinutes(30), PlanRevisionBackoff.DelayAfter(6));
        Assert.Equal(TimeSpan.FromMinutes(30), PlanRevisionBackoff.DelayAfter(105));
    }

    [Fact]
    public void TransientFailures_AndOrdinaryStalls_DoNotHold()
    {
        // A transient failure iterates (the loop retries it itself), and a stall the
        // evaluator decided is not a generator failure.
        var transient = Failure(31, T0);
        transient.Verdict = "iterate";
        var judged = Row(32, "stalled", T0.AddMinutes(1));

        Assert.Null(PlanRevisionBackoff.Compute(new[] { transient }).RetryAt);
        Assert.Null(PlanRevisionBackoff.Compute(new[] { Failure(30, T0.AddMinutes(-1)), judged }).RetryAt);
    }

    [Fact]
    public void HoldNote_NamesTheRetryTime_SoItIsStableAcrossTicks()
    {
        var note = PlanRevisionBackoff.HoldNote(3, T0.AddMinutes(7), new string('x', 400));

        Assert.StartsWith(PlanGaps.SpawnNotePrefix + ": ", note);
        Assert.Contains("failed 3 time(s) in a row", note);
        Assert.Contains("next attempt at " + T0.AddMinutes(7).ToLocalTime().ToString("h:mm tt"), note);
        Assert.Contains(new string('x', 300) + "...", note);
        Assert.DoesNotContain(new string('x', 301), note);
        Assert.Equal(note, PlanRevisionBackoff.HoldNote(3, T0.AddMinutes(7), new string('x', 400)));
    }

    private static DeliverableRow Failure(int iter, DateTimeOffset at)
    {
        var row = Row(iter, "stalled", at);
        row.FailureKind = "generator-model-unavailable";
        row.FailureReason = "Model \"claude-opus-5.5\" is not available.";
        return row;
    }

    private static DeliverableRow Row(int iter, string verdict, DateTimeOffset at) => new()
    {
        WorkItemId = "plan-doc:spawn-x:implementation-plan.md",
        CrewId = "crew-arch",
        Iter = iter,
        Verdict = verdict,
        CreatedAt = at,
    };
}