// -----------------------------------------------------------------------
// <copyright file="DecompositionReadsMergedPlanTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Decomposition runs after the plan PR merged, when Forge has deleted the plan
/// branch and the plan lives on the base branch. It read only the plan branch, so
/// hci:HUB-E2E and harness:IMPLEMENT-E2E-USING (2026-12-07) found no plan, had an
/// Architect agent invent six workstreams that started work, and then saw them
/// cancelled once the reconciler read the real plan from main. Decomposition must
/// read the merged plan, and must never invent workstreams when there is no plan.
/// </summary>
[Collection("Phase28")]
public class DecompositionReadsMergedPlanTests
{
    private const string Plan = """
        ---
        title: "Merged plan decomposition"
        ---

        # Phase 1: Foundation

        ## Dependencies
        - _none — start phase_

        ## Stage 1.1: Setup

        ### Implementation Steps
        - [ ] scaffold

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.2: Endpoints

        ### Implementation Steps
        - [ ] add route

        ### Dependencies
        - phase-foundation/stage-setup

        ### Test Scenarios
        """;

    [Fact]
    public async Task PlanBranchDeleted_DecomposesFromBaseBranchPlan()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-decomp-merged");
        await s.CommitPlan(f, "main", Plan);

        var (spawn, story) = await Load(f, s);
        var ws = await NewStrategy(f).ProduceDecompositionAsync(spawn, story, default);

        Assert.Contains(ws, w => w.PlanAnchor == "phase-foundation/stage-setup");
        Assert.Contains(ws, w => w.PlanAnchor == "phase-foundation/stage-endpoints");
        Assert.All(ws, w => Assert.False(string.IsNullOrEmpty(w.PlanAnchor)));
    }

    [Fact]
    public async Task NoPlanOnEitherBranch_RefusesInsteadOfInventingWorkstreams()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-decomp-noplan");

        var (spawn, story) = await Load(f, s);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewStrategy(f).ProduceDecompositionAsync(spawn, story, default));

        Assert.StartsWith("Plan refused at decomposition", ex.Message);
        Assert.Contains("could not be read", ex.Message);
    }

    private static CrewStoryArtifactStrategy NewStrategy(ForgeWebApplicationFactory f) => new(
        f.Services.GetRequiredService<IServiceScopeFactory>(),
        null!,
        null!,
        f.Services.GetRequiredService<IConfiguration>(),
        null!,
        f.Services.GetRequiredService<IStoryGitOps>(),
        null!,
        null!);

    private static async Task<(StorySpawnRow Spawn, WorkItemRow Story)> Load(ForgeWebApplicationFactory f, Seeded s)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var spawn = await db.StorySpawns.AsNoTracking().FirstAsync(x => x.Id == s.SpawnId);
        var story = await db.WorkItems.AsNoTracking().FirstAsync(x => x.Id == s.StoryId);
        return (spawn, story);
    }

    private static async Task<Seeded> Seed(ForgeWebApplicationFactory f, string storyId)
    {
        var s = new Seeded(storyId);
        using var scope = f.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        control.Products.Add(new ProductRow { Id = s.ProductId, Name = storyId, Slug = storyId.ToLowerInvariant(), CreatedAt = DateTimeOffset.UtcNow });
        db.Repos.Add(new RepoRow
        {
            Id = s.RepoId,
            ProductId = s.ProductId,
            DisplayName = storyId,
            Kind = "local",
            RemoteUrl = $"file://{storyId}",
            CloneRoot = $"/tmp/{storyId}",
            DefaultBranch = "main",
        });
        db.WorkItems.Add(new WorkItemRow
        {
            Id = storyId,
            Provider = "ado",
            Track = "dev",
            Type = "feature",
            State = "active",
            Title = storyId,
            Priority = "med",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        // Sequential mode: the plan lives on story/{id}/plan-implementation-plan
        // until its PR merges; that branch is never created here, as after a merge.
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = s.SpawnId,
            StoryId = storyId,
            StoryTitle = storyId,
            Phase = StorySpawnPhases.Decompose,
            PlanBranch = null,
            PlanDocPrsJson = "[]",
            BaseBranch = "main",
            RepoId = s.RepoId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            StoryPoints = 3,
        });
        await control.SaveChangesAsync();
        await db.SaveChangesAsync();
        return s;
    }

    private sealed record Seeded(string StoryId)
    {
        public string SpawnId => "spawn-" + this.StoryId;

        public string RepoId => "repo-" + this.StoryId;

        public string ProductId => "prod-" + this.StoryId;

        public string PlanDir => $"docs/stories/{StoryPaths.Safe(this.StoryId)}";

        public async Task CommitPlan(ForgeWebApplicationFactory f, string branch, string planMd)
        {
            using var scope = f.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var git = scope.ServiceProvider.GetRequiredService<IStoryGitOps>();
            var repo = await db.Repos.AsNoTracking().FirstAsync(r => r.Id == this.RepoId);
            await git.EnsureBranchAsync(repo, branch, "main", default);
            await git.CommitFilesAsync(
                repo, branch, "test-plan",
                new Dictionary<string, string> { [$"{this.PlanDir}/implementation-plan.md"] = planMd },
                "seed plan", default);
        }
    }
}