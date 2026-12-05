// -----------------------------------------------------------------------
// <copyright file="ContentFilterBlockTests.cs" company="Microsoft Corp.">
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
/// A generator turn the provider's content filter blocked is a failed turn,
/// not a graded one. harness:DSH-M4 stage 7.2-e2e (2026-12-04): its
/// owner-takeover scripts filled one resumed Copilot session; 11 of 15 turns
/// came back as "The model returned no content because the response was
/// blocked by content filtering.", each was graded against the unchanged
/// worktree, and the loop stopped at iteration 20 with stalled-no-convergence.
/// The strategy now fails such a turn and drops the generator's session; the
/// loop retries it without the evaluator and stalls only after
/// <see cref="ScoringConstants.ContentFilterStallThreshold"/> blocks in a row.
/// </summary>
public sealed class ContentFilterBlockTests
{
    private const string Fence = "```";
    private const string Blocked = "The model returned no content because the response was blocked by content filtering.";

    [Theory]
    [InlineData(Blocked, true)]
    [InlineData("Fixing the broken compile first." + Blocked, true)]
    [InlineData("I'm starting by removing the mode filter.", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_Blocked_Turn_Is_Recognised_Alone_Or_After_Partial_Output(string? output, bool blocked)
    {
        Assert.Equal(blocked, CrewStoryArtifactStrategy.IsContentFilteredOutput(output));
    }

    [Fact]
    public void The_Block_Classifies_As_Content_Filtered_And_Not_As_A_Timeout()
    {
        Assert.Equal(GeneratorFailureKinds.ContentFiltered, GeneratorFailureKinds.Classify(CrewStoryArtifactStrategy.ContentFilteredReason));
        Assert.Equal(GeneratorFailureKinds.ContentFiltered, GeneratorFailureKinds.Classify(Blocked));
        Assert.False(CrewStoryArtifactStrategy.IsTimeoutFailure(CrewStoryArtifactStrategy.ContentFilteredReason));
        Assert.Equal(GeneratorFailureKinds.Timeout, GeneratorFailureKinds.Classify("Copilot SDK hard timeout: exceeded 39m budget"));
    }

    [Fact]
    public async Task Blocked_Turns_Skip_The_Evaluator_And_Retry_Until_A_Turn_Gets_Through()
    {
        var (f, db, loop) = await SetupAsync("wi-cf-retry");
        try
        {
            var evaluated = 0;
            var turns = new Queue<GeneratorRunOutput>(new[] { BlockedTurn(), BlockedTurn(), Finished(), BlockedTurn(), Finished() });
            var result = await loop.RunAsync(Request("wi-cf-retry", turns, new Queue<int>(new[] { 85, 95 }), () => evaluated++), CancellationToken.None);

            Assert.Equal("pass", result.FinalVerdict);
            Assert.Equal(5, result.Iterations);
            Assert.Equal(2, evaluated);
            var rows = await db.Deliverables.AsNoTracking()
                .Where(d => d.WorkItemId == "wi-cf-retry").OrderBy(d => d.Iter).ToListAsync();
            Assert.Equal(
                new[] { GeneratorFailureKinds.ContentFiltered, GeneratorFailureKinds.ContentFiltered, null, GeneratorFailureKinds.ContentFiltered, null },
                rows.Select(r => r.FailureKind));
            Assert.All(rows.Where(r => r.FailureKind is not null), r =>
            {
                Assert.Equal("iterate", r.Verdict);
                Assert.Equal(0, r.Score);
                Assert.Contains("Auto-retrying", r.Notes!);
            });
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task Blocks_That_Persist_Across_Fresh_Sessions_Stall_With_The_Reason()
    {
        var (f, db, loop) = await SetupAsync("wi-cf-stall");
        try
        {
            var evaluated = 0;
            var turns = new Queue<GeneratorRunOutput>(new[] { BlockedTurn(), BlockedTurn(), BlockedTurn(), Finished() });
            var result = await loop.RunAsync(Request("wi-cf-stall", turns, new Queue<int>(new[] { 95 }), () => evaluated++), CancellationToken.None);

            Assert.Equal("stalled", result.FinalVerdict);
            Assert.Equal(ScoringConstants.ContentFilterStallThreshold, result.Iterations);
            Assert.Equal(0, evaluated);
            Assert.Single(turns);
            var last = await db.Deliverables.AsNoTracking()
                .Where(d => d.WorkItemId == "wi-cf-stall").OrderByDescending(d => d.Iter).FirstAsync();
            Assert.Equal("stalled", last.Verdict);
            Assert.StartsWith(
                $"{ScoringConstants.ContentFilterStallThreshold} generator turns in a row were blocked by the provider's content filter",
                last.FailureReason);
            Assert.Contains("the trigger is in the prompt", last.Notes!);
        }
        finally { f.Dispose(); }
    }

    /// <summary>
    /// After a Retry the iterations are numbered from an earlier one, so the
    /// run before it left rows with higher numbers (here the old iteration 20,
    /// stalled-no-convergence). The blocks in a row are counted in the order
    /// the rows were written, so the third block still stalls (7.2-e2e,
    /// 2026-12-05: five blocks in a row counted 0 behind the old iteration 20).
    /// </summary>
    [Fact]
    public async Task Blocks_After_A_Retry_Count_Behind_Higher_Numbered_Old_Rows()
    {
        var (f, db, loop) = await SetupAsync("wi-cf-renumbered");
        try
        {
            db.Deliverables.Add(Row("wi-cf-renumbered", 20, "stalled-no-convergence", failureKind: null));
            db.Deliverables.Add(Row("wi-cf-renumbered", 8, "iterate", GeneratorFailureKinds.ContentFiltered));
            db.Deliverables.Add(Row("wi-cf-renumbered", 9, "iterate", GeneratorFailureKinds.ContentFiltered));
            await db.SaveChangesAsync();

            var evaluated = 0;
            var turns = new Queue<GeneratorRunOutput>(new[] { BlockedTurn(), Finished() });
            var result = await loop.RunAsync(Request("wi-cf-renumbered", turns, new Queue<int>(new[] { 95 }), () => evaluated++), CancellationToken.None);

            Assert.Equal("stalled", result.FinalVerdict);
            Assert.Equal(0, evaluated);
            Assert.Single(turns);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task Dropping_The_Generator_Session_Leaves_The_Evaluator_Session()
    {
        var f = new ForgeWebApplicationFactory();
        try
        {
            using (f.CreateClient()) { /* triggers boot */ }
            using var scope = f.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<AgentMemoryStore>();
            await store.UpsertAsync("wi-cf-mem", "gen-1", AgentMemoryRoles.Generator, "copilot", "sdk", "session-gen", null, 7, 0);
            await store.UpsertAsync("wi-cf-mem", "eval-1", AgentMemoryRoles.Evaluator, "copilot", "sdk", "session-eval", null, 7, 0);

            Assert.Equal(1, await store.DeleteAsync("wi-cf-mem", "gen-1", AgentMemoryRoles.Generator));
            Assert.Null(await store.GetAsync("wi-cf-mem", "gen-1", AgentMemoryRoles.Generator));
            Assert.Equal("session-eval", (await store.GetAsync("wi-cf-mem", "eval-1", AgentMemoryRoles.Evaluator))?.SessionId);
            Assert.Equal(0, await store.DeleteAsync("wi-cf-mem", "gen-1", AgentMemoryRoles.Generator));
        }
        finally { f.Dispose(); }
    }

    private static DeliverableRow Row(string workItemId, int iter, string verdict, string? failureKind) => new()
    {
        WorkItemId = workItemId,
        CrewId = "crew-x",
        GeneratorAgentId = "gen-1",
        EvaluatorAgentId = "eval-1",
        Iter = iter,
        PairAttempt = 1,
        Score = 0,
        DimsJson = "{}",
        Verdict = verdict,
        Notes = failureKind is null ? "old run" : $"GENERATOR FAILED ({failureKind})",
        FailureKind = failureKind,
        FailureReason = failureKind is null ? null : CrewStoryArtifactStrategy.ContentFilteredReason,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static GeneratorRunOutput BlockedTurn() => new(
        OutputText: Blocked,
        CostUsd: 2m,
        InputTokens: 150000,
        OutputTokens: 21,
        TurnSamplesJson: null,
        FailureReason: CrewStoryArtifactStrategy.ContentFilteredReason,
        FailureKind: GeneratorFailureKinds.Classify(CrewStoryArtifactStrategy.ContentFilteredReason));

    private static GeneratorRunOutput Finished() => new(
        OutputText: "done",
        CostUsd: 1m,
        InputTokens: 100,
        OutputTokens: 50);

    private static async Task<(ForgeWebApplicationFactory f, ProductDbContext db, DeliverableLoop loop)> SetupAsync(string workItemId)
    {
        var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* triggers boot */ }
        var scope = f.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        db.WorkItems.Add(new WorkItemRow
        {
            Id = workItemId,
            Type = "step",
            State = "active",
            Title = "T",
            PairAttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await control.SaveChangesAsync(); await db.SaveChangesAsync();
        return (f, db, new DeliverableLoop(control, db));
    }

    private static DeliverableLoopRequest Request(
        string workItemId,
        Queue<GeneratorRunOutput> turns,
        Queue<int> scores,
        Action onEvaluate) => new(
            workItemId, "crew-x", "gen-1", "eval-1",
            Generator: (_, _, _) => Task.FromResult(turns.Dequeue()),
            Evaluator: (_, _, _) =>
            {
                onEvaluate();
                return Task.FromResult(new EvaluatorRunOutput(Fence + "json\n{ \"score\": " + scores.Dequeue() + " }\n" + Fence, 0.5m));
            },
            MaxIterations: 6);
}