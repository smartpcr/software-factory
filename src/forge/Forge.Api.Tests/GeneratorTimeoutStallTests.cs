// -----------------------------------------------------------------------
// <copyright file="GeneratorTimeoutStallTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Persistence;
using Forge.Api.Services;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// A generator turn that hits the wall-clock budget never reaches the evaluator,
/// so the score-based sloppy triggers never see it and the loop used to retry
/// timeouts until the iteration cap. harness:DSH-VET-BASE (2026-12-02): four
/// e2e stages timed out on 9 of 13 iterations and kept retrying for hours. The
/// loop now stalls the work item on the
/// <see cref="ScoringConstants.GeneratorTimeoutStallThreshold"/>th timeout in a
/// row, counted from the persisted deliverables so a Forge restart does not
/// reset it.
/// </summary>
public sealed class GeneratorTimeoutStallTests
{
    private const string Fence = "```";
    private const string TimeoutReason = "Copilot SDK hard timeout: exceeded 24m budget";

    private static string EvalJson(int score) =>
        Fence + "json\n{ \"score\": " + score + " }\n" + Fence;

    private static GeneratorRunOutput TimedOut() => new(
        OutputText: "partial",
        CostUsd: 3m,
        InputTokens: 1000,
        OutputTokens: 100,
        TurnSamplesJson: null,
        FailureReason: TimeoutReason,
        FailureKind: GeneratorFailureKinds.Timeout);

    private static GeneratorRunOutput Inactive() => new(
        OutputText: string.Empty,
        CostUsd: 0m,
        InputTokens: 0,
        OutputTokens: 0,
        TurnSamplesJson: null,
        FailureReason: "Copilot transport silent for >5min",
        FailureKind: GeneratorFailureKinds.Inactive);

    private static GeneratorRunOutput Finished() => new(
        OutputText: "done",
        CostUsd: 1m,
        InputTokens: 100,
        OutputTokens: 50);

    private static async Task<(ForgeWebApplicationFactory f, ProductDbContext db, DeliverableLoop loop)> SetupAsync(
        string workItemId, int pairAttemptCount = 1)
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
            PairAttemptCount = pairAttemptCount,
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
        Action? onEvaluate = null) => new(
            workItemId, "crew-x", "gen-1", "eval-1",
            Generator: (_, _, _) => Task.FromResult(turns.Dequeue()),
            Evaluator: (_, _, _) =>
            {
                onEvaluate?.Invoke();
                return Task.FromResult(new EvaluatorRunOutput(EvalJson(scores.Dequeue()), 0.5m));
            },
            MaxIterations: 6);

    private static DeliverableRow SeedTimeout(string workItemId, int iter, string verdict, int pairAttempt = 1) => new()
    {
        WorkItemId = workItemId,
        CrewId = "crew-x",
        GeneratorAgentId = "gen-1",
        EvaluatorAgentId = "eval-1",
        Iter = iter,
        PairAttempt = pairAttempt,
        Score = 0,
        DimsJson = "{}",
        Verdict = verdict,
        Notes = $"GENERATOR FAILED ({GeneratorFailureKinds.Timeout}): {TimeoutReason}",
        FailureKind = GeneratorFailureKinds.Timeout,
        FailureReason = TimeoutReason,
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-60 + iter),
    };

    [Fact]
    public async Task Second_Timeout_In_A_Row_Stalls_Without_Calling_The_Evaluator()
    {
        var (f, db, loop) = await SetupAsync("wi-two-timeouts");
        try
        {
            var evaluatorCalls = 0;
            var turns = new Queue<GeneratorRunOutput>(new[] { TimedOut(), TimedOut(), Finished() });
            var result = await loop.RunAsync(
                Request("wi-two-timeouts", turns, new Queue<int>(new[] { 95 }), () => evaluatorCalls++),
                CancellationToken.None);

            Assert.Equal("stalled", result.FinalVerdict);
            Assert.Equal(2, result.Iterations);
            Assert.Equal(0, evaluatorCalls);
            Assert.Single(turns); // the third turn was never started

            var rows = await db.Deliverables.AsNoTracking()
                .Where(d => d.WorkItemId == "wi-two-timeouts").OrderBy(d => d.Iter).ToListAsync();
            Assert.Equal(new[] { "iterate", "stalled" }, rows.Select(r => r.Verdict));
            Assert.All(rows, r => Assert.Equal(GeneratorFailureKinds.Timeout, r.FailureKind));
            Assert.Equal(TimeoutReason, rows[0].FailureReason);
            Assert.Equal(
                $"2 generator turns in a row exceeded the wall-clock budget (latest: {TimeoutReason})",
                rows[1].FailureReason);
            Assert.Contains("Stalled instead of retrying", rows[1].Notes!);
            Assert.DoesNotContain("Auto-retrying", rows[1].Notes!.Split("\n---\n")[0]);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task A_Scored_Turn_Between_Timeouts_Resets_The_Count()
    {
        var (f, db, loop) = await SetupAsync("wi-interleaved");
        try
        {
            var turns = new Queue<GeneratorRunOutput>(new[] { TimedOut(), Finished(), TimedOut(), Finished() });
            var result = await loop.RunAsync(
                Request("wi-interleaved", turns, new Queue<int>(new[] { 85, 95 })),
                CancellationToken.None);

            Assert.Equal("pass", result.FinalVerdict);
            Assert.Equal(4, result.Iterations);
            var timeoutRows = await db.Deliverables.AsNoTracking()
                .Where(d => d.WorkItemId == "wi-interleaved" && d.FailureKind == GeneratorFailureKinds.Timeout)
                .ToListAsync();
            Assert.Equal(2, timeoutRows.Count);
            Assert.All(timeoutRows, r => Assert.Equal("iterate", r.Verdict));
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task A_Timeout_Persisted_Before_A_Restart_Counts_Toward_The_Stall()
    {
        var (f, db, loop) = await SetupAsync("wi-resume");
        try
        {
            db.Deliverables.Add(SeedTimeout("wi-resume", iter: 1, verdict: "iterate"));
            await db.SaveChangesAsync();

            var turns = new Queue<GeneratorRunOutput>(new[] { TimedOut(), Finished() });
            var result = await loop.RunAsync(
                Request("wi-resume", turns, new Queue<int>(new[] { 95 })),
                CancellationToken.None);

            Assert.Equal("stalled", result.FinalVerdict);
            Assert.Equal(2, result.Iterations);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task An_Earlier_Stall_Starts_A_New_Count_After_The_Operator_Restarts()
    {
        var (f, db, loop) = await SetupAsync("wi-after-stall");
        try
        {
            db.Deliverables.Add(SeedTimeout("wi-after-stall", iter: 1, verdict: "iterate"));
            db.Deliverables.Add(SeedTimeout("wi-after-stall", iter: 2, verdict: "stalled"));
            await db.SaveChangesAsync();

            var turns = new Queue<GeneratorRunOutput>(new[] { TimedOut(), Finished() });
            var result = await loop.RunAsync(
                Request("wi-after-stall", turns, new Queue<int>(new[] { 95 })),
                CancellationToken.None);

            Assert.Equal("pass", result.FinalVerdict);
            var iter3 = await db.Deliverables.AsNoTracking()
                .SingleAsync(d => d.WorkItemId == "wi-after-stall" && d.Iter == 3);
            Assert.Equal("iterate", iter3.Verdict);
            Assert.Equal(TimeoutReason, iter3.FailureReason);
        }
        finally { f.Dispose(); }
    }

    /// <summary>
    /// After a Retry the iterations are numbered from an earlier one, so rows of
    /// the run before it can carry higher numbers; the timeouts in a row are
    /// counted in the order the rows were written, so they still stall.
    /// </summary>
    [Fact]
    public async Task A_Timeout_After_A_Retry_Counts_Behind_Higher_Numbered_Old_Rows()
    {
        var (f, db, loop) = await SetupAsync("wi-renumbered");
        try
        {
            var old = SeedTimeout("wi-renumbered", iter: 20, verdict: "stalled-no-convergence");
            old.FailureKind = null;
            old.FailureReason = null;
            db.Deliverables.Add(old);
            db.Deliverables.Add(SeedTimeout("wi-renumbered", iter: 8, verdict: "iterate"));
            await db.SaveChangesAsync();

            var turns = new Queue<GeneratorRunOutput>(new[] { TimedOut(), Finished() });
            var result = await loop.RunAsync(
                Request("wi-renumbered", turns, new Queue<int>(new[] { 95 })),
                CancellationToken.None);

            Assert.Equal("stalled", result.FinalVerdict);
            Assert.Single(turns);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task Timeouts_From_An_Earlier_Pair_Do_Not_Count()
    {
        var (f, db, loop) = await SetupAsync("wi-new-pair", pairAttemptCount: 2);
        try
        {
            db.Deliverables.Add(SeedTimeout("wi-new-pair", iter: 1, verdict: "iterate", pairAttempt: 1));
            await db.SaveChangesAsync();

            var turns = new Queue<GeneratorRunOutput>(new[] { TimedOut(), Finished() });
            var result = await loop.RunAsync(
                Request("wi-new-pair", turns, new Queue<int>(new[] { 95 })),
                CancellationToken.None);

            Assert.Equal("pass", result.FinalVerdict);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task Repeated_Transport_Drops_Still_Retry()
    {
        var (f, _, loop) = await SetupAsync("wi-inactive");
        try
        {
            var turns = new Queue<GeneratorRunOutput>(new[] { Inactive(), Inactive(), Inactive(), Finished() });
            var result = await loop.RunAsync(
                Request("wi-inactive", turns, new Queue<int>(new[] { 95 })),
                CancellationToken.None);

            Assert.Equal("pass", result.FinalVerdict);
            Assert.Equal(4, result.Iterations);
        }
        finally { f.Dispose(); }
    }
}