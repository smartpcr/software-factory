// -----------------------------------------------------------------------
// <copyright file="ShippedPassNotRerunTests.cs" company="Microsoft Corp.">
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
/// The story orchestrator neither re-runs a pass whose PR another path already
/// opened nor completes a merged workstream under a running loop. harness:DSH-M4
/// stage 7.4-e2e (2026-12-04): the crew queue worker passed at 96 and opened PR
/// #505 (a PR row only, empty PrsJson); the orchestrator's producer then
/// stalled on its file cap, the pass auto-heal demoted the 96 and three more
/// iterations ran; when #505 merged, the merged-PR heal deleted the worktree
/// and branch while iteration 3 was still running in it.
/// </summary>
public sealed class ShippedPassNotRerunTests
{
    private const string CapStall =
        "qa-e2e producer failed: InvalidOperationException: qa-e2e agent changed 77 files (cap=50) for workstream ws.";

    [Fact]
    public async Task StalledPass_WithTheQueueWorkersPr_GoesToReview_WithoutDemotingThePass()
    {
        var f = OrchestratorFactory();
        try
        {
            using (f.CreateClient())
            {
            }

            var (storyId, wsId, branch) = await SeedAsync(f, "WI-SHIP-1", WorkstreamStatuses.Stalled, CapStall);
            var prId = "PR smartpcr/agent-plugin#505";
            await AddPrAsync(f, prId, wsId, branch, "implementation");

            await DriveAsync(f, storyId);

            using var scope = f.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var ws = await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == wsId);
            Assert.Equal("review", ws.Status);
            Assert.Contains(prId, ws.PrsJson);
            var del = await db.Deliverables.AsNoTracking().SingleAsync(d => d.WorkItemId == wsId);
            Assert.Equal("pass", del.Verdict);
            Assert.DoesNotContain("AUTO-HEAL", del.Notes);
        }
        finally
        {
            f.Dispose();
        }
    }

    [Fact]
    public async Task MergedPr_DoesNotCompleteTheWorkstream_WhileARunIsInFlight()
    {
        var f = OrchestratorFactory();
        try
        {
            using (f.CreateClient())
            {
            }

            var (storyId, wsId, branch) = await SeedAsync(f, "WI-SHIP-2", "active", stallReason: null);
            await AddPrAsync(f, "PR smartpcr/agent-plugin#506", wsId, branch, "merged");

            // Held on another flow, as a gen-eval loop running in the
            // worktree holds it.
            var reservation = await Task.Run(() => DeliverableLoop.TryReserveWorkItem(wsId));
            Assert.NotNull(reservation);
            try
            {
                await DriveAsync(f, storyId);
                Assert.Equal("active", await StatusAsync(f, wsId));
            }
            finally
            {
                reservation!.Dispose();
            }

            await DriveAsync(f, storyId);
            Assert.Equal("complete", await StatusAsync(f, wsId));
        }
        finally
        {
            f.Dispose();
        }
    }

    private static ForgeWebApplicationFactory OrchestratorFactory() => new(new Dictionary<string, string?>
    {
        ["Forge:Stories:OrchestratorEnabled"] = "true",
        ["Forge:Stories:AutoProgressGates"] = "false",
        ["Forge:Stories:SpawnDriveInline"] = "true",
    });

    private static async Task DriveAsync(ForgeWebApplicationFactory f, string storyId)
    {
        using var scope = f.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<StorySpawnOrchestrator>().DriveAsync(storyId);
    }

    private static async Task<string> StatusAsync(ForgeWebApplicationFactory f, string wsId)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return (await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == wsId)).Status;
    }

    private static async Task AddPrAsync(ForgeWebApplicationFactory f, string prId, string wsId, string branch, string col)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();

        // As the crew queue worker records it: work item id and branch, no
        // workstream column.
        db.Prs.Add(new PrRow
        {
            Id = prId, Col = col, IsActive = true, WorkItemId = wsId, Branch = branch, Base = "main",
            Title = "Connector Plugin Office ACP and Python Scenarios — E2E",
        });
        await db.SaveChangesAsync();
    }

    private static async Task<(string StoryId, string WorkstreamId, string Branch)> SeedAsync(
        ForgeWebApplicationFactory f, string storyId, string status, string? stallReason)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();

        db.WorkItems.Add(new WorkItemRow
        {
            Id = storyId, Provider = "ado", Track = "dev", Type = "feature", State = "active",
            Title = $"Story {storyId}", Priority = "med", Points = 5,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });

        var spawnId = $"spawn-{storyId}";
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = spawnId, StoryId = storyId, StoryTitle = $"Story {storyId}",
            Phase = StorySpawnPhases.Implement, BaseBranch = "main", DecompositionApproved = true,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, StoryPoints = 5,
        });

        var wsId = $"ws-{storyId}-stage-7-4-e2e";
        var branch = $"ws/{storyId}/stage-7.4-e2e";
        db.Workstreams.Add(new WorkstreamRow
        {
            Id = wsId, StorySpawnId = spawnId, Name = "Stage 7.4 e2e", Branch = branch,
            Base = "main", Epic = storyId, Status = status, StallReason = stallReason,
            Summary = "Stage 7.4 e2e", AgentsJson = "[\"JS2\",\"XQ\"]",
        });
        db.WorkItems.Add(new WorkItemRow
        {
            Id = wsId, Provider = "ado", Track = "dev", Type = "task", State = "active",
            Title = "Stage 7.4 e2e", DescriptionMd = "Stage 7.4 e2e", Priority = "med", Points = 3,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            ExecutionStatus = ExecutionStatuses.Completed,
        });
        db.Deliverables.Add(new DeliverableRow
        {
            WorkItemId = wsId, CrewId = "crew-qa", GeneratorAgentId = "JS2", EvaluatorAgentId = "XQ",
            Iter = 2, Score = 96, DimsJson = "{}", Verdict = "pass",
            Notes = "Why this score: correctness 40/40.", GeneratorSummary = "Evidence only.",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        foreach (var fileName in new[] { "architecture.md", "tech-spec.md", "implementation-plan.md", "e2e-scenarios.md" })
        {
            db.Deliverables.Add(new DeliverableRow
            {
                WorkItemId = $"plan-doc:{spawnId}:{fileName}", CrewId = "crew-arch",
                GeneratorAgentId = "A1", EvaluatorAgentId = "A2", Iter = 1, Score = 95, Verdict = "pass",
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        await db.SaveChangesAsync();
        return (storyId, wsId, branch);
    }
}