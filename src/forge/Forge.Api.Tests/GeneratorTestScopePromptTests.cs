// -----------------------------------------------------------------------
// <copyright file="GeneratorTestScopePromptTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// The generator prompt's "Running tests" section. Generators ran a whole
/// repository's test suite inside their turn and waited on it until the
/// wall-clock budget ended the turn mid-command (harness DSH-M4 9.2 and
/// 10.2, 2026-12-06); the section states the budget, scopes the tests to
/// what changed, and names the gates Forge runs afterwards.
/// </summary>
public sealed class GeneratorTestScopePromptTests
{
    [Fact]
    public void States_the_turn_budget_and_forbids_the_whole_suite()
    {
        var section = CrewStoryArtifactStrategy.BuildTestScopeSection(
            CrewStoryArtifactStrategy.BudgetForPhase(13, "impl"), buildCommand: null, testCommand: null);

        Assert.Contains("## Running tests", section);
        Assert.Contains("39-minute wall-clock budget", section);
        Assert.Contains("DO NOT run the repository's whole test suite", section);
        Assert.Contains("`go test ./...` from the root", section);
        Assert.Contains("within about 4 minutes", section);
        Assert.Contains("the pull request's CI runs the repository's full suite", section);
    }

    [Fact]
    public void Names_the_gates_Forge_runs_after_the_turn()
    {
        var section = CrewStoryArtifactStrategy.BuildTestScopeSection(
            TimeSpan.FromMinutes(24),
            buildCommand: " pwsh -NoProfile -Command \"go vet ./...\" ",
            testCommand: "go test ./...");

        Assert.Contains(
            "Forge runs `pwsh -NoProfile -Command \"go vet ./...\"` (build gate) and `go test ./...` (test gate) itself",
            section);
        Assert.DoesNotContain("pull request's CI", section);
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(24, 3)]
    [InlineData(90, 5)]
    public void Keeps_the_per_command_limit_between_two_and_five_minutes(int budgetMinutes, int perCommand)
    {
        var section = CrewStoryArtifactStrategy.BuildTestScopeSection(
            TimeSpan.FromMinutes(budgetMinutes), buildCommand: "go build ./...", testCommand: null);

        Assert.Contains($"within about {perCommand} minutes", section);
        Assert.Contains("`go build ./...` (build gate)", section);
    }
}