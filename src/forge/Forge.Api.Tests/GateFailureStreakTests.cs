// -----------------------------------------------------------------------
// <copyright file="GateFailureStreakTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Linq;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// Which per-iteration gate failures stop a stage. Regression for harness:DSH-M5
/// stage 4.2 (2026-12-14): two red test gates and then one red vet gate stalled
/// the stage as three failed iterations of the build gate.
/// </summary>
public sealed class GateFailureStreakTests
{
    private const int Threshold = 3;

    [Fact]
    public void One_Build_Failure_After_Two_Test_Failures_Does_Not_Stop_The_Stage()
    {
        Assert.Equal(1, After("test", "test", "build"));
        Assert.True(After("test", "test", "build") < Threshold);
    }

    [Fact]
    public void Three_Build_Or_Quality_Failures_In_A_Row_Stop_The_Stage()
    {
        Assert.Equal(Threshold, After("build", "build", "build"));
        Assert.Equal(Threshold, After("build", "quality", "build"));
    }

    [Fact]
    public void A_Test_Failure_Means_Build_And_Quality_Passed_So_It_Ends_The_Run()
    {
        Assert.Equal(0, After("build", "build", "test"));
        Assert.Equal(2, After("build", "build", "test", "build", "quality"));
    }

    [Fact]
    public void Test_Failures_Alone_Never_Stop_The_Stage()
    {
        Assert.Equal(0, After(Enumerable.Repeat("test", 20).ToArray()));
        Assert.False(GateFailureStreak.StopsTheStage("test"));
        Assert.True(GateFailureStreak.StopsTheStage("build"));
        Assert.True(GateFailureStreak.StopsTheStage("quality"));
    }

    private static int After(params string[] failedStages) =>
        failedStages.Aggregate(0, GateFailureStreak.Next);
}