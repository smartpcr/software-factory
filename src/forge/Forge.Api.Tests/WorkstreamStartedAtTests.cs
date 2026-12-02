// -----------------------------------------------------------------------
// <copyright file="WorkstreamStartedAtTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Endpoints;
using Xunit;

/// <summary>
/// The phase-board card's START time comes from
/// <see cref="StoriesEndpoints.ResolveWorkstreamStartedAt"/>. It used to be the
/// earliest deliverable's time, which is when iteration 1 finished, not when the
/// agent started (harness:DSH-VET-BASE 2.2-e2e: started 22:12, card said 22:38).
/// </summary>
public sealed class WorkstreamStartedAtTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Run_Start_Is_The_Pair_Start_Not_The_End_Of_Iteration_One()
    {
        var started = StoriesEndpoints.ResolveWorkstreamStartedAt(
            new[] { T0.AddMinutes(12) },
            earliestDeliverableAt: T0.AddMinutes(38));

        Assert.Equal(T0.AddMinutes(12), started);
    }

    [Fact]
    public void After_A_Sloppy_Reassignment_The_New_Pair_Start_Is_Used()
    {
        // Pairs 1-3 kept their rows; their deliverables were wiped, so the
        // earliest remaining deliverable belongs to pair 4.
        var pairs = new[] { T0.AddHours(-4), T0.AddHours(-2), T0.AddMinutes(-30), T0.AddMinutes(12) };

        var started = StoriesEndpoints.ResolveWorkstreamStartedAt(pairs, T0.AddMinutes(38));

        Assert.Equal(T0.AddMinutes(12), started);
    }

    [Fact]
    public void A_Resume_After_A_Restart_Keeps_The_Original_Start()
    {
        // A restart opened pair 2 mid-chain without wiping; iteration 1 is still pair 1's.
        var pairs = new[] { T0, T0.AddHours(2) };

        var started = StoriesEndpoints.ResolveWorkstreamStartedAt(pairs, T0.AddMinutes(25));

        Assert.Equal(T0, started);
    }

    [Fact]
    public void While_Iteration_One_Runs_The_Current_Pair_Start_Is_Shown()
    {
        var started = StoriesEndpoints.ResolveWorkstreamStartedAt(
            new[] { T0.AddHours(-3), T0.AddMinutes(12) },
            earliestDeliverableAt: null);

        Assert.Equal(T0.AddMinutes(12), started);
    }

    [Fact]
    public void Without_Pair_Rows_The_Earliest_Deliverable_Is_The_Fallback()
    {
        Assert.Equal(T0, StoriesEndpoints.ResolveWorkstreamStartedAt(null, T0));
        Assert.Equal(T0, StoriesEndpoints.ResolveWorkstreamStartedAt(Array.Empty<DateTimeOffset>(), T0));
        Assert.Equal(T0, StoriesEndpoints.ResolveWorkstreamStartedAt(new[] { T0.AddMinutes(5) }, T0));
        Assert.Null(StoriesEndpoints.ResolveWorkstreamStartedAt(null, null));
    }
}