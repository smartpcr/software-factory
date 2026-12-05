// -----------------------------------------------------------------------
// <copyright file="SupersededLoopTests.cs" company="Microsoft Corp.">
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
/// A loop stops before its next iteration once its work shipped elsewhere,
/// with <see cref="DeliverableLoop.SupersededVerdict"/>. On harness:DSH-M4
/// stage 7.4-e2e (2026-12-04) a loop started before PR #505 merged ran three
/// more iterations (about $127) after the merge, and the completion path
/// deleted its worktree under it.
/// </summary>
public sealed class SupersededLoopTests
{
    private const string Fence = "```";

    private static async Task<(ForgeWebApplicationFactory F, ProductDbContext Db, DeliverableLoop Loop)> SetupAsync(
        string workItemId, string wsStatus, string? prCol)
    {
        var f = new ForgeWebApplicationFactory();
        using (f.CreateClient())
        {
        }

        var scope = f.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var branch = $"ws/{workItemId}";
        db.WorkItems.Add(new WorkItemRow
        {
            Id = workItemId, Type = "task", State = "active", Title = "T",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        db.Workstreams.Add(new WorkstreamRow
        {
            Id = workItemId, Name = "Stage", Branch = branch, Base = "main", Epic = "E", Status = wsStatus,
        });
        if (prCol is not null)
        {
            db.Prs.Add(new PrRow
            {
                Id = $"PR {workItemId}#1", Col = prCol, IsActive = true, WorkItemId = workItemId,
                Branch = branch, Base = "main", Title = "T",
            });
        }

        await db.SaveChangesAsync();
        return (f, db, new DeliverableLoop(control, db));
    }

    private static DeliverableLoopRequest Request(string workItemId, Action onGenerate) => new(
        workItemId, "crew-x", "gen-1", "eval-1",
        Generator: (_, _, _) =>
        {
            onGenerate();
            return Task.FromResult(new GeneratorRunOutput("done", 1m, 100, 50));
        },
        Evaluator: (_, _, _) => Task.FromResult(new EvaluatorRunOutput(Fence + "json\n{ \"score\": 96 }\n" + Fence, 0.5m)),
        MaxIterations: 6);

    [Theory]
    [InlineData("active", "merged")]
    [InlineData("complete", null)]
    public async Task StopsBeforeTheFirstIteration_WhenTheWorkAlreadyShipped(string wsStatus, string? prCol)
    {
        var id = $"ws-superseded-{wsStatus}";
        var (f, db, loop) = await SetupAsync(id, wsStatus, prCol);
        try
        {
            var generated = 0;
            var result = await loop.RunAsync(Request(id, () => generated++), CancellationToken.None);

            Assert.Equal(DeliverableLoop.SupersededVerdict, result.FinalVerdict);
            Assert.Equal(0, result.Iterations);
            Assert.Equal(0, generated);
            Assert.Equal(0, await db.Deliverables.CountAsync(d => d.WorkItemId == id));
        }
        finally
        {
            f.Dispose();
        }
    }

    [Fact]
    public async Task StopsBeforeTheNextIteration_WhenThePrMergesMidRun()
    {
        const string id = "ws-superseded-mid-run";
        var (f, db, loop) = await SetupAsync(id, "active", "implementation");
        try
        {
            var generated = 0;
            var evaluated = 0;
            var request = Request(id, () => generated++) with
            {
                // The first evaluation scores 80 (iterate); the PR merges while
                // that iteration runs, as #505 did during 7.4-e2e's iteration 3.
                Evaluator = async (_, _, ct) =>
                {
                    evaluated++;
                    var pr = await db.Prs.SingleAsync(p => p.WorkItemId == id, ct);
                    pr.Col = "merged";
                    await db.SaveChangesAsync(ct);
                    return new EvaluatorRunOutput(Fence + "json\n{ \"score\": 80 }\n" + Fence, 0.5m);
                },
            };

            var result = await loop.RunAsync(request, CancellationToken.None);

            Assert.Equal(DeliverableLoop.SupersededVerdict, result.FinalVerdict);
            Assert.Equal(1, result.Iterations);
            Assert.Equal(80, result.FinalScore);
            Assert.Equal(1, generated);
            Assert.Equal(1, evaluated);
        }
        finally
        {
            f.Dispose();
        }
    }

    [Fact]
    public async Task RunsNormally_WhileThePrIsOnlyOpen()
    {
        const string id = "ws-superseded-open-pr";
        var (f, _, loop) = await SetupAsync(id, "review", "implementation");
        try
        {
            var generated = 0;
            var result = await loop.RunAsync(Request(id, () => generated++), CancellationToken.None);

            Assert.Equal("pass", result.FinalVerdict);
            Assert.Equal(1, generated);
        }
        finally
        {
            f.Dispose();
        }
    }
}