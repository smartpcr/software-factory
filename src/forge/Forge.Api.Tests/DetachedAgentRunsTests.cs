// -----------------------------------------------------------------------
// <copyright file="DetachedAgentRunsTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Text.Json;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

/// <summary>
/// With <c>Forge:Stories:DetachAgentRuns</c> (the production default) a drive
/// starts agent work and goes on. harness:DSH-M4, 2026-12-06: the drive waited
/// for stage 10.3's review fix, so stage 10.4-e2e, whose run a restart had
/// killed, was not dispatched again until that fix ended.
/// </summary>
public sealed class DetachedAgentRunsTests
{
    private const string StoryId = "WI-DETACH01";

    [Fact]
    public async Task A_Running_Review_Fix_Neither_Holds_The_Drive_Nor_Runs_Twice()
    {
        using var f = new DetachFactory();
        using (f.CreateClient()) { /* boot */ }
        var strategy = f.Services.GetRequiredService<BlockingFixStrategy>();
        var (reviewWsId, readyWsId, commentId) = await SeedAsync(f);

        // The drive returns while the fix agent is still working.
        var drive = DriveAsync(f);
        Assert.Same(drive, await Task.WhenAny(drive, Task.Delay(TimeSpan.FromSeconds(30))));
        await drive;
        Assert.True(await strategy.FixStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        // Meanwhile the ready impl workstream was dispatched.
        Assert.True(await EventuallyAsync(async () => await EventCountAsync(f, readyWsId, ImplSpawnGuard.SpawnStartedKind) > 0));

        // A later tick leaves the running fix alone.
        await DriveAsync(f);
        Assert.Equal(1, strategy.FixRuns);
        Assert.Equal("active", await CommentStateAsync(f, commentId));

        // Once the fix ends, its comment is resolved and the workstream is free again.
        strategy.Release.SetResult();
        Assert.True(await EventuallyAsync(async () => await CommentStateAsync(f, commentId) == "resolved"));
        var orchestrator = f.Services.GetRequiredService<StorySpawnOrchestrator>();
        Assert.True(await EventuallyAsync(() => Task.FromResult(!orchestrator.IsWorkstreamRunActive(reviewWsId))));
        Assert.Equal(1, strategy.FixRuns);
    }

    [Fact]
    public void Tests_Wait_For_The_Work_A_Tick_Starts()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot */ }
        Assert.False(f.Services.GetRequiredService<StorySpawnOrchestrator>().DetachAgentRuns);
    }

    private static async Task<bool> EventuallyAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await condition()) return true;
            await Task.Delay(100);
        }

        return false;
    }

    // A spawn at review with two workstreams: ws1 at review with an open PR and
    // one active reviewer comment, ws2 planned with no dependencies.
    private static async Task<(string reviewWsId, string readyWsId, long commentId)> SeedAsync(ForgeWebApplicationFactory f)
    {
        var spawnId = $"spawn-{StoryPaths.Safe(StoryId)}";
        var reviewWsId = "ws-detach01-review";
        var readyWsId = "ws-detach01-ready";
        var prId = "pr-detach01";
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var git = scope.ServiceProvider.GetRequiredService<IStoryGitOps>();
        db.WorkItems.Add(new WorkItemRow
        {
            Id = StoryId, Provider = "ado", Track = "dev", Type = "feature", State = "active", Title = "detach",
            Priority = "med", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = spawnId, StoryId = StoryId, StoryTitle = "detach", Phase = StorySpawnPhases.Review, BaseBranch = "main",
            DecompositionApproved = true, StoryPoints = 3, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        foreach (var fileName in new[] { "tech-spec.md", "architecture.md", "implementation-plan.md", "e2e-scenarios.md" })
        {
            db.Deliverables.Add(new DeliverableRow
            {
                WorkItemId = $"plan-doc:{spawnId}:{fileName}", CrewId = "crew-arch", GeneratorAgentId = "G", EvaluatorAgentId = "E",
                Iter = 4, Score = 92, DimsJson = "{}", Verdict = "pass", Notes = string.Empty, GeneratorSummary = string.Empty,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        db.Workstreams.Add(new WorkstreamRow
        {
            Id = reviewWsId, StorySpawnId = spawnId, Name = "review", Epic = StoryId, Branch = $"ws/{StoryId}/review", Base = "main",
            Status = "review", PrsJson = JsonSerializer.Serialize(new[] { prId }), AgentsJson = "[\"eng-1\",\"eval-1\"]",
            CardsJson = "[]", DepsJson = "[]", Sort = 0,
        });
        db.Workstreams.Add(new WorkstreamRow
        {
            Id = readyWsId, StorySpawnId = spawnId, Name = "ready", Epic = StoryId, Branch = $"ws/{StoryId}/ready", Base = "main",
            Status = "planning", PrsJson = "[]", AgentsJson = "[]", CardsJson = "[]", DepsJson = "[]", Sort = 1,
        });
        await git.EnsureBranchAsync(repo: null, branch: $"ws/{StoryId}/review", baseBranch: "main");
        db.Prs.Add(new PrRow
        {
            Id = prId, Col = "open", IsActive = true, Branch = $"ws/{StoryId}/review", Base = "main", Title = "[impl] review",
            Workstream = reviewWsId,
        });
        var comment = new PrCommentRow
        {
            PrId = prId, ProviderCommentId = $"upstream-{Guid.NewGuid():N}", ThreadId = $"thread-{Guid.NewGuid():N}",
            AuthorId = "human-reviewer", AuthorKind = "user", Body = "Handle the empty case.", FilePath = "src/A.cs", Line = 3,
            State = "active", RequiresAttention = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.PrComments.Add(comment);
        await db.SaveChangesAsync();
        return (reviewWsId, readyWsId, comment.Id);
    }

    private static async Task DriveAsync(ForgeWebApplicationFactory f)
    {
        using var scope = f.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<StorySpawnOrchestrator>().DriveAsync(StoryId);
    }

    private static async Task<string> CommentStateAsync(ForgeWebApplicationFactory f, long commentId)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return (await db.PrComments.AsNoTracking().FirstAsync(c => c.Id == commentId)).State;
    }

    private static async Task<int> EventCountAsync(ForgeWebApplicationFactory f, string wsId, string kind)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return await db.TaskTranscriptEvents.CountAsync(e => e.WorkItemId == wsId && e.Kind == kind);
    }

    /// <summary>The deterministic strategy, with a review fix that works until the test releases it.</summary>
    private sealed class BlockingFixStrategy : IStoryArtifactStrategy
    {
        private readonly DeterministicStoryArtifactStrategy inner;
        private int fixRuns;

        public BlockingFixStrategy(DeterministicStoryArtifactStrategy inner) => this.inner = inner;

        public TaskCompletionSource<bool> FixStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int FixRuns => this.fixRuns;

        public async Task<ReviewFix> ProduceReviewFixAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, ReviewCommentContext comment, CancellationToken ct = default)
        {
            Interlocked.Increment(ref this.fixRuns);
            this.FixStarted.TrySetResult(true);
            await this.Release.Task.WaitAsync(ct);
            return new ReviewFix(null, null, "Handled.");
        }

        public Task<PreMergeGateResult> RunPreMergeGatesAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, CancellationToken ct = default) =>
            Task.FromResult(PreMergeGateResult.Pass);

        public Task<IReadOnlyDictionary<string, string>> ProducePlanArtifactsAsync(
            StorySpawnRow spawn, WorkItemRow story, bool forceResume = false, CancellationToken ct = default)
            => this.inner.ProducePlanArtifactsAsync(spawn, story, forceResume, ct);

        public Task<(string RepoPath, string Content)> ProduceSinglePlanArtifactAsync(
            StorySpawnRow spawn, WorkItemRow story, string docKey, string worktreePath,
            string planBranch, RepoRow? repo, bool forceResume = false, CancellationToken ct = default)
            => this.inner.ProduceSinglePlanArtifactAsync(spawn, story, docKey, worktreePath, planBranch, repo, forceResume, ct);

        public Task ResumeSingleArtifactAsync(
            StorySpawnRow spawn, WorkItemRow story, string key, bool restartFromScratch = false, CancellationToken ct = default)
            => this.inner.ResumeSingleArtifactAsync(spawn, story, key, restartFromScratch, ct);

        public Task<IReadOnlyList<DecompositionWorkstream>> ProduceDecompositionAsync(
            StorySpawnRow spawn, WorkItemRow story, CancellationToken ct = default)
            => this.inner.ProduceDecompositionAsync(spawn, story, ct);

        public Task<IReadOnlyDictionary<string, string>> ProduceWorkstreamChangesAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, CancellationToken ct = default)
            => this.inner.ProduceWorkstreamChangesAsync(spawn, workstream, ct);

        public Task<IReadOnlyDictionary<string, string>> ReadCachedWorkstreamFilesAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, CancellationToken ct = default)
            => this.inner.ReadCachedWorkstreamFilesAsync(spawn, workstream, ct);

        public Task<IReadOnlyList<ReviewComment>> ProduceReviewCommentsAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, string prId, int round, CancellationToken ct = default)
            => this.inner.ProduceReviewCommentsAsync(spawn, workstream, prId, round, ct);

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
            StorySpawnRow spawn, WorkstreamRow workstream, IReadOnlyList<ConflictedFile> conflictedFiles,
            string baseBranch, CancellationToken ct = default)
            => this.inner.ProduceConflictResolutionAsync(spawn, workstream, conflictedFiles, baseBranch, ct);

        public Task<MergedPrScore> ScoreMergedPrAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, string mergedPrId, CancellationToken ct = default)
            => this.inner.ScoreMergedPrAsync(spawn, workstream, mergedPrId, ct);
    }

    private sealed class DetachFactory : ForgeWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Forge:Stories:DetachAgentRuns", "true");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IStoryArtifactStrategy>();
                services.AddSingleton<DeterministicStoryArtifactStrategy>();
                services.AddSingleton(sp => new BlockingFixStrategy(sp.GetRequiredService<DeterministicStoryArtifactStrategy>()));
                services.AddSingleton<IStoryArtifactStrategy>(sp => sp.GetRequiredService<BlockingFixStrategy>());
            });
        }
    }
}