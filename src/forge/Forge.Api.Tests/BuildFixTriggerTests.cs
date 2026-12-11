// -----------------------------------------------------------------------
// <copyright file="BuildFixTriggerTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// A failed PR build gets no build-fix run when its stage is stalled or when
/// every failed job also fails on the PR's base branch. Harness stage 6.2-e2e
/// (PR opa-net#158, 2026-12-11) was stalled, and its three failed
/// <c>e2e-compose</c> jobs failed on every recent main run too, yet a
/// build-fix was queued for it.
/// </summary>
public sealed class BuildFixTriggerTests
{
    private const string PrBranch = "ws/harness/stage-6-2-e2e";
    private const string Workflow = "101";

    private static readonly RepoRow Repo = new() { Id = "r1", ProductId = "p", Kind = "github", RemoteUrl = "u", DisplayName = "r1", CloneRoot = "c" };

    private static readonly BuildRow PrBuild = new()
    {
        Id = 1129,
        Provider = "github",
        ProviderBuildId = "pr-run",
        PipelineId = Workflow,
        PipelineName = "E2E - Designer Host",
        Branch = PrBranch,
        State = "failed",
    };

    [Fact]
    public async Task A_Job_That_Also_Fails_On_The_Base_Branch_Gets_No_Build_Fix()
    {
        var runner = new FakeRunner();
        runner.Runs["main"] = new[]
        {
            Run("main-new", Workflow, "running", "2026-12-11T20:38:36Z"),
            Run("main-1", Workflow, "failed", "2026-12-11T20:13:03Z"),
            Run("main-0", Workflow, "succeeded", "2026-12-11T19:00:00Z"),
        };
        runner.FailedJobs["main-1"] = new[] { "e2e-compose (designer-host)" };

        var baseRun = await BuildSyncJob.FindSameFailuresOnBaseAsync(
            runner, Repo, "main", PrBuild, new[] { "e2e-compose (designer-host)" }, null, CancellationToken.None);

        Assert.NotNull(baseRun);
        Assert.Equal("main-1", baseRun!.ProviderBuildId);
    }

    [Fact]
    public async Task A_Job_That_Passes_On_The_Base_Branch_Gets_A_Build_Fix()
    {
        var runner = new FakeRunner();
        runner.Runs["main"] = new[]
        {
            Run("main-1", Workflow, "succeeded", "2026-12-11T20:13:03Z"),
            Run("main-0", Workflow, "failed", "2026-12-11T19:00:00Z"),
        };
        runner.FailedJobs["main-0"] = new[] { "e2e-compose (designer-host)" };

        var baseRun = await BuildSyncJob.FindSameFailuresOnBaseAsync(
            runner, Repo, "main", PrBuild, new[] { "e2e-compose (designer-host)" }, null, CancellationToken.None);

        Assert.Null(baseRun);
    }

    [Fact]
    public async Task A_Pr_That_Fails_A_Job_The_Base_Branch_Passes_Gets_A_Build_Fix()
    {
        var runner = new FakeRunner();
        runner.Runs["main"] = new[] { Run("main-1", Workflow, "failed", "2026-12-11T20:13:03Z") };
        runner.FailedJobs["main-1"] = new[] { "e2e-compose (designer-host)" };

        var baseRun = await BuildSyncJob.FindSameFailuresOnBaseAsync(
            runner,
            Repo,
            "main",
            PrBuild,
            new[] { "e2e-compose (designer-host)", "e2e (ubuntu-latest, Release)" },
            null,
            CancellationToken.None);

        Assert.Null(baseRun);
    }

    [Fact]
    public async Task Without_A_Base_Branch_Or_Failed_Job_Names_The_Build_Fix_Runs_And_Nothing_Is_Fetched()
    {
        var runner = new FakeRunner();

        Assert.Null(await BuildSyncJob.FindSameFailuresOnBaseAsync(
            runner, Repo, null, PrBuild, new[] { "e2e-compose (designer-host)" }, null, CancellationToken.None));
        Assert.Null(await BuildSyncJob.FindSameFailuresOnBaseAsync(
            runner, Repo, "main", PrBuild, Array.Empty<string>(), null, CancellationToken.None));
        Assert.Null(await BuildSyncJob.FindSameFailuresOnBaseAsync(
            runner, Repo, PrBranch, PrBuild, new[] { "e2e-compose (designer-host)" }, null, CancellationToken.None));
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task A_Provider_Error_Lets_The_Build_Fix_Run()
    {
        var runner = new FakeRunner { Throw = true };

        var baseRun = await BuildSyncJob.FindSameFailuresOnBaseAsync(
            runner, Repo, "main", PrBuild, new[] { "e2e-compose (designer-host)" }, null, CancellationToken.None);

        Assert.Null(baseRun);
    }

    [Fact]
    public void The_Base_Run_Compared_Is_The_Newest_Finished_Run_Of_The_Same_Pipeline()
    {
        var runs = new[]
        {
            Run("other-pipeline", "202", "failed", "2026-12-11T21:00:00Z"),
            Run("cancelled", Workflow, "canceled", "2026-12-11T20:50:00Z"),
            Run("queued", Workflow, "queued", "2026-12-11T20:45:00Z"),
            Run(PrBuild.ProviderBuildId, Workflow, "failed", "2026-12-11T20:40:00Z"),
            Run("older", Workflow, "failed", "2026-12-11T19:00:00Z"),
            Run("newest-verdict", Workflow, "partially-succeeded", "2026-12-11T20:30:00Z"),
        };

        var latest = BuildSyncJob.LatestFinishedRun(runs, Workflow, "E2E - Designer Host", PrBuild.ProviderBuildId);

        Assert.Equal("newest-verdict", latest?.ProviderBuildId);
    }

    [Fact]
    public void Without_A_Pipeline_Id_Runs_Are_Matched_By_Pipeline_Name()
    {
        var runs = new[]
        {
            Run("by-name", null, "failed", "2026-12-11T20:00:00Z", "E2E - Designer Host"),
            Run("other-name", null, "failed", "2026-12-11T21:00:00Z", "E2E - Bundles and CLI"),
        };

        var latest = BuildSyncJob.LatestFinishedRun(runs, null, "E2E - Designer Host", "pr-run");

        Assert.Equal("by-name", latest?.ProviderBuildId);
    }

    [Fact]
    public async Task Only_A_Stalled_Stage_Counts_As_Stalled()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
        foreach (var stmt in db.Database.GenerateCreateScript().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (stmt.Trim().Length > 0)
            {
                await db.Database.ExecuteSqlRawAsync(stmt.Trim());
            }
        }

        db.Workstreams.Add(new WorkstreamRow { Id = "ws-stalled", Name = "a", Status = "stalled" });
        db.Workstreams.Add(new WorkstreamRow { Id = "ws-active", Name = "b", Status = "active" });
        await db.SaveChangesAsync();

        Assert.True(await BuildSyncJob.IsStageStalledAsync(db, "ws-stalled", CancellationToken.None));
        Assert.False(await BuildSyncJob.IsStageStalledAsync(db, "ws-active", CancellationToken.None));
        Assert.False(await BuildSyncJob.IsStageStalledAsync(db, "plan-doc:spawn-x:plan.md", CancellationToken.None));
    }

    private static BuildSyncSnapshot Run(string id, string? pipelineId, string state, string startedAt, string? pipelineName = "E2E - Designer Host")
        => new("github", id, pipelineId, pipelineName, state, null, null, "main", $"https://example.test/runs/{id}", startedAt, null);

    private sealed class FakeRunner : IBuildSyncRunner
    {
        public Dictionary<string, IReadOnlyList<BuildSyncSnapshot>> Runs { get; } = new();

        public Dictionary<string, string[]> FailedJobs { get; } = new();

        public bool Throw { get; init; }

        public int Calls { get; private set; }

        public string Provider => "github";

        public bool IsConfigured => true;

        public Task<IReadOnlyList<BuildSyncSnapshot>> ListBuildsForBranchAsync(RepoRow repo, string branch, CancellationToken ct)
        {
            this.Calls++;
            if (this.Throw) throw new InvalidOperationException("GitHub is down");
            return Task.FromResult(this.Runs.TryGetValue(branch, out var runs) ? runs : Array.Empty<BuildSyncSnapshot>());
        }

        public Task<IReadOnlyList<BuildStageSnapshot>> FetchStageDetailAsync(RepoRow repo, string providerBuildId, CancellationToken ct)
        {
            this.Calls++;
            var jobs = this.FailedJobs.TryGetValue(providerBuildId, out var names) ? names : Array.Empty<string>();
            IReadOnlyList<BuildStageSnapshot> stages = jobs
                .Select((n, i) => new BuildStageSnapshot($"job-{i}", n, i, "completed", "failure", null, null, null, string.Empty, 0))
                .ToList();
            return Task.FromResult(stages);
        }

        public Task<IReadOnlyList<BuildArtifactSnapshot>> ListArtifactsAsync(RepoRow repo, string providerBuildId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<BuildArtifactSnapshot>>(Array.Empty<BuildArtifactSnapshot>());
    }
}