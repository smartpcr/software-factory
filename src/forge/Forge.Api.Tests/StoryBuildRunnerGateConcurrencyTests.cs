// -----------------------------------------------------------------------
// <copyright file="StoryBuildRunnerGateConcurrencyTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// How many gates <see cref="StoryBuildRunner"/> runs at once. Each gate uses
/// every core, so the default stays small (harness:DSH-M5, 2026-12-13: 16 gates
/// started together on a 32-core machine and all timed out at 20 minutes).
/// </summary>
public class StoryBuildRunnerGateConcurrencyTests
{
    [Theory]
    [InlineData(32, 4)]
    [InlineData(64, 4)]
    [InlineData(16, 2)]
    [InlineData(4, 2)]
    [InlineData(1, 2)]
    public void Default_Is_One_Gate_Per_Eight_Cores_Between_Two_And_Four(int cores, int expected)
    {
        Assert.Equal(expected, StoryBuildRunner.ResolveGateConcurrency(null, cores));
        Assert.Equal(expected, StoryBuildRunner.ResolveGateConcurrency(string.Empty, cores));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("12", 12)]
    public void The_Environment_Value_Overrides_The_Default(string value, int expected)
    {
        Assert.Equal(expected, StoryBuildRunner.ResolveGateConcurrency(value, 32));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("many")]
    public void An_Unusable_Environment_Value_Falls_Back_To_The_Default(string value)
    {
        Assert.Equal(4, StoryBuildRunner.ResolveGateConcurrency(value, 32));
    }
}