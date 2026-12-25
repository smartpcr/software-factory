// -----------------------------------------------------------------------
// <copyright file="ReviewFixPreMergeGateTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Text.Json;
using Forge.Api.Persistence;
using Forge.Api.Realtime;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

/// <summary>
/// A review fix commits every file it changed, and a branch review fixes
/// changed passes its gates again before it merges. harness:PORT-OPA-TO-.NET
/// stage 4.6, 2026-12-05: a fix to <c>exclusions.json</c> also fixed the
/// evaluator in two other files; only the commented file was committed, the
/// PR merged without a gate run, and opa-net main failed 18 tests, which
/// stalled stage 5.1.
/// </summary>
public sealed class ReviewFixPreMergeGateTests
{
    [Fact]
    public void A_Review_Fix_Commits_Every_File_The_Agent_Changed_And_Nothing_Else()
    {
        var root = Path.Combine(Path.GetTempPath(), "forge-rfx-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "ws");
        var worktree = Path.Combine(root, "wt");
        try
        {
            Write(worktree, "testdata/exclusions.json", "[1]");
            Write(worktree, "src/Eval.cs", "old eval");
            Write(worktree, "src/Untouched.cs", "same");

            Write(workspace, "testdata/exclusions.json", "[]");     // the commented file, changed
            Write(workspace, "src/Eval.cs", "new eval");             // another file the fix needed
            Write(workspace, "tests/NewTests.cs", "new test");       // a new file
            Write(workspace, "src/Untouched.cs", "same");            // seeded or copied, unchanged
            Write(workspace, "reply.md", "Fixed.");
            Write(workspace, ".forge-attachments/spec.md", "ref");
            Write(workspace, "src/bin/Debug/out.txt", "build output");
            File.WriteAllBytes(Path.Combine(workspace, "src", "blob.bin"), new byte[] { 1, 0, 2 });

            var files = CrewStoryArtifactStrategy.CollectReviewFixFiles(workspace, worktree);

            Assert.Equal(new[] { "src/Eval.cs", "testdata/exclusions.json", "tests/NewTests.cs" }, files.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.Equal("new eval", files["src/Eval.cs"]);

            var fix = new ReviewFix("testdata/exclusions.json", files["testdata/exclusions.json"], "Fixed.") { Files = files };
            Assert.False(fix.IsReplyOnly);
            Assert.Equal(3, fix.ChangedFiles.Count);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void A_Seeded_File_Left_Unchanged_Is_A_Reply_Only_Fix()
    {
        var root = Path.Combine(Path.GetTempPath(), "forge-rfx-" + Guid.NewGuid().ToString("N"));
        try
        {
            Write(Path.Combine(root, "wt"), "src/A.cs", "a");
            Write(Path.Combine(root, "ws"), "src/A.cs", "a");
            Write(Path.Combine(root, "ws"), "reply.md", "No change needed.");

            var files = CrewStoryArtifactStrategy.CollectReviewFixFiles(Path.Combine(root, "ws"), Path.Combine(root, "wt"));

            Assert.Empty(files);
            Assert.True(new ReviewFix(null, null, "No change needed.").IsReplyOnly);
            Assert.False(new ReviewFix("src/A.cs", "b", "Changed.").IsReplyOnly);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task A_Review_Fix_Holds_The_Merge_Until_The_Branch_Passes_Its_Gates()
    {
        using var f = new GateFactory();
        using (f.CreateClient()) { /* boot */ }
        var strategy = f.Services.GetRequiredService<GatedStrategy>();
        strategy.Fix = _ => new ReviewFix("src/Example.cs", "fixed", "Fixed it and its test.")
        {
            Files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["src/Example.cs"] = "fixed",
                ["tests/ExampleTests.cs"] = "covers the fix",
            },
        };
        strategy.Gate = _ => PreMergeGateResult.Pass;
        await SeedStoryAsync(f, "WI-PMG01");
        var (wsId, _, commentId) = await SeedOpenReviewWorkstreamAsync(f, "WI-PMG01");

        // Tick 1: the fix is committed (both files) and its comment resolved,
        // but nothing merges yet.
        await DriveAsync(f, "WI-PMG01");
        Assert.Equal("resolved", await CommentStateAsync(f, commentId));
        Assert.Equal("review", await StatusAsync(f, wsId));
        Assert.Equal(0, strategy.GateRuns);
        var git = f.Services.GetRequiredService<IStoryGitOps>();
        var branch = await BranchAsync(f, wsId);
        Assert.Equal("fixed", await git.ReadFileAsync(null, branch, "src/Example.cs"));
        Assert.Equal("covers the fix", await git.ReadFileAsync(null, branch, "tests/ExampleTests.cs"));
        Assert.Equal(1, await EventCountAsync(f, wsId, StorySpawnOrchestrator.ReviewFixCommittedKind));

        // Tick 2: the gates run on the fixed branch, pass, and the PR merges.
        await DriveAsync(f, "WI-PMG01");
        Assert.Equal(1, strategy.GateRuns);
        Assert.Equal(1, await EventCountAsync(f, wsId, StorySpawnOrchestrator.PreMergeGatePassedKind));
        // The in-memory provider merges at once, so the row may already be complete.
        Assert.Contains(await StatusAsync(f, wsId), new[] { "merging", "complete" });
    }

    [Fact]
    public async Task A_Failing_Gate_Sends_The_Pr_Back_To_The_Engineer_And_Stalls_On_The_Third_Failure()
    {
        using var f = new GateFactory();
        using (f.CreateClient()) { /* boot */ }
        var strategy = f.Services.GetRequiredService<GatedStrategy>();
        strategy.Fix = n => new ReviewFix("src/Example.cs", $"attempt {n}", $"Attempt {n}.");
        strategy.Gate = _ => new PreMergeGateResult(false, "test", "dotnet test X.sln", "  Failed A5 conformance gate [3 s]");
        await SeedStoryAsync(f, "WI-PMG02");
        var (wsId, prId, _) = await SeedOpenReviewWorkstreamAsync(f, "WI-PMG02");

        for (var tick = 0; tick < 6 && await StatusAsync(f, wsId) != WorkstreamStatuses.Stalled; tick++)
        {
            await DriveAsync(f, "WI-PMG02");
            Assert.NotEqual("merging", await StatusAsync(f, wsId));
        }

        Assert.Equal(WorkstreamStatuses.Stalled, await StatusAsync(f, wsId));
        Assert.Equal(StorySpawnOrchestrator.MaxPreMergeGateFailures, strategy.GateRuns);
        Assert.Contains("failed 3 times in a row after review fixes", await StallReasonAsync(f, wsId));

        // The first two failures went back to the engineer as PR comments
        // carrying the failing test; each was fixed (a new commit) before the
        // gates ran again.
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var gateComments = await db.PrComments.AsNoTracking()
            .Where(c => c.PrId == prId && c.Body.Contains("gate fails on this branch"))
            .ToListAsync();
        Assert.Equal(2, gateComments.Count);
        Assert.All(gateComments, c => Assert.Contains("Failed A5 conformance gate", c.Body));
        Assert.Equal(3, strategy.FixRuns);
    }

    // harness:DSH-M5 stage 6.2, 2026-12-23: the branch conflicted with main, the
    // gate ran on it unmerged and failed in tests it did not own, and the stall
    // reason sent the operator after those tests instead of the conflict.
    [Fact]
    public async Task A_Base_Conflict_That_Stays_Unresolved_Stalls_With_The_Conflicted_Files_And_No_Gate_Comment()
    {
        using var f = new GateFactory();
        using (f.CreateClient()) { /* boot */ }
        var strategy = f.Services.GetRequiredService<GatedStrategy>();
        strategy.Fix = n => new ReviewFix("src/Example.cs", $"attempt {n}", $"Attempt {n}.");
        strategy.Gate = _ => new PreMergeGateResult(false, "base-merge", "git merge origin/main", "the resolver left conflict markers")
        {
            BaseConflictFiles = new[] { "src/boot/builtin.go", "testdata/census.golden" },
        };
        await SeedStoryAsync(f, "WI-PMG04");
        var (wsId, prId, _) = await SeedOpenReviewWorkstreamAsync(f, "WI-PMG04");

        for (var tick = 0; tick < 4 && await StatusAsync(f, wsId) != WorkstreamStatuses.Stalled; tick++)
        {
            await DriveAsync(f, "WI-PMG04");
            Assert.NotEqual("merging", await StatusAsync(f, wsId));
        }

        Assert.Equal(WorkstreamStatuses.Stalled, await StatusAsync(f, wsId));
        Assert.Equal(1, strategy.GateRuns);
        var reason = await StallReasonAsync(f, wsId);
        Assert.Contains("conflicts with main in src/boot/builtin.go, testdata/census.golden", reason);
        Assert.Contains("the resolver left conflict markers", reason);
        Assert.Contains("the pre-merge gates did not run", reason);
        Assert.DoesNotContain("outside this PR's changes", reason);

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        Assert.False(await db.PrComments.AsNoTracking().AnyAsync(c => c.PrId == prId && c.Body.Contains("gate fails on this branch")));
        Assert.Equal(1, strategy.FixRuns);
    }

    [Fact]
    public async Task An_Operator_Retry_Gives_The_Branch_A_New_Set_Of_Attempts()
    {
        using var f = new GateFactory();
        using (f.CreateClient()) { /* boot */ }
        var strategy = f.Services.GetRequiredService<GatedStrategy>();
        strategy.Fix = n => new ReviewFix("src/Example.cs", $"attempt {n}", $"Attempt {n}.");
        strategy.Gate = _ => new PreMergeGateResult(false, "test", "dotnet test X.sln", "  Failed A5 conformance gate [3 s]");
        await SeedStoryAsync(f, "WI-PMG03");
        var (wsId, _, _) = await SeedOpenReviewWorkstreamAsync(f, "WI-PMG03");

        for (var tick = 0; tick < 6 && await StatusAsync(f, wsId) != WorkstreamStatuses.Stalled; tick++)
        {
            await DriveAsync(f, "WI-PMG03");
        }

        Assert.Equal(WorkstreamStatuses.Stalled, await StatusAsync(f, wsId));

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        Assert.Equal(StorySpawnOrchestrator.MaxPreMergeGateFailures, await StorySpawnOrchestrator.PriorPreMergeGateFailuresAsync(db, wsId, default));

        var actions = (Forge.Api.Services.OperatorActionService)scope.ServiceProvider.GetRequiredService<Forge.Api.Services.IOperatorActionService>();
        var retry = await actions.RetryAuthorizedAsync(wsId, "operator", default);
        Assert.True(retry.Ok, retry.Detail);

        Assert.Equal(1, await EventCountAsync(f, wsId, StorySpawnOrchestrator.OperatorRetryKind));
        Assert.Equal(0, await StorySpawnOrchestrator.PriorPreMergeGateFailuresAsync(db, wsId, default));

        // A failure after the Retry is the first of three again; a pass ends the row.
        db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow { WorkItemId = wsId, Kind = StorySpawnOrchestrator.PreMergeGateFailedKind, PayloadJson = "{}" });
        await db.SaveChangesAsync();
        Assert.Equal(1, await StorySpawnOrchestrator.PriorPreMergeGateFailuresAsync(db, wsId, default));

        db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow { WorkItemId = wsId, Kind = StorySpawnOrchestrator.PreMergeGatePassedKind, PayloadJson = "{}" });
        await db.SaveChangesAsync();
        Assert.Equal(0, await StorySpawnOrchestrator.PriorPreMergeGateFailuresAsync(db, wsId, default));
    }

    [Fact]
    public void The_Merge_Decision_Events_Are_Never_Evicted()
    {
        Assert.Contains(StorySpawnOrchestrator.ReviewFixCommittedKind, TaskChannel.NeverEvictKinds);
        Assert.Contains(StorySpawnOrchestrator.PreMergeGatePassedKind, TaskChannel.NeverEvictKinds);
        Assert.Contains(StorySpawnOrchestrator.PreMergeGateFailedKind, TaskChannel.NeverEvictKinds);
        Assert.Contains(StorySpawnOrchestrator.OperatorRetryKind, TaskChannel.NeverEvictKinds);
    }

    private static void Write(string root, string rel, string content)
    {
        var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static async Task SeedStoryAsync(ForgeWebApplicationFactory factory, string id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        db.WorkItems.Add(new WorkItemRow
        {
            Id = id,
            Provider = "ado",
            Track = "dev",
            Type = "feature",
            State = "active",
            Title = "pre-merge gate",
            Priority = "med",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    // A spawn at review with one workstream at review: an open PR, a live
    // in-memory branch and one active reviewer comment. Seeded directly (the
    // spawn HTTP API now needs a paired operator session).
    private static async Task<(string wsId, string prId, long commentId)> SeedOpenReviewWorkstreamAsync(
        ForgeWebApplicationFactory f, string storyId)
    {
        var spawnId = $"spawn-{StoryPaths.Safe(storyId)}";
        var wsId = $"ws-{storyId.ToLowerInvariant()}-ws1";
        var prId = $"pr-ws1-{storyId}";
        long commentId;
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var git = scope.ServiceProvider.GetRequiredService<IStoryGitOps>();
            db.StorySpawns.Add(new StorySpawnRow
            {
                Id = spawnId,
                StoryId = storyId,
                StoryTitle = "pre-merge gate",
                Phase = StorySpawnPhases.Review,
                BaseBranch = "main",
            });
            foreach (var fileName in new[] { "tech-spec.md", "architecture.md", "implementation-plan.md", "e2e-scenarios.md" })
            {
                db.Deliverables.Add(new DeliverableRow
                {
                    WorkItemId = $"plan-doc:{spawnId}:{fileName}",
                    CrewId = "crew-arch",
                    GeneratorAgentId = "G",
                    EvaluatorAgentId = "E",
                    Iter = 4,
                    Score = 92,
                    DimsJson = "{}",
                    Verdict = "pass",
                    Notes = string.Empty,
                    GeneratorSummary = string.Empty,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            }

            var ws = new WorkstreamRow
            {
                Id = wsId,
                StorySpawnId = spawnId,
                Name = "ws1",
                Epic = storyId,
                Branch = $"ws/{storyId}/ws1",
                Base = "main",
                Status = "review",
                PrsJson = JsonSerializer.Serialize(new[] { prId }),
                AgentsJson = "[\"eng-1\",\"eval-1\"]",
                CardsJson = "[]",
                DepsJson = "[]",
            };
            db.Workstreams.Add(ws);
            await git.EnsureBranchAsync(repo: null, branch: ws.Branch, baseBranch: "main");
            db.Prs.Add(new PrRow
            {
                Id = prId,
                Col = "open",
                IsActive = true,
                Branch = ws.Branch,
                Base = "main",
                Title = $"[impl] {ws.Name}",
                Workstream = wsId,
            });
            var row = new PrCommentRow
            {
                PrId = prId,
                ProviderCommentId = $"upstream-{Guid.NewGuid():N}",
                ThreadId = $"thread-{Guid.NewGuid():N}",
                AuthorId = "human-reviewer",
                AuthorKind = "user",
                Body = "These exclusions hide evaluator bugs; fix them.",
                FilePath = "src/Example.cs",
                Line = 42,
                State = "active",
                RequiresAttention = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            db.PrComments.Add(row);
            await db.SaveChangesAsync();
            commentId = row.Id;
        }

        return (wsId, prId, commentId);
    }

    private static async Task DriveAsync(ForgeWebApplicationFactory f, string storyId)
    {
        using var scope = f.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<StorySpawnOrchestrator>().DriveAsync(storyId);
    }

    private static async Task<string> CommentStateAsync(ForgeWebApplicationFactory f, long commentId)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return (await db.PrComments.AsNoTracking().FirstAsync(pc => pc.Id == commentId)).State;
    }

    private static async Task<string> StatusAsync(ForgeWebApplicationFactory f, string wsId)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return (await db.Workstreams.AsNoTracking().FirstAsync(w => w.Id == wsId)).Status;
    }

    private static async Task<string> StallReasonAsync(ForgeWebApplicationFactory f, string wsId)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return (await db.Workstreams.AsNoTracking().FirstAsync(w => w.Id == wsId)).StallReason ?? string.Empty;
    }

    private static async Task<string> BranchAsync(ForgeWebApplicationFactory f, string wsId)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return (await db.Workstreams.AsNoTracking().FirstAsync(w => w.Id == wsId)).Branch;
    }

    private static async Task<int> EventCountAsync(ForgeWebApplicationFactory f, string wsId, string kind)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return await db.TaskTranscriptEvents.CountAsync(e => e.WorkItemId == wsId && e.Kind == kind);
    }

    /// <summary>
    /// The deterministic strategy with a scripted review fix and pre-merge
    /// gate; every other step delegates.
    /// </summary>
    private sealed class GatedStrategy : IStoryArtifactStrategy
    {
        private readonly DeterministicStoryArtifactStrategy inner;
        private int fixRuns;
        private int gateRuns;

        public GatedStrategy(DeterministicStoryArtifactStrategy inner) => this.inner = inner;

        public Func<int, ReviewFix> Fix { get; set; } = _ => new ReviewFix(null, null, "No change.");

        public Func<int, PreMergeGateResult> Gate { get; set; } = _ => PreMergeGateResult.Pass;

        public int FixRuns => this.fixRuns;

        public int GateRuns => this.gateRuns;

        public Task<ReviewFix> ProduceReviewFixAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, ReviewCommentContext comment, CancellationToken ct = default) =>
            Task.FromResult(this.Fix(Interlocked.Increment(ref this.fixRuns)));

        public Task<PreMergeGateResult> RunPreMergeGatesAsync(
            StorySpawnRow spawn, WorkstreamRow workstream, CancellationToken ct = default) =>
            Task.FromResult(this.Gate(Interlocked.Increment(ref this.gateRuns)));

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

    private sealed class GateFactory : ForgeWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IStoryArtifactStrategy>();
                services.AddSingleton<DeterministicStoryArtifactStrategy>();
                services.AddSingleton(sp => new GatedStrategy(sp.GetRequiredService<DeterministicStoryArtifactStrategy>()));
                services.AddSingleton<IStoryArtifactStrategy>(sp => sp.GetRequiredService<GatedStrategy>());
            });
        }
    }
}