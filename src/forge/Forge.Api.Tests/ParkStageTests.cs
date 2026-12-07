// -----------------------------------------------------------------------
// <copyright file="ParkStageTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Text.Json;
using Forge.Api.Persistence;
using Forge.Api.Services;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// A park answer that waits for product work nobody owns adds that work as a stage:
/// the plan edit (<see cref="ParkStagePlan"/>), the question field that carries the
/// proposal (<see cref="OpenQuestionsExtractor"/>), and the full path through
/// <see cref="ParkStageService"/>: land the stage, reconcile it into a workstream,
/// and retry the parked workstream when the stage and its E2E are complete.
/// </summary>
[Collection("Phase28")]
public class ParkStageTests
{
    private const string Choice = "Pause until a product stage wires it";
    private const string SetupAnchor = "phase-foundation/stage-setup";
    private const string EndpointsAnchor = "phase-foundation/stage-endpoints";
    private const string NewAnchor = "phase-foundation/stage-zone-source-wiring";

    private const string Plan = """
        ---
        title: "Park stage"
        ---

        # Phase 1: Foundation

        ## Dependencies
        - _none — start phase_

        ## Stage 1.1: Setup

        ### Implementation Steps
        - [x] scaffold

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.2: Endpoints

        ### Implementation Steps
        - [ ] add route

        ### Dependencies
        - phase-foundation/stage-setup

        ### Test Scenarios
        - [ ] Scenario: route answers -- Given the host, When GET /, Then 200 [proof: in-process; deps: none]

        # Phase 2: Release

        ## Dependencies
        - phase-foundation

        ## Stage 2.1: Ship

        ### Implementation Steps
        - [ ] publish

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios
        """;

    private static readonly QuestionOptions.ParkStageProposal Proposal = new(
        Choice,
        "Zone Source Wiring",
        new[] { "Report the zone data source in `dsh status`", "- [ ] Add its local test" },
        new[] { "Scenario: status names the source -- Given a host, When `dsh status` runs, Then it prints `zone data: <source>` [proof: in-process; deps: none]" });

    [Fact]
    public void Insert_AddsStageAtPhaseEnd_AndParkedStageDependsOnIt()
    {
        var r = ParkStagePlan.Insert(Plan, EndpointsAnchor, Proposal, "zone-source");

        Assert.Null(r.Error);
        Assert.True(r.Changed);
        Assert.Equal(NewAnchor, r.StageAnchor);
        var md = r.PlanMarkdown!;
        Assert.True(md.IndexOf("## Stage 1.3: Zone Source Wiring", StringComparison.Ordinal) < md.IndexOf("# Phase 2:", StringComparison.Ordinal));

        var stages = PlanParser.Parse(md).AllStages().ToList();
        var added = Assert.Single(stages, s => s.Anchor == NewAnchor);
        Assert.Equal(new[] { SetupAnchor }, added.Dependencies);
        Assert.Equal(new[] { "Report the zone data source in `dsh status`", "Add its local test" }, added.Steps.Select(s => s.Text));
        Assert.Single(added.TestScenarios);
        Assert.Equal(new[] { SetupAnchor, NewAnchor }, stages.Single(s => s.Anchor == EndpointsAnchor).Dependencies);
    }

    [Fact]
    public void Insert_IsIdempotent()
    {
        var once = ParkStagePlan.Insert(Plan, EndpointsAnchor, Proposal, "zone-source").PlanMarkdown!;
        var twice = ParkStagePlan.Insert(once, EndpointsAnchor, Proposal, "zone-source");

        Assert.Null(twice.Error);
        Assert.False(twice.Changed);
        Assert.Equal(NewAnchor, twice.StageAnchor);
        Assert.Equal(once, twice.PlanMarkdown);
    }

    [Fact]
    public void Insert_ForAStartStage_ReplacesTheStartMarker()
    {
        var r = ParkStagePlan.Insert(Plan, "phase-release/stage-ship", Proposal with { Title = "Signing Key" }, "key");

        Assert.Null(r.Error);
        var stages = PlanParser.Parse(r.PlanMarkdown!).AllStages().ToList();
        var ship = stages.Single(s => s.Anchor == "phase-release/stage-ship");
        Assert.False(ship.IsStartStage);
        Assert.Equal(new[] { "phase-release/stage-signing-key" }, ship.Dependencies);
        Assert.True(stages.Single(s => s.Anchor == "phase-release/stage-signing-key").IsStartStage);
    }

    [Fact]
    public void Insert_RefusesAnUnknownStageAndATitleUsedInAnotherPhase()
    {
        Assert.NotNull(ParkStagePlan.Insert(Plan, "phase-foundation/stage-nope", Proposal, "q").Error);
        Assert.NotNull(ParkStagePlan.Insert(Plan, EndpointsAnchor, Proposal with { Title = "Ship" }, "q").Error);
    }

    [Fact]
    public void Extractor_KeepsAParkStageOnlyForAParkChoice()
    {
        static string Block(string parkChoice) => $$"""
            ```json open-questions
            { "openQuestions": [ { "id": "zone-source", "text": "Who wires it?", "type": "choice",
              "choices": ["{{Choice}}", "Drop the assertion"], "parks": ["{{Choice}}"],
              "parkStage": { "choice": "{{parkChoice}}", "title": "Zone Source Wiring", "steps": ["wire it"], "scenarios": ["Scenario: s"] } } ] }
            ```
            """;

        var kept = OpenQuestionsExtractor.Extract(Block(Choice)).Single();
        var proposal = QuestionOptions.ReadParkStage(kept.ExplanationJson);
        Assert.NotNull(proposal);
        Assert.Equal("Zone Source Wiring", proposal!.Title);
        Assert.Equal(new[] { "wire it" }, proposal.Steps);

        var dropped = OpenQuestionsExtractor.Extract(Block("Drop the assertion")).Single();
        Assert.Null(QuestionOptions.ReadParkStage(dropped.ExplanationJson));
    }

    [Fact]
    public async Task ParkAnswer_LandsTheStage_ThenRetriesTheParkedWorkstreamWhenItIsDone()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        const string storyId = "WI-park-stage";
        const string spawnId = "spawn-" + storyId;
        const string repoId = "repo-park-stage";
        var planPath = $"docs/stories/{StoryPaths.Safe(storyId)}/implementation-plan.md";

        using (var scope = f.Services.CreateScope())
        {
            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            control.Products.Add(new ProductRow { Id = "prod-park-stage", Name = "park", Slug = "park-stage", CreatedAt = DateTimeOffset.UtcNow });
            db.Repos.Add(new RepoRow
            {
                Id = repoId, ProductId = "prod-park-stage", DisplayName = "park", Kind = "local",
                RemoteUrl = "file://park-stage", CloneRoot = "/tmp/park-stage", DefaultBranch = "main",
            });
            db.WorkItems.Add(new WorkItemRow
            {
                Id = storyId, Provider = "ado", Track = "dev", Type = "feature", State = "active", Title = "park",
                Priority = "med", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.StorySpawns.Add(new StorySpawnRow
            {
                Id = spawnId, StoryId = storyId, StoryTitle = "park", Phase = StorySpawnPhases.Implement,
                PlanBranch = $"story/{storyId}/plan", BaseBranch = "main", DecompositionApproved = true, AutoMerge = true,
                RepoId = repoId, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, StoryPoints = 3,
            });
            await control.SaveChangesAsync();
            await db.SaveChangesAsync();

            var git = scope.ServiceProvider.GetRequiredService<IStoryGitOps>();
            var repo = await db.Repos.AsNoTracking().FirstAsync(r => r.Id == repoId);
            await git.EnsureBranchAsync(repo, "main", "main");
            await git.CommitFilesAsync(repo, "main", "test-plan", new Dictionary<string, string> { [planPath] = Plan }, "seed plan");
            await scope.ServiceProvider.GetRequiredService<PlanReconciler>().ReconcileAsync(spawnId);
        }

        string parkedId;
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var parked = await db.Workstreams.FirstAsync(w => w.StorySpawnId == spawnId && w.PlanAnchor == EndpointsAnchor);
            parkedId = parked.Id;
            parked.Status = WorkstreamStatuses.Stalled;
            parked.StallReason = "Parked by your answer to 'zone-source'";
            db.Deliverables.Add(new DeliverableRow
            {
                WorkItemId = parkedId, Iter = 1, Score = 70, Verdict = "iterate",
                CrewId = "crew-x", GeneratorAgentId = "g1", EvaluatorAgentId = "e1", CreatedAt = DateTimeOffset.UtcNow,
            });
            db.DeliverableQuestions.Add(new DeliverableQuestionRow
            {
                ExternalId = "zone-source", WorkItemId = parkedId, Iter = 1, Text = "Who wires it?", Kind = "choice",
                ChoicesJson = JsonSerializer.Serialize(new[] { Choice, "Drop the assertion" }),
                ExplanationJson = JsonSerializer.Serialize(new
                {
                    parks = new[] { Choice },
                    parkStage = new { choice = Proposal.Choice, title = Proposal.Title, steps = Proposal.Steps, scenarios = Proposal.Scenarios },
                    parkAppliedAt = DateTimeOffset.UtcNow.ToString("O"),
                }),
                Answer = Choice, AnsweredAt = DateTimeOffset.UtcNow.AddMinutes(-1), AnsweredBy = "user-op",
            });
            await db.SaveChangesAsync();
        }

        var service = f.Services.GetRequiredService<ParkStageService>();
        var note = await service.LandAsync(parkedId, default);
        Assert.NotNull(note);
        Assert.Contains("merged", note);

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var rows = await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == spawnId).ToListAsync();
            Assert.Contains(rows, w => w.PlanAnchor == NewAnchor && w.Status == "planning");
            Assert.Contains(rows, w => w.PlanAnchor == NewAnchor + "/e2e");
            Assert.Contains("Zone Source Wiring", rows.Single(w => w.Id == parkedId).DepsJson);
            Assert.Equal(WorkstreamStatuses.Stalled, rows.Single(w => w.Id == parkedId).Status);
            Assert.Contains(await db.Prs.AsNoTracking().ToListAsync(), p => p.Branch.StartsWith("forge/park-stage/", StringComparison.Ordinal) && p.Col == "merged");
            var q = await db.DeliverableQuestions.AsNoTracking().SingleAsync(x => x.WorkItemId == parkedId);
            Assert.Equal(NewAnchor, QuestionOptions.ReadParkStageState(q.ExplanationJson)!.Anchor);

            var repo = await db.Repos.AsNoTracking().FirstAsync(r => r.Id == repoId);
            var main = await scope.ServiceProvider.GetRequiredService<IStoryGitOps>().ReadFileAsync(repo, "main", planPath);
            Assert.Contains("## Stage 1.3: Zone Source Wiring", main);
        }
        // Landing again changes nothing: the question records what was done.
        Assert.Equal(note, await service.LandAsync(parkedId, default));

        // Not done yet: nothing is retried.
        Assert.Empty(await service.ReleaseAsync(spawnId, default));

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            foreach (var w in await db.Workstreams.Where(w => w.PlanAnchor == NewAnchor || w.PlanAnchor == NewAnchor + "/e2e").ToListAsync())
            {
                w.Status = "complete";
            }
            await db.SaveChangesAsync();
        }

        Assert.Equal(new[] { parkedId }, await service.ReleaseAsync(spawnId, default));
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            Assert.Equal("active", (await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == parkedId)).Status);
            var q = await db.DeliverableQuestions.AsNoTracking().SingleAsync(x => x.WorkItemId == parkedId);
            Assert.NotNull(QuestionOptions.ReadParkStageState(q.ExplanationJson)!.RetriedAt);
        }

        // Retried once: a later stall is the operator's to handle.
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            (await db.Workstreams.SingleAsync(w => w.Id == parkedId)).Status = WorkstreamStatuses.Stalled;
            await db.SaveChangesAsync();
        }
        Assert.Empty(await service.ReleaseAsync(spawnId, default));
    }
}
