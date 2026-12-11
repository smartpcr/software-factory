// -----------------------------------------------------------------------
// <copyright file="ReviewWriteUpTurnTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// A reviewer whose turn the wait-only guard ended before it wrote
/// .forge/comments.json gets one short turn to write its review. Harness stage
/// 6.2-e2e (2026-12-11) stalled because its reviewer started the opt-in E2E
/// suite, waited on it for 14 minutes, was ended and never wrote a review.
/// These tests drive <see cref="CrewStoryArtifactStrategy.RunReviewTurnsAsync"/>
/// with a fake agent turn.
/// </summary>
public sealed class ReviewWriteUpTurnTests : IDisposable
{
    private const string PhaseTag = "review:ws-1:r0";
    private const string ReviewPrompt = "You are the Reviewer agent reviewing PR `pr-1`.";

    private readonly string root = Path.Combine(Path.GetTempPath(), $"forge-review-writeup-{Guid.NewGuid():N}");
    private readonly List<Turn> turns = new();

    public ReviewWriteUpTurnTests()
    {
        Directory.CreateDirectory(Path.Combine(this.root, ".forge"));
    }

    private string CommentsPath => Path.Combine(this.root, ".forge", "comments.json");

    public void Dispose()
    {
        try { Directory.Delete(this.root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_Review_Ended_While_Waiting_Without_A_Review_Gets_One_Write_Up_Turn()
    {
        var writeUpsAnnounced = 0;

        var ranWriteUp = await CrewStoryArtifactStrategy.RunReviewTurnsAsync(
            this.Agent(turn => turn == 0 ? (EndedWhileWaiting: true, Writes: false) : (false, true)),
            PhaseTag,
            ReviewPrompt,
            TimeSpan.FromMinutes(40),
            this.CommentsPath,
            _ => { writeUpsAnnounced++; return Task.CompletedTask; },
            CancellationToken.None);

        Assert.True(ranWriteUp);
        Assert.Equal(1, writeUpsAnnounced);
        Assert.Equal(2, this.turns.Count);
        Assert.Equal(PhaseTag, this.turns[0].PhaseTag);
        Assert.Equal(ReviewPrompt, this.turns[0].Prompt);
        Assert.Equal(TimeSpan.FromMinutes(40), this.turns[0].Budget);

        var writeUp = this.turns[1];
        Assert.Equal($"{PhaseTag}:write-up", writeUp.PhaseTag);
        Assert.StartsWith("## Why this turn runs", writeUp.Prompt, StringComparison.Ordinal);
        Assert.Contains("do NOT run builds, tests", writeUp.Prompt, StringComparison.Ordinal);
        Assert.Contains(ReviewPrompt, writeUp.Prompt, StringComparison.Ordinal);
        Assert.Equal(CrewStoryArtifactStrategy.ReviewWriteUpBudget, writeUp.Budget);
        Assert.True(File.Exists(this.CommentsPath));
    }

    [Fact]
    public async Task A_Review_Ended_While_Waiting_That_Already_Wrote_Its_Review_Is_Not_Repeated()
    {
        var ranWriteUp = await CrewStoryArtifactStrategy.RunReviewTurnsAsync(
            this.Agent(_ => (EndedWhileWaiting: true, Writes: true)),
            PhaseTag,
            ReviewPrompt,
            TimeSpan.FromMinutes(40),
            this.CommentsPath,
            onWriteUp: null,
            CancellationToken.None);

        Assert.False(ranWriteUp);
        Assert.Single(this.turns);
    }

    [Fact]
    public async Task A_Review_That_Finished_Normally_Without_A_Review_Gets_No_Write_Up_Turn()
    {
        var ranWriteUp = await CrewStoryArtifactStrategy.RunReviewTurnsAsync(
            this.Agent(_ => (EndedWhileWaiting: false, Writes: false)),
            PhaseTag,
            ReviewPrompt,
            TimeSpan.FromMinutes(40),
            this.CommentsPath,
            onWriteUp: null,
            CancellationToken.None);

        Assert.False(ranWriteUp);
        Assert.Single(this.turns);
        Assert.False(File.Exists(this.CommentsPath));
    }

    [Fact]
    public async Task A_Write_Up_Turn_That_Is_Also_Ended_Is_The_Last_Turn()
    {
        var ranWriteUp = await CrewStoryArtifactStrategy.RunReviewTurnsAsync(
            this.Agent(_ => (EndedWhileWaiting: true, Writes: false)),
            PhaseTag,
            ReviewPrompt,
            TimeSpan.FromMinutes(40),
            this.CommentsPath,
            onWriteUp: null,
            CancellationToken.None);

        Assert.True(ranWriteUp);
        Assert.Equal(2, this.turns.Count);
        Assert.False(File.Exists(this.CommentsPath));
    }

    [Fact]
    public async Task A_Write_Up_Turn_Never_Gets_More_Time_Than_The_Review_Had()
    {
        await CrewStoryArtifactStrategy.RunReviewTurnsAsync(
            this.Agent(turn => turn == 0 ? (EndedWhileWaiting: true, Writes: false) : (false, true)),
            PhaseTag,
            ReviewPrompt,
            TimeSpan.FromMinutes(5),
            this.CommentsPath,
            onWriteUp: null,
            CancellationToken.None);

        Assert.Equal(TimeSpan.FromMinutes(5), this.turns[1].Budget);
    }

    private Func<string, string, TimeSpan?, CancellationToken, Task<bool>> Agent(
        Func<int, (bool EndedWhileWaiting, bool Writes)> behaviour)
        => (phaseTag, prompt, budget, _) =>
        {
            var (endedWhileWaiting, writes) = behaviour(this.turns.Count);
            this.turns.Add(new Turn(phaseTag, prompt, budget));
            if (writes) File.WriteAllText(this.CommentsPath, "[]");
            return Task.FromResult(endedWhileWaiting);
        };

    private sealed record Turn(string PhaseTag, string Prompt, TimeSpan? Budget);
}