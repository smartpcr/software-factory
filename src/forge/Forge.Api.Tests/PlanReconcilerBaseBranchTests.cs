// -----------------------------------------------------------------------
// <copyright file="PlanReconcilerBaseBranchTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// After a story's plan PR merges, Forge deletes the plan branch and the plan
/// lives on the base branch, where each stage's PR edits its own stage. The
/// reconciler must read the plan there (harness:DSH-M4 skipped every reconcile
/// and never got its stages 6.12 and 9.6, 2026-12-06), and a shipped stage whose
/// text its own PR changed must keep its row instead of being split into a
/// delta row that re-runs finished work.
/// </summary>
[Collection("Phase28")]
public class PlanReconcilerBaseBranchTests
{
    private const string PlanV1 = """
        ---
        title: "Base branch reconcile"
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
        """;

    // The shipped stage's step text was annotated by its own PR, and a new
    // stage was added after the plan merged.
    private const string PlanV2 = """
        ---
        title: "Base branch reconcile"
        ---

        # Phase 1: Foundation

        ## Dependencies
        - _none — start phase_

        ## Stage 1.1: Setup

        ### Implementation Steps
        - [x] scaffold (the project files and the build script)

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

    private const string SetupAnchor = "phase-foundation/stage-setup";
    private const string EndpointsAnchor = "phase-foundation/stage-endpoints";

    [Fact]
    public async Task PlanBranchGone_ReadsBase_AddsNewStage_AndKeepsShippedStage()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-base-reconcile", decompositionApproved: true);

        await s.Commit(f, "main", PlanV1);
        var first = await Reconcile(f, s.SpawnId);
        Assert.NotNull(first);
        Assert.Equal(1, first!.Added);
        var oldHash = await MarkComplete(f, s.SpawnId, SetupAnchor);

        await s.Commit(f, "main", PlanV2);
        var second = await Reconcile(f, s.SpawnId);
        Assert.NotNull(second);
        Assert.Equal(1, second!.Added);
        Assert.Equal(0, second.SplitForDelta);
        Assert.Equal(0, second.MarkedHistoric);
        Assert.False(second.ArtifactWritten);

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var rows = await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == s.SpawnId).ToListAsync();
        Assert.Equal(2, rows.Count);
        var setup = Assert.Single(rows, w => w.PlanAnchor == SetupAnchor);
        Assert.Equal("complete", setup.Status);
        Assert.NotEqual(oldHash, setup.PlanContentHash);
        var endpoints = Assert.Single(rows, w => w.PlanAnchor == EndpointsAnchor);
        Assert.Equal("planning", endpoints.Status);

        // No artifact was committed, so the deleted plan branch was not recreated.
        var git = scope.ServiceProvider.GetRequiredService<IStoryGitOps>();
        var repo = await db.Repos.AsNoTracking().FirstAsync(r => r.Id == s.RepoId);
        Assert.Null(await git.ReadFileAsync(repo, s.PlanBranch, $"{s.PlanDir}/workstreams.yaml"));

        // A third pass over the same plan writes nothing.
        var third = await Reconcile(f, s.SpawnId);
        Assert.Equal(0, third!.Added + third.Updated + third.SplitForDelta + third.MarkedHistoric + third.CancelledInFlight + third.DroppedNotStarted);
    }

    [Fact]
    public async Task DecompositionNotApproved_DoesNotReadBase()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-base-unapproved", decompositionApproved: false);

        await s.Commit(f, "main", PlanV1);

        Assert.Null(await Reconcile(f, s.SpawnId));
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        Assert.False(await db.Workstreams.AnyAsync(w => w.StorySpawnId == s.SpawnId));
    }

    [Fact]
    public async Task PlanBranchPresent_ShippedStageChange_StillSplits()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-branch-split", decompositionApproved: true);

        await s.Commit(f, s.PlanBranch, PlanV1);
        Assert.Equal(1, (await Reconcile(f, s.SpawnId))!.Added);
        await MarkComplete(f, s.SpawnId, SetupAnchor);

        await s.Commit(f, s.PlanBranch, PlanV2);
        var second = await Reconcile(f, s.SpawnId);
        Assert.Equal(1, second!.SplitForDelta);
    }

    /// <summary>
    /// After the decomposition is approved the merged plan on the base is in force. A
    /// plan branch then holds a revision under way (a plan gap implementation found);
    /// its draft must not add, change or cancel workstreams until it merges.
    /// </summary>
    [Fact]
    public async Task Approved_ReadsBaseFirst_IgnoringARevisionDraftOnThePlanBranch()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-base-first", decompositionApproved: true);

        await s.Commit(f, "main", PlanV1);
        await s.Commit(f, s.PlanBranch, PlanV2);

        var report = await Reconcile(f, s.SpawnId);
        Assert.NotNull(report);
        Assert.Equal(1, report!.Added);

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var row = Assert.Single(await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == s.SpawnId).ToListAsync());
        Assert.Equal(SetupAnchor, row.PlanAnchor);
    }

    /// <summary>
    /// A stage waiting for a plan revision is paused and resumes as soon as the
    /// revision merges, so the reconcile must give it the revised dependencies while
    /// it is still paused: harness:IMPLEMENT-E2E-USING Stage 1.7 was resumed on its old
    /// ones and ran ahead of the Stage 1.10 the revision made it wait for (2026-12-08).
    /// </summary>
    [Fact]
    public async Task A_Paused_Stage_Gets_The_Revised_Dependencies_And_Stays_Paused()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-paused-deps", decompositionApproved: true);

        await s.Commit(f, "main", PlanV2);
        Assert.Equal(2, (await Reconcile(f, s.SpawnId))!.Added);
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var row = await db.Workstreams.FirstAsync(w => w.StorySpawnId == s.SpawnId && w.PlanAnchor == EndpointsAnchor);
            row.PausedFromStatus = row.Status;
            row.Status = "paused";
            row.StallReason = $"{PlanGaps.WaitingReasonPrefix}: implementation-plan.md is being revised.";
            await db.SaveChangesAsync();
        }

        var revised = PlanV2
            .Replace("- phase-foundation/stage-setup", "- phase-foundation/stage-setup\n- phase-foundation/stage-recovery")
            + """


            ## Stage 1.3: Recovery

            ### Implementation Steps
            - [ ] fix the build

            ### Dependencies
            - phase-foundation/stage-setup

            ### Test Scenarios
            """;
        await s.Commit(f, "main", revised);
        await Reconcile(f, s.SpawnId);

        using var check = f.Services.CreateScope();
        var cdb = check.ServiceProvider.GetRequiredService<ProductDbContext>();
        var endpoints = await cdb.Workstreams.AsNoTracking().SingleAsync(w => w.StorySpawnId == s.SpawnId && w.PlanAnchor == EndpointsAnchor);
        Assert.Equal("paused", endpoints.Status);
        Assert.StartsWith(PlanGaps.WaitingReasonPrefix, endpoints.StallReason);
        Assert.Contains("Recovery", endpoints.DepsJson);
    }

    private static async Task<PlanReconciler.ReconciliationReport?> Reconcile(ForgeWebApplicationFactory f, string spawnId)
    {
        using var scope = f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PlanReconciler>().ReconcileAsync(spawnId, default);
    }

    private static async Task<string?> MarkComplete(ForgeWebApplicationFactory f, string spawnId, string anchor)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var row = await db.Workstreams.FirstAsync(w => w.StorySpawnId == spawnId && w.PlanAnchor == anchor);
        row.Status = "complete";
        await db.SaveChangesAsync();
        return row.PlanContentHash;
    }

    private static async Task<Seeded> Seed(ForgeWebApplicationFactory f, string storyId, bool decompositionApproved)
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
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = s.SpawnId,
            StoryId = storyId,
            StoryTitle = storyId,
            Phase = StorySpawnPhases.Implement,
            PlanBranch = s.PlanBranch,
            BaseBranch = "main",
            DecompositionApproved = decompositionApproved,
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

        public string PlanBranch => $"story/{this.StoryId}/plan";

        public string PlanDir => $"docs/stories/{StoryPaths.Safe(this.StoryId)}";

        public async Task Commit(ForgeWebApplicationFactory f, string branch, string planMd)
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