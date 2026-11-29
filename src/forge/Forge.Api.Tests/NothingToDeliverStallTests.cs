// -----------------------------------------------------------------------
// <copyright file="NothingToDeliverStallTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Persistence;
using Forge.Api.Services;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

/// <summary>
/// A pass that leaves the workstream branch with nothing against base stalls
/// as "nothing to deliver" instead of asking the provider for an empty PR. On
/// harness:DSH-M3 stage 1.4 (2026-11-29) the stage was blocked on M1/M2
/// closure, the reviewer deferred all of it and passed an empty iteration,
/// and GitHub's 422 "No commits between main and ..." re-failed the drive 48
/// times over five hours.
/// </summary>
public sealed class NothingToDeliverStallTests
{
    private const string Deferred =
        "Deferred (outside this stage):\n"
        + "- Opening DH-S-19.md through DH-S-22.md waits for M1/M2 closure and a passing entry gate.\n"
        + "- The premature_yes fixture waits for the same entry prerequisite.\n";

    private const string PassNotes =
        "Improvements this iteration: stopped at the entry gate.\n\n"
        + "Still needs improvement: none in scope.\n\n"
        + Deferred
        + "\nWhy this score: honours the entry contract.";

    [Fact]
    public void Reason_NamesTheIterationAndCarriesTheDeferredList()
    {
        var reason = StorySpawnOrchestrator.ComposeNothingToDeliverReason(
            new DeliverableRow { Iter = 1, Score = 100, Notes = PassNotes }, "ws/x/stage-1.4", "main");

        Assert.True(StorySpawnOrchestrator.IsNothingToDeliverStall(reason));
        Assert.Contains("iteration 1 passed with score 100", reason);
        Assert.Contains("ws/x/stage-1.4 has no changes against main, so no PR was opened", reason);
        Assert.Contains("Opening DH-S-19.md through DH-S-22.md waits for M1/M2 closure", reason);
        Assert.Contains("premature_yes fixture", reason);
        Assert.DoesNotContain("Why this score", reason);
        Assert.EndsWith("Restart the stage once what it is waiting on is resolved.", reason);
    }

    [Fact]
    public void Reason_WithoutADeferredList_StillExplainsTheStall()
    {
        var reason = StorySpawnOrchestrator.ComposeNothingToDeliverReason(
            new DeliverableRow { Iter = 3, Score = 94, Notes = "Why this score: fine." }, "ws/b", "main");

        Assert.Contains("iteration 3 passed with score 94", reason);
        Assert.DoesNotContain("The reviewer deferred", reason);
    }

    [Fact]
    public void OtherStallReasons_AreNotNothingToDeliver()
    {
        Assert.False(StorySpawnOrchestrator.IsNothingToDeliverStall(null));
        Assert.False(StorySpawnOrchestrator.IsNothingToDeliverStall("Phase 75: refused to open PR"));
    }

    [Fact]
    public async Task DriveImplement_PassWithNoChanges_StallsWithoutAPrAndStaysStalled()
    {
        var f = new EmptyChangesFactory();
        try
        {
            using (f.CreateClient()) { }

            var (storyId, wsId) = await SeedPassedWorkstreamAsync(f, "WI-NTD-1");

            using (var scope = f.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<StorySpawnOrchestrator>().DriveAsync(storyId);
            }

            string firstReason;
            using (var scope = f.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
                var ws = await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == wsId);
                Assert.Equal(WorkstreamStatuses.Stalled, ws.Status);
                Assert.True(StorySpawnOrchestrator.IsNothingToDeliverStall(ws.StallReason), ws.StallReason);
                Assert.Contains("waits for M1/M2 closure", ws.StallReason);
                Assert.Equal("[]", ws.PrsJson);
                Assert.Equal(0, await db.Prs.CountAsync(p => p.Workstream == wsId));
                firstReason = ws.StallReason!;
            }

            // The next drive must not auto-heal it back into gen-eval: the
            // pass stays a pass and nothing re-runs.
            using (var scope = f.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<StorySpawnOrchestrator>().DriveAsync(storyId);
            }

            using (var scope = f.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
                var ws = await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == wsId);
                Assert.Equal(WorkstreamStatuses.Stalled, ws.Status);
                Assert.Equal(firstReason, ws.StallReason);
                var del = await db.Deliverables.AsNoTracking().SingleAsync(d => d.WorkItemId == wsId);
                Assert.Equal("pass", del.Verdict);
                Assert.DoesNotContain("AUTO-HEAL", del.Notes);
                Assert.Equal(0, await db.Prs.CountAsync(p => p.Workstream == wsId));
            }
        }
        finally
        {
            f.Dispose();
        }
    }

    private static async Task<(string StoryId, string WorkstreamId)> SeedPassedWorkstreamAsync(
        ForgeWebApplicationFactory f, string storyId)
    {
        using var scope = f.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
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

        var wsId = $"ws-{storyId}-stage-1";
        db.Workstreams.Add(new WorkstreamRow
        {
            Id = wsId, StorySpawnId = spawnId, Name = "Stage 1", Branch = $"ws/{storyId}/stage-1",
            Base = "main", Epic = storyId, Status = "active", Summary = "Stage 1 work",
            AgentsJson = "[\"E9\",\"R3\"]",
        });
        db.WorkItems.Add(new WorkItemRow
        {
            Id = wsId, Provider = "ado", Track = "dev", Type = "task", State = "active",
            Title = "Stage 1", DescriptionMd = "Stage 1 work", Priority = "med", Points = 3,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            ExecutionStatus = ExecutionStatuses.Queued,
        });
        db.Deliverables.Add(new DeliverableRow
        {
            WorkItemId = wsId, CrewId = "crew-eng", GeneratorAgentId = "E9", EvaluatorAgentId = "R3",
            Iter = 1, Score = 100, DimsJson = "{}", Verdict = "pass", Notes = PassNotes,
            GeneratorSummary = "Nothing in the repository changed; the entry gate exits 1.",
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

        await control.SaveChangesAsync();
        await db.SaveChangesAsync();
        return (storyId, wsId);
    }

    private sealed class EmptyChangesFactory : ForgeWebApplicationFactory
    {
        public EmptyChangesFactory()
            : base(new Dictionary<string, string?>
            {
                ["Forge:Stories:OrchestratorEnabled"] = "true",
                ["Forge:Stories:AutoProgressGates"] = "false",
                ["Forge:Stories:SpawnDriveInline"] = "true",
            })
        {
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IStoryArtifactStrategy>();
                services.AddSingleton<IStoryArtifactStrategy, EmptyChangesStrategy>();
            });
        }
    }

    /// <summary>The agent committed nothing: every produce returns no files.</summary>
    private sealed class EmptyChangesStrategy : IStoryArtifactStrategy
    {
        private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly DeterministicStoryArtifactStrategy inner = new();

        public Task<IReadOnlyDictionary<string, string>> ProducePlanArtifactsAsync(
            StorySpawnRow spawn, WorkItemRow story, bool forceResume = false, CancellationToken ct = default)
            => this.inner.ProducePlanArtifactsAsync(spawn, story, forceResume, ct);

        public Task<(string RepoPath, string Content)> ProduceSinglePlanArtifactAsync(
            StorySpawnRow spawn,
            WorkItemRow story,
            string docKey,
            string worktreePath,
            string planBranch,
            RepoRow? repo,
            bool forceResume = false,
            CancellationToken ct = default)
            => this.inner.ProduceSinglePlanArtifactAsync(spawn, story, docKey, worktreePath, planBranch, repo, forceResume, ct);

        public Task ResumeSingleArtifactAsync(
            StorySpawnRow spawn, WorkItemRow story, string key, bool restartFromScratch = false, CancellationToken ct = default)
            => this.inner.ResumeSingleArtifactAsync(spawn, story, key, restartFromScratch, ct);

        public Task<IReadOnlyList<DecompositionWorkstream>> ProduceDecompositionAsync(
            StorySpawnRow spawn, WorkItemRow story, CancellationToken ct = default)
            => this.inner.ProduceDecompositionAsync(spawn, story, ct);

        public Task<IReadOnlyDictionary<string, string>> ProduceWorkstreamChangesAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, CancellationToken ct = default)
            => Task.FromResult(None);

        public Task<IReadOnlyDictionary<string, string>> ReadCachedWorkstreamFilesAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, CancellationToken ct = default)
            => Task.FromResult(None);

        public Task<IReadOnlyList<ReviewComment>> ProduceReviewCommentsAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, string prId, int round, CancellationToken ct = default)
            => this.inner.ProduceReviewCommentsAsync(spawn, workstream, prId, round, ct);

        public Task<ReviewFix> ProduceReviewFixAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, ReviewCommentContext comment, CancellationToken ct = default)
            => this.inner.ProduceReviewFixAsync(spawn, workstream, comment, ct);

        public Task<IReadOnlyDictionary<string, string>> ProduceStageE2eAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, CancellationToken ct = default)
            => this.inner.ProduceStageE2eAsync(spawn, workstream, ct);

#pragma warning disable CS0618 // Obsolete legacy-drain methods.
        public Task<IReadOnlyDictionary<string, string>> ProduceQaFeatureFilesAsync(
            StorySpawnRow spawn, WorkItemRow story, IReadOnlyList<WorkstreamRow> workstreams, CancellationToken ct = default)
            => this.inner.ProduceQaFeatureFilesAsync(spawn, story, workstreams, ct);

        public Task<IReadOnlyDictionary<string, string>> ProduceStepDefinitionsAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, CancellationToken ct = default)
            => this.inner.ProduceStepDefinitionsAsync(spawn, workstream, ct);
#pragma warning restore CS0618

        public Task<IReadOnlyDictionary<string, string>> ProduceConflictResolutionAsync(
            StorySpawnRow spawn,
            WorkstreamRow workstream,
            IReadOnlyList<ConflictedFile> conflictedFiles,
            string baseBranch,
            CancellationToken ct = default)
            => this.inner.ProduceConflictResolutionAsync(spawn, workstream, conflictedFiles, baseBranch, ct);

        public Task<MergedPrScore> ScoreMergedPrAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, string mergedPrId, CancellationToken ct = default)
            => this.inner.ScoreMergedPrAsync(spawn, workstream, mergedPrId, ct);
    }
}