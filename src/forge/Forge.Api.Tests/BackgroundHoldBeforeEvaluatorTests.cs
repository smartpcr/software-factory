// -----------------------------------------------------------------------
// <copyright file="BackgroundHoldBeforeEvaluatorTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.IO;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// Declared background work (.forge/waiting.json) is held before the evaluator on
/// every impl turn, not only on turns that changed nothing. harness:IMPLEMENT-E2E-USING
/// stage 3.7-e2e (2026-12-12): iterations 1-3 each started a ~60-minute full E2E run
/// that outlived the generator turn (ended by its 63-minute budget, or by the
/// wait-only guard). The turns had changed files, or the guard ended them, so Forge
/// never consulted the declaration, and each iteration was graded 78 while the run
/// was still writing its evidence. Two of the declarations also did not parse, and
/// the agent was never told.
/// </summary>
public sealed class BackgroundHoldBeforeEvaluatorTests
{
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(0, true, true)]
    [InlineData(7, false, true)]
    [InlineData(7, true, true)]
    [InlineData(-1, false, true)]
    public void EveryTurnIsHeldAtExactlyOnePoint(int changedCount, bool endedWhileWaiting, bool beforeEvaluator)
    {
        var expected = beforeEvaluator
            ? CrewStoryArtifactStrategy.BackgroundHoldPoint.BeforeEvaluator
            : CrewStoryArtifactStrategy.BackgroundHoldPoint.ZeroChange;
        Assert.Equal(expected, CrewStoryArtifactStrategy.BackgroundHoldPointFor(changedCount, endedWhileWaiting));
    }

    [Theory]
    [InlineData("""{"waitingFor":[{"kind":"windows-lane","pid":99288,"description":"full local E2E run"}]}""")]
    [InlineData("""{"waiting":[{"kind":"process","pid":82076,"description":"full local E2E run"}]}""")]
    public void TheStageDeclarationsThatWereIgnoredGetANoteForTheAgent(string json)
    {
        var wait = BackgroundWait.Parse(json, Path.GetTempPath(), DateTimeOffset.UtcNow, out var error);

        Assert.Null(wait);
        Assert.NotNull(error);
        var note = CrewStoryArtifactStrategy.BuildInvalidWaitingNote(error!, changedNothing: false);
        Assert.Contains(".forge/waiting.json", note, StringComparison.Ordinal);
        Assert.Contains(error!, note, StringComparison.Ordinal);
        Assert.Contains("the evaluator graded your last iteration without waiting", note, StringComparison.Ordinal);
        Assert.Contains("`jobs` array", note, StringComparison.Ordinal);
    }

    [Fact]
    public void AZeroChangeTurnsNoteNamesTheNoProgressStop()
    {
        var note = CrewStoryArtifactStrategy.BuildInvalidWaitingNote("jobs must be a non-empty array", changedNothing: true);

        Assert.Contains("counted toward the no-progress stop", note, StringComparison.Ordinal);
        Assert.DoesNotContain("evaluator", note, StringComparison.Ordinal);
    }
}