// -----------------------------------------------------------------------
// <copyright file="PriorChainNestingTests.cs" company="Microsoft Corp.">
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
/// A failed generator turn saved the whole prior chain inside its own note, and a
/// resumed run seeded the chain from those notes, so every failed turn's prompt
/// held the two before it. harness:IMPLEMENT-E2E-USING-'s plan revision
/// (2026-12-10) failed each turn on a model error and grew from 40 KB to 200 MB in
/// 20 turns, until its prompt event could not be serialized. A failed turn's note now
/// holds the failure only, a resumed chain leaves failed turns out (as the in-memory
/// chain always did), and one note quoted in the chain is cut at
/// <see cref="DeliverableLoop.PriorNoteMaxChars"/>.
/// </summary>
public sealed class PriorChainNestingTests
{
    private const string WorkItemId = "wi-prior-chain-nesting";
    private const string Review = "## What still needs work\n1. Name the gate test that forbids product code in OpaNet.Acceptance.";
    private const string ModelError = "Copilot session error: Execution failed: 400 The requested model is not supported. (Request ID: AE92:5F770)";

    private static GeneratorRunOutput Failed() => new(
        OutputText: string.Empty,
        CostUsd: 0m,
        InputTokens: 0,
        OutputTokens: 0,
        TurnSamplesJson: null,
        FailureReason: ModelError);

    [Fact]
    public async Task Resumed_Failed_Turns_Keep_The_Same_Prompt_And_The_Latest_Review_On_Top()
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
                Id = WorkItemId,
                Type = "step",
                State = "active",
                Title = "T",
                PairAttemptCount = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.Deliverables.Add(new DeliverableRow
            {
                WorkItemId = WorkItemId,
                CrewId = "crew-x",
                GeneratorAgentId = "gen-1",
                EvaluatorAgentId = "eval-1",
                Iter = 1,
                PairAttempt = 1,
                Score = 72,
                DimsJson = "{}",
                Verdict = "iterate",
                Notes = Review,
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-30),
            });
            await control.SaveChangesAsync(); await db.SaveChangesAsync();

            // Each run is one scheduler tick: the generator fails, the run stalls, and
            // the next tick resumes it from the rows.
            var preludes = new List<string>();
            for (var tick = 0; tick < 4; tick++)
            {
                var loop = new DeliverableLoop(control, db);
                var result = await loop.RunAsync(new DeliverableLoopRequest(
                    WorkItemId, "crew-x", "gen-1", "eval-1",
                    Generator: (_, prelude, _) =>
                    {
                        preludes.Add(prelude);
                        return Task.FromResult(Failed());
                    },
                    Evaluator: (_, _, _) => throw new InvalidOperationException("a failed turn is never evaluated"),
                    MaxIterations: 20), CancellationToken.None);
                Assert.Equal("stalled", result.FinalVerdict);
            }

            Assert.Equal(4, preludes.Count);
            Assert.All(preludes, p => Assert.Equal(preludes[0], p));
            Assert.Contains("## LATEST evaluator feedback (iteration 1, score 72, verdict: iterate)", preludes[0]);
            Assert.Contains(Review, preludes[0]);

            var failedRows = await db.Deliverables.AsNoTracking()
                .Where(d => d.WorkItemId == WorkItemId && d.FailureKind != null)
                .OrderBy(d => d.Iter)
                .ToListAsync();
            Assert.Equal(new[] { 2, 3, 4, 5 }, failedRows.Select(r => r.Iter));
            Assert.All(failedRows, r =>
            {
                Assert.Equal(GeneratorFailureKinds.ModelUnavailable, r.FailureKind);
                Assert.DoesNotContain("LATEST evaluator feedback", r.Notes!);
                Assert.DoesNotContain(Review, r.Notes!);
            });
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public void A_Long_Note_Is_Cut_In_The_Chain_And_Says_How_Much_Was_Left_Out()
    {
        var longNote = Review + "\n" + new string('x', DeliverableLoop.PriorNoteMaxChars * 3);
        var prompt = DeliverableLoop.FormatPriorChain(new List<(int, int, string, string)>
        {
            (1, 60, "iterate", longNote),
            (2, 70, "iterate", longNote),
        });

        Assert.True(prompt.Length < DeliverableLoop.PriorNoteMaxChars * 3, $"prompt is {prompt.Length} characters");
        Assert.Contains(Review, prompt);
        Assert.Contains("more characters of this iteration's notes are left out", prompt);
    }

    [Fact]
    public void A_Short_Note_Is_Quoted_Whole()
    {
        var prompt = DeliverableLoop.FormatPriorChain(new List<(int, int, string, string)> { (1, 60, "iterate", Review) });

        Assert.Contains(Review, prompt);
        Assert.DoesNotContain("left out", prompt);
    }

    [Fact]
    public void The_Turn_Time_Model_Refusal_Is_Classified_As_Model_Unavailable()
    {
        Assert.Equal(GeneratorFailureKinds.ModelUnavailable, GeneratorFailureKinds.Classify(ModelError));
    }
}