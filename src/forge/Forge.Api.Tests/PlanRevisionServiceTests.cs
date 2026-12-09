// -----------------------------------------------------------------------
// <copyright file="PlanRevisionServiceTests.cs" company="Microsoft Corp.">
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
/// An operator's own revision of implementation-plan.md on the base branch: the
/// scheduler holds it for started work, the review lists what it affects, and
/// applying it notifies running stages, resumes stalled ones, appends an amend
/// workstream for finished ones (never reopening them), and cancels started work
/// whose stage was removed, with a reason. Nothing is deleted.
/// </summary>
[Collection("Phase28")]
public class PlanRevisionServiceTests
{
    private const string Running = "phase-foundation/stage-running";
    private const string Stalled = "phase-foundation/stage-stalled";
    private const string Shipped = "phase-foundation/stage-shipped";
    private const string Dropped = "phase-foundation/stage-dropped";
    private const string Idle = "phase-foundation/stage-idle";
    private const string Fresh = "phase-foundation/stage-fresh";

    private const string PlanV1 = """
        ---
        title: "Plan revision"
        ---

        # Phase 1: Foundation

        ## Dependencies
        - _none — start phase_

        ## Stage 1.1: Running

        ### Implementation Steps
        - [ ] add the route

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.2: Stalled

        ### Implementation Steps
        - [ ] renew the lab reservation

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.3: Shipped

        ### Implementation Steps
        - [ ] write the guard

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.4: Dropped

        ### Implementation Steps
        - [ ] probe the old lab

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.5: Idle

        ### Implementation Steps
        - [ ] later work

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios
        """;

    // The operator's revision: Running, Stalled, Shipped and Idle change scope;
    // Dropped is removed; Fresh is new.
    private const string PlanV2 = """
        ---
        title: "Plan revision"
        ---

        # Phase 1: Foundation

        ## Dependencies
        - _none — start phase_

        ## Stage 1.1: Running

        ### Implementation Steps
        - [ ] add the route
        - [ ] log each call

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.2: Stalled

        ### Implementation Steps
        - [ ] use the lease only; no reservation

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.3: Shipped

        ### Implementation Steps
        - [x] write the guard -- done 2026-12-07 PST: abc123
        - [ ] drop the reservation check from the guard

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.4: Idle

        ### Implementation Steps
        - [ ] later work, on the new lab

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios

        ## Stage 1.5: Fresh

        ### Implementation Steps
        - [ ] new work

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios
        """;

    [Fact]
    public void Scope_Ignores_Ticks_Evidence_And_Stage_Numbers()
    {
        var before = "Implements Stage 2.1 of `implementation-plan.md` — Guard\n\n## Implementation Steps\n- [ ] write the guard\n- [ ] **HE-0.1.** probe it. `[ ] probe`\n";
        var after = "Implements Stage 3.1 of `implementation-plan.md` — Guard\n\n## Implementation Steps\n- [x] write the guard -- done 2026-12-07 PST: e5dede82\n"
            + "- [ ] **HE-0.1.** probe it. `[x] probe` Status 2026-12-07 21:07 PST (ro1601): not run\n";
        Assert.Equal(PlanScope.Hash(before), PlanScope.Hash(after));

        var revised = before + "- [ ] drop the reservation check\n";
        Assert.NotEqual(PlanScope.Hash(before), PlanScope.Hash(revised));
        var diff = PlanScope.Diff(after, revised);
        var line = Assert.Single(diff);
        Assert.Equal('+', line.Op);
        Assert.Equal("- drop the reservation check", line.Text);
    }

    [Fact]
    public async Task Scheduler_Holds_A_Revision_To_Started_Work_And_Applies_It_To_Idle_Work()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-rev-hold");
        await s.Commit(f, "main", PlanV1);
        Assert.Equal(5, (await Reconcile(f, s.SpawnId, hold: true))!.Added);
        await Start(f, s, Running, "active");

        await s.Commit(f, "main", PlanV2);
        var report = await Reconcile(f, s.SpawnId, hold: true);

        // Running is held (it ran an iteration); Dropped (not started) is cancelled
        // with a reason; Idle (not started) takes its new brief; Fresh is added.
        Assert.True(report!.PendingRevision >= 1);
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var running = await Brief(db, s, Running);
        Assert.DoesNotContain("log each call", running);
        Assert.Contains("on the new lab", await Brief(db, s, Idle));
        var dropped = await Row(db, s, Dropped);
        Assert.Equal("cancelled", dropped.Status);
        Assert.Contains("no longer in implementation-plan.md", dropped.CancelReason);
        Assert.NotNull(await Row(db, s, Fresh));
    }

    [Fact]
    public async Task Review_Lists_What_The_Revision_Affects_And_Apply_Acts_On_The_Picks()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-rev-apply");
        await s.Commit(f, "main", PlanV1);
        await Reconcile(f, s.SpawnId, hold: true);
        await Start(f, s, Running, "active");
        await Start(f, s, Stalled, WorkstreamStatuses.Stalled, stallReason: "Waiting for the operator: renew the lab reservation.");
        await Start(f, s, Shipped, "complete");
        await Start(f, s, Dropped, "active");
        int rowsBefore;
        using (var scope = f.Services.CreateScope())
        {
            rowsBefore = await scope.ServiceProvider.GetRequiredService<ProductDbContext>().Workstreams.CountAsync(w => w.StorySpawnId == s.SpawnId);
        }

        // Reviewed straight after the operator's commit, before a scheduler tick.
        await s.Commit(f, "main", PlanV2);

        PlanRevisionService.Preview preview;
        using (var scope = f.Services.CreateScope())
        {
            preview = await scope.ServiceProvider.GetRequiredService<PlanRevisionService>().PreviewAsync(s.StoryId, default);
        }

        string IdOf(string anchor) => PlanReconciler.WorkstreamIdFor(s.StoryId, anchor);
        Assert.Equal(PlanRevisionService.Kinds.Notify, Assert.Single(preview.Impacted, i => i.WorkstreamId == IdOf(Running)).Kind);
        Assert.Equal(PlanRevisionService.Kinds.Resume, Assert.Single(preview.Impacted, i => i.WorkstreamId == IdOf(Stalled)).Kind);
        var amend = Assert.Single(preview.Impacted, i => i.WorkstreamId == IdOf(Shipped));
        Assert.Equal(PlanRevisionService.Kinds.Amend, amend.Kind);
        Assert.False(amend.DefaultSelected);
        Assert.Contains(amend.Diff, d => d.Op == '+' && d.Text.Contains("drop the reservation check"));
        Assert.DoesNotContain(amend.Diff, d => d.Text.Contains("write the guard"));
        Assert.Equal(PlanRevisionService.Kinds.Cancel, Assert.Single(preview.Impacted, i => i.WorkstreamId == IdOf(Dropped)).Kind);
        Assert.Contains(preview.Automatic, a => a.Name == "Fresh");
        Assert.DoesNotContain(preview.Impacted, i => i.WorkstreamId == IdOf(Idle));

        // A plan changed after the review is refused.
        using (var scope = f.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<PlanRevisionService>();
            var stale = await Assert.ThrowsAsync<PlanRevisionService.PlanRevisionException>(() =>
                svc.ApplyAsync(s.StoryId, new PlanRevisionService.ApplyRequest("0000", Array.Empty<string>()), "op", default));
            Assert.Equal(409, stale.Status);
        }

        PlanRevisionService.ApplyResult result;
        using (var scope = f.Services.CreateScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<PlanRevisionService>().ApplyAsync(
                s.StoryId,
                new PlanRevisionService.ApplyRequest(preview.PlanHash, preview.Impacted.Select(i => i.WorkstreamId).ToList()),
                "op",
                default);
        }

        Assert.Contains(IdOf(Running), result.Notified);
        Assert.Contains(IdOf(Stalled), result.Notified);
        Assert.Contains(IdOf(Stalled), result.Resumed);
        Assert.Contains(IdOf(Shipped), result.Amended);
        Assert.Contains(IdOf(Dropped), result.Cancelled);

        using var check = f.Services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<ProductDbContext>();

        // Running took the brief and a notice.
        Assert.Contains("log each call", await Brief(db, s, Running));
        var runningId = IdOf(Running);
        Assert.True(await db.OperatorPrompts.AnyAsync(p => p.WorkstreamId == runningId
            && p.CreatedBy == PlanRevisionService.RevisedAuthor && p.DismissedAt == null));

        // Stalled resumed: no longer stalled (Retry made it active; the drive the apply
        // starts may already have moved it on, e.g. back to planning for dispatch).
        var stalled = await Row(db, s, Stalled);
        Assert.NotEqual(WorkstreamStatuses.Stalled, stalled.Status);
        Assert.Null(stalled.StallReason);

        // Shipped is untouched; an amend row was appended for the delta.
        var shipped = await Row(db, s, Shipped);
        Assert.Equal("complete", shipped.Status);
        Assert.DoesNotContain("drop the reservation", await Brief(db, s, Shipped));
        var amendRow = await db.Workstreams.AsNoTracking().SingleAsync(w => w.AmendsWorkstreamId == shipped.Id);
        Assert.Equal($"{Shipped}@amend-1", amendRow.PlanAnchor);
        Assert.Equal("planning", amendRow.Status);
        var amendBrief = (await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == amendRow.Id)).DescriptionMd;
        Assert.Contains("added: - drop the reservation check from the guard", amendBrief);

        // Dropped is cancelled with a reason.
        var dropped = await Row(db, s, Dropped);
        Assert.Equal("cancelled", dropped.Status);
        Assert.False(string.IsNullOrEmpty(dropped.CancelReason));

        // Append-only: no row was removed.
        var rowsAfter = await db.Workstreams.CountAsync(w => w.StorySpawnId == s.SpawnId);
        Assert.True(rowsAfter >= rowsBefore + 2); // the new stage and the amend row

        // The amend row survives the next reconcile, and the review is now empty.
        await Reconcile(f, s.SpawnId, hold: true);
        Assert.Equal("planning", (await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == amendRow.Id)).Status);
        using var again = f.Services.CreateScope();
        var after = await again.ServiceProvider.GetRequiredService<PlanRevisionService>().PreviewAsync(s.StoryId, default);
        Assert.Empty(after.Impacted);
    }

    [Fact]
    public async Task Marking_The_Rest_Reviewed_Clears_A_Finished_Stage_Without_An_Amend()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-rev-reviewed");
        await s.Commit(f, "main", PlanV1);
        await Reconcile(f, s.SpawnId, hold: true);
        await Start(f, s, Shipped, "complete");
        await s.Commit(f, "main", PlanV2);
        await Reconcile(f, s.SpawnId, hold: true);

        using var scope = f.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<PlanRevisionService>();
        var preview = await svc.PreviewAsync(s.StoryId, default);
        var result = await svc.ApplyAsync(s.StoryId,
            new PlanRevisionService.ApplyRequest(preview.PlanHash, Array.Empty<string>(), MarkOthersReviewed: true), "op", default);

        var shippedId = PlanReconciler.WorkstreamIdFor(s.StoryId, Shipped);
        Assert.Contains(shippedId, result.MarkedReviewed);
        Assert.Empty(result.AmendWorkstreams);
        using var check = f.Services.CreateScope();
        var after = await check.ServiceProvider.GetRequiredService<PlanRevisionService>().PreviewAsync(s.StoryId, default);
        Assert.DoesNotContain(after.Impacted, i => i.WorkstreamId == shippedId);
    }

    /// <summary>
    /// Amends take their place in the dependency graph: an amend waits for the amends
    /// of the stages it builds on, and a stage not started yet waits for the amend of a
    /// stage it depends on. Before, the amends had no edges and all ran at once
    /// (hci:HUB-E2E, 2026-12-08: 13 amends with no connectors on the swarm DAG).
    /// </summary>
    [Fact]
    public async Task Amends_Are_Linked_Into_The_Dependency_Graph()
    {
        const string chainV1 = """
            ---
            title: "Amend chain"
            ---

            # Phase 1: Chain

            ## Dependencies
            - _none — start phase_

            ## Stage 1.1: Alpha

            ### Implementation Steps
            - [ ] build alpha

            ### Dependencies
            - _none — start stage_

            ### Test Scenarios

            ## Stage 1.2: Beta

            ### Implementation Steps
            - [ ] build beta

            ### Dependencies
            - phase-chain/stage-alpha

            ### Test Scenarios

            ## Stage 1.3: Gamma

            ### Implementation Steps
            - [ ] build gamma

            ### Dependencies
            - phase-chain/stage-beta

            ### Test Scenarios
            """;
        var chainV2 = chainV1
            .Replace("- [ ] build alpha", "- [ ] build alpha on the new lab")
            .Replace("- [ ] build beta", "- [ ] build beta on the new lab");

        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-rev-chain");
        await s.Commit(f, "main", chainV1);
        await Reconcile(f, s.SpawnId, hold: true);
        await Start(f, s, "phase-chain/stage-alpha", "complete");
        await Start(f, s, "phase-chain/stage-beta", "complete");
        await s.Commit(f, "main", chainV2);

        using (var scope = f.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<PlanRevisionService>();
            var preview = await svc.PreviewAsync(s.StoryId, default);
            Assert.Equal(2, preview.Impacted.Count(i => i.Kind == PlanRevisionService.Kinds.Amend));
            var result = await svc.ApplyAsync(s.StoryId,
                new PlanRevisionService.ApplyRequest(preview.PlanHash, preview.Impacted.Select(i => i.WorkstreamId).ToList()), "op", default);
            Assert.Equal(2, result.AmendWorkstreams.Count);
        }

        using var check = f.Services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<ProductDbContext>();
        var rows = await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == s.SpawnId).ToListAsync();
        var betaAmend = rows.Single(w => w.Name == "Beta — amend 1");
        var alphaAmend = rows.Single(w => w.Name == "Alpha — amend 1");
        var gamma = rows.Single(w => w.Name == "Gamma");

        // Beta's amend waits for Alpha's amend; Gamma (not started) waits for Beta's amend.
        static List<string> Deps(string? json) => System.Text.Json.JsonSerializer.Deserialize<List<string>>(json ?? "[]") ?? new();
        Assert.Contains("Alpha — amend 1", Deps(betaAmend.DepsJson));
        Assert.Contains("Beta — amend 1", Deps(gamma.DepsJson));
        Assert.Contains("Beta", Deps(gamma.DepsJson));

        // The edge table the DAG and the scheduler read carries the same edges.
        var edges = await db.WorkstreamDeps.AsNoTracking().ToListAsync();
        Assert.Contains(edges, e => e.WorkstreamId == betaAmend.Id && e.DependsOnId == alphaAmend.Id);
        Assert.Contains(edges, e => e.WorkstreamId == gamma.Id && e.DependsOnId == betaAmend.Id);

        // A later reconcile keeps the links (it rewrites DepsJson from the plan first).
        await Reconcile(f, s.SpawnId, hold: true);
        using var again = f.Services.CreateScope();
        var gammaAgain = await again.ServiceProvider.GetRequiredService<ProductDbContext>().Workstreams.AsNoTracking().SingleAsync(w => w.Id == gamma.Id);
        Assert.Contains("Beta — amend 1", Deps(gammaAgain.DepsJson));
    }

    /// <summary>
    /// workstreams.yaml lists every workstream (append-only: cancelled ones stay, with
    /// the reason), carries the dependency titles and phase the view draws its graph
    /// from, and orders each stage's E2E and amends right after it.
    /// </summary>
    [Fact]
    public void Decomposition_Artifact_Is_Append_Only_With_Deps_In_Plan_Order()
    {
        static WorkstreamRow Ws(string id, string name, string anchor, string status, string? deps = null, string category = "impl", string? amends = null, string? reason = null, int sort = 0) => new()
        {
            Id = id, Name = name, PlanAnchor = anchor, Status = status, DepsJson = deps, Category = category,
            AmendsWorkstreamId = amends, CancelReason = reason, Sort = sort, PhaseAnchor = "phase-p", Branch = "ws/" + id,
        };

        var rows = new List<WorkstreamRow>
        {
            Ws("c", "Gamma", "phase-p/stage-gamma", "cancelled", reason: "Its stage is no longer in implementation-plan.md.", sort: 0),
            Ws("b", "Beta", "phase-p/stage-beta", "planning", deps: "[\"Alpha\",\"Alpha — amend 1\"]", sort: 1),
            Ws("a-am", "Alpha — amend 1", "phase-p/stage-alpha@amend-1", "active", amends: "a", sort: 5),
            Ws("a-e2e", "Alpha — E2E", "phase-p/stage-alpha/e2e", "complete", deps: "[\"Alpha\"]", category: "qa-e2e", sort: 3),
            Ws("a", "Alpha", "phase-p/stage-alpha", "complete", sort: 2),
        };
        var json = PlanReconciler.BuildArtifactJson(rows, new[] { "phase-p/stage-alpha", "phase-p/stage-beta", "phase-p/stage-gamma" });
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var entries = doc.RootElement.EnumerateArray().ToList();

        Assert.Equal(new[] { "a", "a-e2e", "a-am", "b", "c" }, entries.Select(e => e.GetProperty("workstreamId").GetString()));
        Assert.Equal("a", entries[2].GetProperty("amends").GetString());
        Assert.Equal(new[] { "Alpha", "Alpha — amend 1" }, entries[3].GetProperty("deps").EnumerateArray().Select(d => d.GetString()));
        Assert.Equal("phase-p", entries[3].GetProperty("phaseAnchor").GetString());
        Assert.Equal("cancelled", entries[4].GetProperty("status").GetString());
        Assert.Contains("no longer in implementation-plan.md", entries[4].GetProperty("cancelReason").GetString());

        // The stored copy's stage order is read back for the live build.
        Assert.Equal(new[] { "phase-p/stage-alpha", "phase-p/stage-beta", "phase-p/stage-gamma" }, PlanReconciler.StageOrderOf(json));
    }

    /// <summary>
    /// Stages are gated on the previous stage's E2E workstream, so a stage that names
    /// "X — E2E" must also wait for X's amend (hci:HUB-E2E, 2026-12-08: the rr0304
    /// rollout named only "Deploy config writer … — E2E" and never waited for its amend).
    /// </summary>
    [Fact]
    public void A_Stage_Gated_On_An_E2E_Workstream_Waits_For_The_Amend_Of_Its_Impl()
    {
        static WorkstreamRow Ws(string id, string name, string anchor, string status, string? deps = null, string category = "impl", string? amends = null) => new()
        {
            Id = id, Name = name, PlanAnchor = anchor, Status = status, DepsJson = deps, Category = category, AmendsWorkstreamId = amends,
        };

        var writer = Ws("w", "Writer", "phase-p/stage-writer", "complete", deps: "[\"Setup — E2E\"]");
        var writerE2e = Ws("w-e2e", "Writer — E2E", "phase-p/stage-writer/e2e", "complete", deps: "[\"Writer\"]", category: "qa-e2e");
        var setup = Ws("s", "Setup", "phase-p/stage-setup", "complete");
        var setupE2e = Ws("s-e2e", "Setup — E2E", "phase-p/stage-setup/e2e", "complete", deps: "[\"Setup\"]", category: "qa-e2e");
        var rollout = Ws("r", "Rollout", "phase-p/stage-rollout", "planning", deps: "[\"Writer — E2E\"]");
        var writerAmend = Ws("w-am", "Writer — amend 1", "phase-p/stage-writer@amend-1", "active", amends: "w");
        var setupAmend = Ws("s-am", "Setup — amend 1", "phase-p/stage-setup@amend-1", "active", amends: "s");

        var rows = new[] { setup, setupE2e, writer, writerE2e, rollout, writerAmend, setupAmend };
        Assert.True(PlanReconciler.LinkAmendments(rows) > 0);

        static List<string> Deps(string? json) => System.Text.Json.JsonSerializer.Deserialize<List<string>>(json ?? "[]") ?? new();
        Assert.Equal(new[] { "Writer — E2E", "Writer — amend 1" }, Deps(rollout.DepsJson));
        // The writer's amend follows the writer's deps, gated on Setup's E2E, so it waits for Setup's amend.
        Assert.Equal(new[] { "Setup — E2E", "Setup — amend 1" }, Deps(writerAmend.DepsJson));

        // Idempotent.
        Assert.Equal(0, PlanReconciler.LinkAmendments(rows));
    }

    /// <summary>
    /// Forge's own PRs edit a finished stage's text: its PR records what it built, and the
    /// plan agent's gap revision settles a gap there. Neither is the operator's revision,
    /// so the review does not offer an amend; an operator's commit still is (hci:HUB-E2E,
    /// 2026-12-09: 19 finished stages relisted, all edited only by Forge's PRs but two).
    /// </summary>
    [Fact]
    public async Task A_Finished_Stage_Edited_Only_By_Forge_PRs_Is_Not_Relisted()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-rev-own");
        await s.Commit(f, "main", PlanV1);
        await Reconcile(f, s.SpawnId, hold: true);
        var shippedId = PlanReconciler.WorkstreamIdFor(s.StoryId, Shipped);
        await Start(f, s, Shipped, "complete");
        await s.Ship(f, shippedId, "PR org/repo#12");

        // Its own PR records what it built, in words the scope does not ignore.
        var own = PlanV1.Replace("- [ ] write the guard", "- [x] write the guard; built as `src/guard.ps1`, which reads the lease file");
        await s.Commit(f, "main", own, "[impl] Shipped (#12)");

        // The plan agent's revision settles a gap in it.
        await s.RecordPr(f, "PR org/repo#13", PlanGaps.DocWorkItemId(s.SpawnId));
        var gap = own.Replace("which reads the lease file", "which reads the lease file and the lab name");
        await s.Commit(f, "main", gap, "[plan-implementation-plan] story (#13)");

        using (var scope = f.Services.CreateScope())
        {
            var preview = await scope.ServiceProvider.GetRequiredService<PlanRevisionService>().PreviewAsync(s.StoryId, default);
            Assert.DoesNotContain(preview.Impacted, i => i.WorkstreamId == shippedId);
        }

        // The operator's revision (a PR Forge did not open) is listed for an amend.
        var revised = gap.Replace("and the lab name", "and the lab name\n- [ ] drop the reservation check from the guard");
        await s.Commit(f, "main", revised, "Merge pull request #14 from operator/revise-guard");
        using (var scope = f.Services.CreateScope())
        {
            var preview = await scope.ServiceProvider.GetRequiredService<PlanRevisionService>().PreviewAsync(s.StoryId, default);
            var amend = Assert.Single(preview.Impacted, i => i.WorkstreamId == shippedId);
            Assert.Equal(PlanRevisionService.Kinds.Amend, amend.Kind);
            Assert.Contains(amend.Diff, d => d.Op == '+' && d.Text.Contains("drop the reservation check"));
        }
    }

    /// <summary>
    /// While a finished stage's amend is still under way, a further revision of the stage
    /// goes to that amend (its brief and a notice), not to a second amend of the original.
    /// Once the amend ships, its own PR's evidence is not a revision either.
    /// </summary>
    [Fact]
    public async Task A_Revision_Of_A_Stage_Whose_Amend_Is_Under_Way_Goes_To_The_Amend()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-rev-open-amend");
        await s.Commit(f, "main", PlanV1);
        await Reconcile(f, s.SpawnId, hold: true);
        var shippedId = PlanReconciler.WorkstreamIdFor(s.StoryId, Shipped);
        await Start(f, s, Shipped, "complete");
        await s.Commit(f, "main", PlanV2, "docs: revise the guard");

        string amendId;
        using (var scope = f.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<PlanRevisionService>();
            var preview = await svc.PreviewAsync(s.StoryId, default);
            var result = await svc.ApplyAsync(s.StoryId, new PlanRevisionService.ApplyRequest(preview.PlanHash, new[] { shippedId }), "op", default);
            amendId = Assert.Single(result.AmendWorkstreams);
        }

        var v3 = PlanV2.Replace("- [ ] drop the reservation check from the guard", "- [ ] drop the reservation check from the guard\n- [ ] log the lease holder");
        await s.Commit(f, "main", v3, "docs: revise the guard again");
        using (var scope = f.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<PlanRevisionService>();
            var preview = await svc.PreviewAsync(s.StoryId, default);
            Assert.DoesNotContain(preview.Impacted, i => i.WorkstreamId == shippedId);
            var toAmend = Assert.Single(preview.Impacted, i => i.WorkstreamId == amendId);
            Assert.Equal(PlanRevisionService.Kinds.Notify, toAmend.Kind);
            Assert.Contains(toAmend.Diff, d => d.Op == '+' && d.Text.Contains("log the lease holder"));
            Assert.DoesNotContain(toAmend.Diff, d => d.Text.Contains("drop the reservation check"));

            var result = await svc.ApplyAsync(s.StoryId, new PlanRevisionService.ApplyRequest(preview.PlanHash, new[] { amendId }), "op", default);
            Assert.Contains(amendId, result.Notified);
            Assert.Empty(result.AmendWorkstreams);
        }

        using (var check = f.Services.CreateScope())
        {
            var db = check.ServiceProvider.GetRequiredService<ProductDbContext>();
            Assert.Equal(1, await db.Workstreams.CountAsync(w => w.AmendsWorkstreamId == shippedId));
            var amendRow = await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == amendId);
            Assert.Equal("Shipped — amend 1", amendRow.Name);
            var brief = (await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == amendId)).DescriptionMd;
            Assert.Contains("Amends finished workstream", brief);
            Assert.Contains("added: - drop the reservation check from the guard", brief);
            Assert.Contains("## Revised again on", brief);
            Assert.Contains("added: - log the lease holder", brief);
            Assert.Contains("log the lease holder", PlanRevisionService.AmendStageText(brief));
            Assert.True(await db.OperatorPrompts.AnyAsync(p => p.WorkstreamId == amendId
                && p.CreatedBy == PlanRevisionService.RevisedAuthor && p.DismissedAt == null));
        }

        // The amend ships; its PR records its evidence in the stage.
        await s.Ship(f, amendId, "PR org/repo#21");
        var shipped = v3.Replace("- [ ] log the lease holder", "- [x] log the lease holder; written to `lease.log` by the guard");
        await s.Commit(f, "main", shipped, "[impl] Shipped — amend 1 (#21)");
        using (var scope = f.Services.CreateScope())
        {
            var preview = await scope.ServiceProvider.GetRequiredService<PlanRevisionService>().PreviewAsync(s.StoryId, default);
            Assert.DoesNotContain(preview.Impacted, i => i.WorkstreamId == shippedId || i.WorkstreamId == amendId);
        }
    }

    /// <summary>
    /// The scheduler holds only the operator's revision of a running stage. The plan
    /// agent's gap revision applies at once, as it did before revisions were held, and
    /// PlanGaps tells the stage when it merges.
    /// </summary>
    [Fact]
    public async Task The_Scheduler_Applies_Forge_Revisions_To_Running_Stages_And_Holds_The_Operators()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        var s = await Seed(f, "WI-rev-forge-hold");
        await s.Commit(f, "main", PlanV1);
        await Reconcile(f, s.SpawnId, hold: true);
        await Start(f, s, Running, "active");

        await s.RecordPr(f, "PR org/repo#30", PlanGaps.DocWorkItemId(s.SpawnId));
        var gap = PlanV1.Replace("- [ ] add the route", "- [ ] add the route\n- [ ] answer 404 for an unknown id");
        await s.Commit(f, "main", gap, "[plan-implementation-plan] story (#30)");
        var report = await Reconcile(f, s.SpawnId, hold: true);
        Assert.Equal(0, report!.PendingRevision);
        using (var scope = f.Services.CreateScope())
        {
            Assert.Contains("answer 404", await Brief(scope.ServiceProvider.GetRequiredService<ProductDbContext>(), s, Running));
        }

        var revised = gap.Replace("for an unknown id", "for an unknown id\n- [ ] log each call");
        await s.Commit(f, "main", revised, "docs: operator revision");
        report = await Reconcile(f, s.SpawnId, hold: true);
        Assert.True(report!.PendingRevision >= 1);
        using (var scope = f.Services.CreateScope())
        {
            Assert.DoesNotContain("log each call", await Brief(scope.ServiceProvider.GetRequiredService<ProductDbContext>(), s, Running));
        }
    }

    private static async Task<PlanReconciler.ReconciliationReport?> Reconcile(ForgeWebApplicationFactory f, string spawnId, bool hold)
    {
        using var scope = f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PlanReconciler>().ReconcileAsync(spawnId, default, holdStartedRevisions: hold);
    }

    private static async Task Start(ForgeWebApplicationFactory f, Seeded s, string anchor, string status, string? stallReason = null)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var row = await db.Workstreams.FirstAsync(w => w.StorySpawnId == s.SpawnId && w.PlanAnchor == anchor);
        row.Status = status;
        row.StallReason = stallReason;
        db.Deliverables.Add(new DeliverableRow
        {
            WorkItemId = row.Id,
            CrewId = "crew",
            GeneratorAgentId = "gen",
            EvaluatorAgentId = "eval",
            Iter = 1,
            Score = status == "complete" ? 95 : 40,
            Verdict = status == "complete" ? "pass" : "iterate",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static Task<WorkstreamRow> Row(ProductDbContext db, Seeded s, string anchor) =>
        db.Workstreams.AsNoTracking().SingleAsync(w => w.StorySpawnId == s.SpawnId && w.PlanAnchor == anchor);

    private static async Task<string> Brief(ProductDbContext db, Seeded s, string anchor)
    {
        var id = PlanReconciler.WorkstreamIdFor(s.StoryId, anchor);
        return (await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id)).DescriptionMd ?? string.Empty;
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
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = s.SpawnId,
            StoryId = storyId,
            StoryTitle = storyId,
            Phase = StorySpawnPhases.Implement,
            PlanBranch = s.PlanBranch,
            BaseBranch = "main",
            DecompositionApproved = true,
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

        public async Task Commit(ForgeWebApplicationFactory f, string branch, string planMd, string message = "seed plan")
        {
            using var scope = f.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var git = scope.ServiceProvider.GetRequiredService<IStoryGitOps>();
            var repo = await db.Repos.AsNoTracking().FirstAsync(r => r.Id == this.RepoId);
            await git.EnsureBranchAsync(repo, branch, "main", default);
            await git.CommitFilesAsync(
                repo, branch, "test-plan",
                new Dictionary<string, string> { [$"{this.PlanDir}/implementation-plan.md"] = planMd },
                message, default);
        }

        /// <summary>Record <paramref name="prId"/> as a PR Forge opened for <paramref name="workItemId"/>.</summary>
        public async Task RecordPr(ForgeWebApplicationFactory f, string prId, string workItemId)
        {
            using var scope = f.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            db.Prs.Add(new PrRow { Id = prId, RepoId = this.RepoId, Col = "merged", WorkItemId = workItemId, Title = prId });
            await db.SaveChangesAsync();
        }

        /// <summary>Set a workstream's status and the PRs it shipped through.</summary>
        public async Task Ship(ForgeWebApplicationFactory f, string workstreamId, params string[] prIds)
        {
            using var scope = f.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var row = await db.Workstreams.SingleAsync(w => w.Id == workstreamId);
            row.Status = "complete";
            row.StallReason = null;
            row.PrsJson = System.Text.Json.JsonSerializer.Serialize(prIds);
            await db.SaveChangesAsync();
        }
    }
}
