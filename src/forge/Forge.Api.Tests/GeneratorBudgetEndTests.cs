// -----------------------------------------------------------------------
// <copyright file="GeneratorBudgetEndTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Persistence;
using Forge.Api.Services;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// A generator turn the hard wall-clock budget cuts off while it is still
/// changing the worktree is graded, not failed. harness:DSH-M4 stage 7.3-e2e
/// (2026-12-04): iterations 12 and 13 each committed scenario drivers right up
/// to the budget, both were scored 0 with the evaluator skipped, and the
/// second one stalled a loop standing at 89 of a 90 pass mark after $1,884.
/// <see cref="CrewStoryArtifactStrategy.GradesTimedOutTurn"/> decides which
/// timed-out turns are graded; a timeout that changed nothing still fails and
/// still counts toward <see cref="ScoringConstants.GeneratorTimeoutStallThreshold"/>.
/// </summary>
public sealed class GeneratorBudgetEndTests
{
    private const string Fence = "```";
    private const string TimeoutReason = "Copilot SDK hard timeout: exceeded 39m budget";

    [Theory]
    [InlineData(TimeoutReason, 3, 0, true)]
    [InlineData(TimeoutReason, 0, 2, true)]
    [InlineData("claude.exe hard timeout: exceeded 60m budget", 1, 0, true)]
    [InlineData(TimeoutReason, 0, 0, false)]
    [InlineData("Copilot transport silent for >10min", 4, 4, false)]
    [InlineData("Max turns (60) reached", 4, 4, false)]
    [InlineData("Generator stuck on tool >20min", 4, 4, false)]
    [InlineData(null, 4, 4, false)]
    [InlineData("", 4, 4, false)]
    public void Only_A_Timeout_That_Changed_The_Worktree_Is_Graded(string? reason, int edited, int changed, bool graded)
    {
        Assert.Equal(graded, CrewStoryArtifactStrategy.GradesTimedOutTurn(reason, edited, changed));
    }

    [Fact]
    public void Only_The_Hard_Timeout_Is_A_Timeout_Failure()
    {
        Assert.True(CrewStoryArtifactStrategy.IsTimeoutFailure(TimeoutReason));
        Assert.False(CrewStoryArtifactStrategy.IsTimeoutFailure("Copilot transport silent for >10min"));
        Assert.False(CrewStoryArtifactStrategy.IsTimeoutFailure(null));
    }

    /// <summary>
    /// The 7.3-e2e sequence, with each timed-out turn passed through the
    /// strategy's rule: a productive timeout between two empty ones is graded,
    /// so the empty ones are never two in a row and the loop runs on to its
    /// pass. Without the rule the second and third turns are both timeouts and
    /// the loop stalls at turn 3, as the stage did.
    /// </summary>
    [Fact]
    public async Task Productive_Timeouts_Are_Graded_And_Do_Not_Stall_The_Loop()
    {
        var f = new ForgeWebApplicationFactory();
        try
        {
            using (f.CreateClient()) { /* triggers boot */ }
            using var scope = f.Services.CreateScope();
            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            db.WorkItems.Add(new WorkItemRow
            {
                Id = "wi-budget-end",
                Type = "step",
                State = "active",
                Title = "T",
                PairAttemptCount = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await control.SaveChangesAsync(); await db.SaveChangesAsync();
            var loop = new DeliverableLoop(control, db);

            // Files each turn changed before the budget ended it; the last turn finishes.
            var editsAtBudget = new Queue<int?>(new int?[] { 0, 5, 0, 2, null });
            var evaluated = new List<string>();
            var scores = new Queue<int>(new[] { 85, 88, 95 });
            var request = new DeliverableLoopRequest(
                "wi-budget-end", "crew-x", "gen-1", "eval-1",
                Generator: (_, _, _) =>
                {
                    var edits = editsAtBudget.Dequeue();
                    if (edits is null)
                    {
                        return Task.FromResult(new GeneratorRunOutput("done", 1m, 100, 50));
                    }

                    // What GeneratorDelegate does with a timed-out turn.
                    return Task.FromResult(CrewStoryArtifactStrategy.GradesTimedOutTurn(TimeoutReason, edits.Value, 0)
                        ? new GeneratorRunOutput("partial" + CrewStoryArtifactStrategy.BudgetEndNote, 3m, 1000, 100)
                        : new GeneratorRunOutput("partial", 3m, 1000, 100, TurnSamplesJson: null,
                            FailureReason: TimeoutReason, FailureKind: GeneratorFailureKinds.Timeout));
                },
                Evaluator: (_, output, _) =>
                {
                    evaluated.Add(output);
                    return Task.FromResult(new EvaluatorRunOutput(
                        Fence + "json\n{ \"score\": " + scores.Dequeue() + " }\n" + Fence, 0.5m));
                },
                MaxIterations: 6);

            var result = await loop.RunAsync(request, CancellationToken.None);

            Assert.Equal("pass", result.FinalVerdict);
            Assert.Equal(5, result.Iterations);
            Assert.Equal(3, evaluated.Count);
            Assert.All(evaluated.Take(2), o => Assert.Contains("[Forge] This iteration reached its wall-clock budget", o));

            var rows = await db.Deliverables.AsNoTracking()
                .Where(d => d.WorkItemId == "wi-budget-end").OrderBy(d => d.Iter).ToListAsync();
            Assert.Equal(
                new[] { GeneratorFailureKinds.Timeout, null, GeneratorFailureKinds.Timeout, null, null },
                rows.Select(r => r.FailureKind));
            Assert.Equal(new[] { 0, 85, 0, 88, 95 }, rows.Select(r => r.Score));
            Assert.DoesNotContain(rows, r => r.Verdict == "stalled");
        }
        finally { f.Dispose(); }
    }
}