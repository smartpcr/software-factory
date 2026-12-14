// -----------------------------------------------------------------------
// <copyright file="GateFailureStreak.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;

/// <summary>
/// Which per-iteration gate failures count toward stopping a stage.
///
/// <para>The gate chain runs build, then quality, then test, and reports the first
/// that fails. A red test gate never stops a stage: the loop keeps iterating and no
/// pass is accepted while it is red. A red build or quality gate stops the stage
/// when it has failed in three iterations in a row.</para>
///
/// <para>The loop counted every red iteration in one number and compared that
/// number when a build gate failed. harness:DSH-M5 stage 4.2, 2026-12-14: the test
/// gate failed in iterations 6 and 7 (one of the tests fails on the base branch),
/// the vet gate failed once in iteration 8, and the stage stalled with "Gate failed
/// (build): 3 consecutive failed iterations".</para>
/// </summary>
public static class GateFailureStreak
{
    /// <summary>True for a build or quality failure; false for a test failure.</summary>
    public static bool StopsTheStage(string? stage) =>
        !string.Equals(stage, "test", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The build and quality failures in a row after a failure of
    /// <paramref name="failedStage"/>. A test failure means build and quality passed
    /// in that iteration, so it returns 0.
    /// </summary>
    public static int Next(int current, string? failedStage) =>
        StopsTheStage(failedStage) ? Math.Max(0, current) + 1 : 0;

    /// <summary>
    /// The iterations in a row whose test gate was stopped at its time limit, after
    /// an iteration whose chain failed at <paramref name="failedStage"/>. A test gate
    /// that finished (red or green), or did not run because build or quality failed,
    /// ends the run of them.
    ///
    /// <para>A timed-out test gate stopped the stage at once, before the engineer was
    /// told. hci:HUB-E2E-PORT stage 7.4-e2e, 2026-12-14: told of the same timeout
    /// after a pass, the engineer made a 37-minute suite run in under 5 minutes in one
    /// iteration. A timeout now goes to the engineer like any red test gate, and
    /// stops the stage only after this many iterations in a row.</para>
    /// </summary>
    public static int NextTestTimeouts(int current, string? failedStage, bool timedOut) =>
        !StopsTheStage(failedStage) && timedOut ? Math.Max(0, current) + 1 : 0;
}