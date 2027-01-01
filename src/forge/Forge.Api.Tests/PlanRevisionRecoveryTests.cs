// -----------------------------------------------------------------------
// <copyright file="PlanRevisionRecoveryTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Text.Json;
using Forge.Api.Auth;
using Forge.Api.Persistence;
using Forge.Api.Services;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Auth;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

/// <summary>
/// harness:DSH-M5, 2026-12-09: nine stages reported plan gaps and stayed paused for
/// hours. A revision passed, but a gap 27 seconds later kept it from merging; the rerun
/// had 8 of its 65 iterations left because the budget counted the doc's whole life; it
/// went sloppy and waited 44 minutes for a fresh pair; and the hand-over deleted every
/// passing iteration, which sent the story back to the plan phase and gave the doc to
/// the pair it had just been taken from. Separately, the plan doc's runtime panel was
/// denied its agent overrides because the route's id was checked as a workstream.
/// </summary>
[Collection("Phase28")]
public sealed class PlanRevisionRecoveryTests
{
    private const string Fence = "```";

    [Fact]
    public async Task A_Merged_Revision_Settles_The_Gaps_It_Read_And_Leaves_Later_Ones_For_The_Next()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string SpawnId = "spawn-WI-later-gap";
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = SpawnId,
            StoryId = "WI-later-gap",
            StoryTitle = "later gap",
            Phase = StorySpawnPhases.Implement,
            DecompositionApproved = true,
            PlanDocPrsJson = """[{"key":"implementation-plan","branch":null,"prId":"PR #3"}]""",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        db.Workstreams.AddRange(
            Ws(SpawnId, "ws-early", "active"),
            Ws(SpawnId, "ws-late", "active"),
            Ws(SpawnId, "ws-running", "active"));
        await db.SaveChangesAsync();

        await PlanGaps.RecordAsync(db, SpawnId, "ws-early", new[] { "Who merges main before the evidence commit." }, default);
        await PlanGaps.RecordAsync(db, SpawnId, "ws-late", new[] { "The gate's 30-minute limit is too short." }, default);

        // The revision's passing iteration started after the first gap and before the second.
        var docId = PlanGaps.DocWorkItemId(SpawnId);
        var gaps = await db.OperatorPrompts.Where(p => p.WorkstreamId == docId).ToListAsync();
        var early = gaps.Single(g => g.Body.Contains("Who merges main"));
        var late = gaps.Single(g => g.Body.Contains("30-minute"));
        late.CreatedAt = early.CreatedAt.AddSeconds(30);
        await db.SaveChangesAsync();
        var readThrough = early.CreatedAt.AddSeconds(10);

        db.ChangeTracker.Clear();
        var finish = await PlanGaps.FinishAsync(db, SpawnId, "PR #9", default, settledThrough: readThrough);

        Assert.Equal(new[] { "ws-early" }, finish.Resumed);
        var rows = await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == SpawnId).ToDictionaryAsync(w => w.Id);
        Assert.Equal("active", rows["ws-early"].Status);
        Assert.Equal("paused", rows["ws-late"].Status);
        Assert.StartsWith(PlanGaps.WaitingReasonPrefix, rows["ws-late"].StallReason);

        var open = await db.OperatorPrompts.AsNoTracking()
            .Where(p => p.WorkstreamId == docId && p.CreatedBy == PlanGaps.Author && p.DismissedAt == null)
            .ToListAsync();
        Assert.Contains("30-minute", Assert.Single(open).Body);

        // The running stage is told what this revision settled, not what it left open.
        var notice = await db.OperatorPrompts.AsNoTracking()
            .SingleAsync(p => p.WorkstreamId == "ws-running" && p.CreatedBy == PlanGaps.RevisedAuthor);
        Assert.Contains("Who merges main", notice.Body);
        Assert.DoesNotContain("30-minute", notice.Body);

        var spawn = await db.StorySpawns.AsNoTracking().SingleAsync(s => s.Id == SpawnId);
        Assert.StartsWith(PlanGaps.SpawnNotePrefix, spawn.LastError);
        Assert.Contains("1 gap(s)", spawn.LastError);

        // The next revision, reopened from the pass, settles the rest.
        db.ChangeTracker.Clear();
        var next = await PlanGaps.FinishAsync(db, SpawnId, "PR #10", default, settledThrough: late.CreatedAt.AddSeconds(5));
        Assert.Equal(new[] { "ws-late" }, next.Resumed);
        Assert.False(await PlanGaps.HasOpenAsync(db, SpawnId, default));
        Assert.Null((await db.StorySpawns.AsNoTracking().SingleAsync(s => s.Id == SpawnId)).LastError);
    }

    /// <summary>
    /// harness:DSH-M5 stage 1.4, 2026-12-09 23:37: the stage raised a gap from a brief built
    /// before the revision that settled it merged. The next revision passed with no change,
    /// GitHub refused its PR ("No commits between"), and the stage stayed paused. A revision
    /// with no change settles the gaps it read and tells no other stage the plan changed.
    /// </summary>
    [Fact]
    public async Task An_Unchanged_Revision_Settles_Its_Gaps_Without_Telling_Other_Stages_The_Plan_Changed()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string SpawnId = "spawn-WI-later-gap";
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = SpawnId,
            StoryId = "WI-later-gap",
            StoryTitle = "stale gap",
            Phase = StorySpawnPhases.Implement,
            DecompositionApproved = true,
            PlanDocPrsJson = """[{"key":"implementation-plan","branch":"story/WI-later-gap/plan-implementation-plan","prId":null}]""",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        db.Workstreams.AddRange(Ws(SpawnId, "ws-stale", "active"), Ws(SpawnId, "ws-running", "active"));
        await db.SaveChangesAsync();
        await PlanGaps.RecordAsync(db, SpawnId, "ws-stale", new[] { "The question still has no answer." }, default);

        db.ChangeTracker.Clear();
        var finish = await PlanGaps.FinishAsync(db, SpawnId, revisionPrId: null, default, settledThrough: DateTimeOffset.UtcNow.AddMinutes(1), notify: false);

        Assert.Equal(new[] { "ws-stale" }, finish.Resumed);
        Assert.Empty(finish.Notified);
        Assert.Equal("active", (await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == "ws-stale")).Status);
        Assert.False(await PlanGaps.HasOpenAsync(db, SpawnId, default));
        Assert.False(await db.OperatorPrompts.AnyAsync(p => p.CreatedBy == PlanGaps.RevisedAuthor));

        // The plan on the base branch is the doc's last merged PR: recorded again, the
        // passed doc reads completed, not "awaiting PR review".
        const string Branch = "story/WI-later-gap/plan-implementation-plan";
        db.Prs.AddRange(
            new PrRow { Id = "PR o/r#675", Col = "merged", Branch = Branch, Title = "rev 1" },
            new PrRow { Id = "PR o/r#677", Col = "merged", Branch = Branch, Title = "rev 2" },
            new PrRow { Id = "PR o/r#680", Col = "closed", Branch = Branch, Title = "abandoned" });
        await db.SaveChangesAsync();
        Assert.Equal("PR o/r#677", await PlanGaps.RecordLastMergedPrAsync(db, SpawnId, "implementation-plan", Branch, default));
        db.ChangeTracker.Clear();
        var spawn = await db.StorySpawns.AsNoTracking().SingleAsync(s => s.Id == SpawnId);
        Assert.Equal("PR o/r#677", PlanDocStateHelpers.GetEntry(spawn, "implementation-plan").PrId);
    }

    [Fact]
    public async Task A_Passing_Iteration_Read_The_Gaps_Recorded_Before_It_Started()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string DocId = "plan-doc:spawn-read:implementation-plan.md";
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-30);
        var pass = new DeliverableRow { WorkItemId = DocId, Iter = 7, Verdict = "pass", DimsJson = "{}", CreatedAt = t0.AddMinutes(20) };

        Assert.Equal(pass.CreatedAt, await PlanGaps.ReadThroughAsync(db, DocId, pass, default));

        db.TaskTranscriptEvents.AddRange(
            new TaskTranscriptEventRow { WorkItemId = DocId, Kind = "task.iteration.started", PayloadJson = "{}", At = t0 },
            new TaskTranscriptEventRow { WorkItemId = DocId, Kind = "task.iteration.started", PayloadJson = "{}", At = t0.AddMinutes(10) },
            new TaskTranscriptEventRow { WorkItemId = DocId, Kind = "task.iteration.started", PayloadJson = "{}", At = t0.AddMinutes(25) },
            new TaskTranscriptEventRow { WorkItemId = DocId, Kind = "task.iteration.scored", PayloadJson = "{}", At = t0.AddMinutes(15) });
        await db.SaveChangesAsync();

        Assert.Equal(t0.AddMinutes(10), await PlanGaps.ReadThroughAsync(db, DocId, pass, default));
    }

    [Fact]
    public async Task A_Reopened_Run_Resumed_After_It_Stopped_Keeps_The_Budget_Counted_From_The_Pass()
    {
        const string DocId = "plan-doc:spawn-budget:implementation-plan.md";
        var (f, db, loop) = await SetupLoopAsync(DocId);
        try
        {
            var t0 = DateTimeOffset.UtcNow.AddMinutes(-30);
            db.Deliverables.AddRange(
                Deliverable(DocId, 3, 70, "iterate", t0),
                Deliverable(DocId, 4, 93, "pass", t0.AddMinutes(5)),
                Deliverable(DocId, 5, 80, "iterate", t0.AddMinutes(10)),
                Deliverable(DocId, 6, 85, "iterate", t0.AddMinutes(15)));
            await db.SaveChangesAsync();

            // The cap is 6. Counted from the doc's first iteration the run is spent;
            // counted from the pass at 4 it has 6 more.
            var evaluated = 0;
            var result = await loop.RunAsync(
                Request(DocId, new Queue<string>(new[] { "settled" }), new Queue<int>(new[] { 95 }), () => evaluated++),
                CancellationToken.None);

            Assert.False(result.ReplayedFromHistory);
            Assert.Equal("pass", result.FinalVerdict);
            Assert.Equal(7, result.Iterations);
            Assert.Equal(1, evaluated);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public void The_Budget_Counts_From_A_Pass_Only_When_Later_Iterations_Follow_It()
    {
        var t0 = DateTimeOffset.UtcNow;
        var pass = Deliverable("d", 4, 93, "pass", t0);
        var later = Deliverable("d", 6, 80, "iterate", t0.AddMinutes(1));
        var rows = new List<DeliverableRow> { Deliverable("d", 2, 60, "pass", t0.AddMinutes(-5)), pass, later };

        Assert.Same(pass, DeliverableLoop.LastPassBefore(rows, later));
        Assert.Null(DeliverableLoop.LastPassBefore(rows, pass));
        Assert.Null(DeliverableLoop.LastPassBefore(rows, null));
        Assert.Null(DeliverableLoop.LastPassBefore(new List<DeliverableRow> { later }, later));
    }

    [Fact]
    public async Task Handing_A_Sloppy_Reopened_Doc_To_A_Fresh_Pair_Keeps_Its_Pass_And_Excludes_The_Pair_That_Ran()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot */ }
        using (var optScope = f.Services.CreateScope())
        {
            var opts = optScope.ServiceProvider.GetRequiredService<IOptionsMonitor<SloppyReassignmentOptions>>();
            opts.CurrentValue.ResetWorktreeOnReassign = false;
            opts.CurrentValue.Enabled = false;
        }

        using var scope = f.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        control.Crews.Add(new CrewRow { Id = "crew-rv", Name = "crew-rv", Summary = string.Empty, Lead = "rv-lead", Model = "claude-sonnet-4-6" });
        control.Agents.Add(new AgentRow { Id = "rv-lead", Name = "rv-lead", Role = "tech-lead" });
        foreach (var member in new[] { "rv-a", "rv-b", "rv-c", "rv-d" })
        {
            control.Agents.Add(new AgentRow { Id = member, Name = member, Role = "eng" });
            control.CrewMembers.Add(new CrewMemberRow { CrewId = "crew-rv", AgentId = member, Role = "eng" });
        }

        const string DocId = "plan-doc:spawn-rv:implementation-plan.md";
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-60);
        db.WorkItems.Add(new WorkItemRow
        {
            Id = DocId, Type = "step", State = "active", Title = "plan",
            CreatedAt = t0, UpdatedAt = t0,
            ExecutionStatus = ExecutionStatuses.PendingReassign,
            PairAttemptCount = 1,

            // The parking path recorded a different evaluator than the one that ran.
            PriorPairsJson = JsonSerializer.Serialize(new[] { new[] { "rv-a", "rv-c" } }),
        });
        db.Deliverables.AddRange(
            Deliverable(DocId, 48, 90, "iterate", t0, "crew-rv"),
            Deliverable(DocId, 49, 96, "pass", t0.AddMinutes(10), "crew-rv"),
            Deliverable(DocId, 57, 89, "iterate", t0.AddMinutes(30), "crew-rv"),
            Deliverable(DocId, 65, 89, "sloppy", t0.AddMinutes(50), "crew-rv"));
        db.DeliverableQuestions.AddRange(
            new DeliverableQuestionRow { ExternalId = "kept", WorkItemId = DocId, Iter = 49, Text = "kept?" },
            new DeliverableQuestionRow { ExternalId = "dropped", WorkItemId = DocId, Iter = 60, Text = "dropped?" });
        db.TaskTranscriptEvents.AddRange(
            new TaskTranscriptEventRow { WorkItemId = DocId, Kind = "task.iteration.started", PayloadJson = "{}", At = t0.AddMinutes(5) },
            new TaskTranscriptEventRow { WorkItemId = DocId, Kind = "task.iteration.scored", PayloadJson = "{}", At = t0.AddMinutes(40) });
        db.AgentPairAssignments.Add(new AgentPairAssignmentRow
        {
            WorkItemId = DocId, SequenceNo = 23, GeneratorAgentId = "rv-a", EvaluatorAgentId = "rv-b", CrewId = "crew-rv",
            StartedAt = t0.AddMinutes(20), EndedAt = t0.AddMinutes(50), TotalIters = 65, FinalScore = 89,
            Outcome = AgentPairAssignmentOutcomes.ReassignedSloppy, SloppyReason = SloppyReasons.IterCap,
        });
        await control.SaveChangesAsync();
        await db.SaveChangesAsync();

        var reconciler = scope.ServiceProvider.GetRequiredService<SloppyReassignmentReconciler>();
        Assert.Equal(1, await reconciler.RunOnceAsync(CancellationToken.None));

        using var read = f.Services.CreateScope();
        var readDb = read.ServiceProvider.GetRequiredService<ProductDbContext>();
        var iters = await readDb.Deliverables.AsNoTracking().Where(d => d.WorkItemId == DocId).Select(d => d.Iter).OrderBy(i => i).ToListAsync();
        Assert.Equal(new[] { 48, 49 }, iters);
        Assert.Equal("kept", Assert.Single(await readDb.DeliverableQuestions.AsNoTracking().Where(q => q.WorkItemId == DocId).ToListAsync()).ExternalId);
        Assert.True(await readDb.TaskTranscriptEvents.AsNoTracking().AnyAsync(t => t.WorkItemId == DocId && t.Kind == "task.iteration.started"));
        Assert.False(await readDb.TaskTranscriptEvents.AsNoTracking().AnyAsync(t => t.WorkItemId == DocId && t.Kind == "task.iteration.scored"));

        var wi = await readDb.WorkItems.AsNoTracking().SingleAsync(w => w.Id == DocId);
        var prior = JsonSerializer.Deserialize<List<string[]>>(wi.PriorPairsJson!)!;
        Assert.Contains(prior, p => p[0] == "rv-a" && p[1] == "rv-b");
        var queued = await readDb.TaskQueue.AsNoTracking().SingleAsync(q => q.WorkItemId == DocId);
        Assert.DoesNotContain(queued.PreferredAgentId, new[] { "rv-a", "rv-b", "rv-c" });
    }

    [Fact]
    public async Task A_Sloppy_Plan_Revision_Is_Parked_For_A_Fresh_Pair_At_Once()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string DocId = "plan-doc:spawn-park:implementation-plan.md";
        db.WorkItems.Add(new WorkItemRow
        {
            Id = DocId, Type = "step", State = "active", Title = "plan",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            ExecutionStatus = ExecutionStatuses.Live,
        });
        db.AgentPairAssignments.Add(new AgentPairAssignmentRow
        {
            WorkItemId = DocId, SequenceNo = 1, GeneratorAgentId = "TZ", EvaluatorAgentId = "CL", CrewId = "crew-arch",
            StartedAt = DateTimeOffset.UtcNow, Outcome = AgentPairAssignmentOutcomes.ReassignedSloppy,
        });
        await db.SaveChangesAsync();

        await StorySpawnOrchestrator.ParkPlanDocForReassignAsync(db, DocId, default);

        var wi = await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == DocId);
        Assert.Equal(ExecutionStatuses.PendingReassign, wi.ExecutionStatus);
        Assert.Equal("""[["TZ","CL"]]""", wi.PriorPairsJson);
    }

    [Fact]
    public void A_Prior_Pair_Is_Recorded_Once()
    {
        var once = SloppyReassignmentReconciler.AppendPriorPair(null, "TZ", "CL");
        Assert.Equal("""[["TZ","CL"]]""", once);
        Assert.Equal(once, SloppyReassignmentReconciler.AppendPriorPair(once, "TZ", "CL"));
        Assert.Equal("""[["TZ","SN"],["TZ","CL"]]""", SloppyReassignmentReconciler.AppendPriorPair("""[["TZ","SN"]]""", "TZ", "CL"));
        Assert.Equal("""[["TZ","CL"]]""", SloppyReassignmentReconciler.AppendPriorPair("not json", "TZ", "CL"));
    }

    /// <summary>
    /// The restart at 2026-12-12 18:47 stopped iteration 88 of harness:IMPLEMENT-E2E-USING's
    /// revised plan, whose PR was open and whose last row was parked on a question answered
    /// a minute before. The orchestrator only waited on a doc with an open PR, so the stages
    /// that needed the plan waited too. A revision that stopped short starts again; one that
    /// is running, has a resume marker, waits for an answer or was stalled does not.
    /// </summary>
    [Fact]
    public async Task A_Revision_A_Restart_Stopped_Is_Started_Again_But_Not_One_That_Waits()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string SpawnId = "spawn-WI-stopped-short";
        var docId = PlanGaps.DocWorkItemId(SpawnId);
        var spawn = new StorySpawnRow { Id = SpawnId, StoryId = "WI-stopped-short", Phase = StorySpawnPhases.Implement };
        var now = DateTimeOffset.UtcNow;
        db.DeliverableQuestions.Add(new DeliverableQuestionRow
        {
            WorkItemId = docId, ExternalId = "escalation", Iter = 87, Kind = "choice", Text = "Which path?", CreatedAt = now,
        });
        await db.SaveChangesAsync();

        var iterating = Deliverable(docId, 86, 88, "iterate", now);
        var parked = Deliverable(docId, 87, 88, "stalled-questions", now);
        Assert.True(await StorySpawnOrchestrator.RevisionStoppedShortAsync(db, spawn, docId, iterating, default));
        Assert.False(await StorySpawnOrchestrator.RevisionStoppedShortAsync(db, spawn, docId, parked, default));
        Assert.False(await StorySpawnOrchestrator.RevisionStoppedShortAsync(db, spawn, docId, Deliverable(docId, 87, 60, "stalled", now), default));
        Assert.False(await StorySpawnOrchestrator.RevisionStoppedShortAsync(db, spawn, docId, Deliverable(docId, 87, 60, "sloppy", now), default));

        var question = await db.DeliverableQuestions.SingleAsync(q => q.WorkItemId == docId);
        question.Answer = "A";
        question.AnsweredAt = now;
        question.AnsweredBy = OpenQuestionAutoAnswer.Actor;
        await db.SaveChangesAsync();
        Assert.True(await StorySpawnOrchestrator.RevisionStoppedShortAsync(db, spawn, docId, parked, default));

        spawn.ResumePendingJson = """["implementation-plan"]""";
        Assert.False(await StorySpawnOrchestrator.RevisionStoppedShortAsync(db, spawn, docId, parked, default));
        spawn.ResumePendingJson = null;

        using (DeliverableLoop.TryReserveWorkItem(docId))
        {
            Assert.False(await StorySpawnOrchestrator.RevisionStoppedShortAsync(db, spawn, docId, iterating, default));
        }

        Assert.True(await StorySpawnOrchestrator.RevisionStoppedShortAsync(db, spawn, docId, iterating, default));
    }

    /// <summary>
    /// hci:CSV-BENCH, 2026-12-31: the plan revision asked two questions and the evaluator
    /// listed them as open in every review. The loop stalled "no convergence" and each tick
    /// started it again: 87 iterations in 80 minutes. It parks for the answers instead.
    /// </summary>
    [Fact]
    public async Task Repeating_Items_With_An_Unanswered_Question_Park_For_Answers_Instead_Of_Stalling()
    {
        const string Asked = "plan-doc:spawn-asked:implementation-plan.md";
        var (f, db, loop) = await SetupLoopAsync(Asked);
        try
        {
            db.DeliverableQuestions.Add(Question(Asked, "controller-route", 1, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var parked = await loop.RunAsync(RepeatingRequest(Asked), CancellationToken.None);
            Assert.Equal("stalled-questions", parked.FinalVerdict);
            Assert.Equal(4, parked.Iterations);
            Assert.Equal(ExecutionStatuses.AwaitingAnswers, (await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == Asked)).ExecutionStatus);
            Assert.Single(await StorySpawnOrchestrator.QuestionsHoldingParkedRevisionAsync(db, Asked, default));

            // The reviews from before the answer do not stall the first iteration after it.
            var question = await db.DeliverableQuestions.SingleAsync(q => q.WorkItemId == Asked);
            question.Answer = "A";
            question.AnsweredAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            Assert.Empty(await StorySpawnOrchestrator.QuestionsHoldingParkedRevisionAsync(db, Asked, default));
            var resumed = await loop.RunAsync(RepeatingRequest(Asked), CancellationToken.None);
            Assert.Equal("stalled-no-convergence", resumed.FinalVerdict);
            Assert.Equal(8, resumed.Iterations);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task Repeating_Items_Without_A_Question_Still_Stall()
    {
        const string DocId = "plan-doc:spawn-not-asked:implementation-plan.md";
        var (f, db, loop) = await SetupLoopAsync(DocId);
        try
        {
            var result = await loop.RunAsync(RepeatingRequest(DocId), CancellationToken.None);
            Assert.Equal("stalled-no-convergence", result.FinalVerdict);
            Assert.Equal(4, result.Iterations);
            Assert.Empty(await StorySpawnOrchestrator.QuestionsHoldingParkedRevisionAsync(db, DocId, default));
        }
        finally { f.Dispose(); }
    }

    /// <summary>
    /// The same plan passed with 95 and merged, but its card still read "89, 2 open questions":
    /// the newest run counted from iteration 1 again, so the highest iteration was an old
    /// stalled one and the newest question row was not the row that held the answer.
    /// </summary>
    [Fact]
    public async Task The_Doc_Card_Shows_The_Newest_Iteration_And_Counts_An_Answer_On_Any_Row()
    {
        using var f = new ForgeWebApplicationFactory();
        await CapabilityParityTests.SeedTargetsAsync(f);
        await f.EnrollAsync("po", productId: "p");
        using var client = await f.PairedClientAsync("po");
        client.DefaultRequestHeaders.Add(ProductScope.HeaderName, "p");
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string SpawnId = "spawn-p";
        var docId = PlanGaps.DocWorkItemId(SpawnId);
        var t0 = DateTimeOffset.UtcNow.AddHours(-2);
        var spawn = await db.StorySpawns.SingleAsync(s => s.Id == SpawnId);
        spawn.PlanDocPrsJson = """[{"key":"implementation-plan","branch":"b","prId":"PR #440"}]""";
        db.Prs.Add(new PrRow { Id = "PR #440", Col = "merged", Branch = "b", Title = "plan" });
        db.Deliverables.AddRange(
            Deliverable(docId, 28, 89, "stalled-no-convergence", t0),
            Deliverable(docId, 4, 89, "stalled-no-convergence", t0.AddMinutes(10)),
            Deliverable(docId, 1, 95, "pass", t0.AddMinutes(20)));
        var answered = Question(docId, "controller-route", 28, t0);
        answered.Answer = "A";
        answered.AnsweredAt = t0.AddMinutes(11);
        db.DeliverableQuestions.AddRange(
            answered,
            Question(docId, "controller-route", 4, t0.AddMinutes(10)),
            Question(docId, "still-open", 4, t0.AddMinutes(10)));
        await db.SaveChangesAsync();

        using var response = await client.GetAsync("/api/stories/story-p/spawn/artifacts/implementation-plan/iterations");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var json = JsonDocument.Parse(body);
        var iterations = json.RootElement.GetProperty("iterations").EnumerateArray().ToList();
        Assert.Equal(95, iterations[^1].GetProperty("score").GetInt32());
        Assert.Equal("completed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("unansweredQuestions").GetInt32());
        Assert.Equal(2, json.RootElement.GetProperty("questionCount").GetInt32());
    }

    [Fact]
    public void A_Plan_Doc_On_A_Workstream_Route_Is_Authorized_As_Its_Work_Item()
    {
        var target = new ForgeActionTarget("harness");

        var planDoc = ForgeEndpointCapabilities.WorkstreamRouteTarget(target, "plan-doc:spawn-harness-DSH-M5:implementation-plan.md");
        Assert.Equal("plan-doc:spawn-harness-DSH-M5:implementation-plan.md", planDoc.WorkItemId);
        Assert.Null(planDoc.WorkstreamId);

        var stage = ForgeEndpointCapabilities.WorkstreamRouteTarget(target, "ws-harness-dsh-m5-stage");
        Assert.Equal("ws-harness-dsh-m5-stage", stage.WorkstreamId);
        Assert.Null(stage.WorkItemId);
    }

    private static WorkstreamRow Ws(string spawnId, string id, string status) => new()
    {
        Id = id,
        Name = id,
        Branch = $"ws/{id}",
        Base = "main",
        Epic = "WI-later-gap",
        Status = status,
        WorktreeJson = "[]",
        AgentsJson = "[]",
        PrsJson = "[]",
        CardsJson = "[]",
        Summary = id,
        StorySpawnId = spawnId,
        PlanAnchor = $"phase-a/{id}",
    };

    private static DeliverableRow Deliverable(string workItemId, int iter, int score, string verdict, DateTimeOffset at, string crewId = "crew-x") => new()
    {
        WorkItemId = workItemId,
        CrewId = crewId,
        GeneratorAgentId = "gen-1",
        EvaluatorAgentId = "eval-1",
        Iter = iter,
        PairAttempt = 1,
        Score = score,
        DimsJson = "{}",
        Verdict = verdict,
        Notes = verdict,
        CreatedAt = at,
    };

    private static DeliverableQuestionRow Question(string workItemId, string externalId, int iter, DateTimeOffset at) => new()
    {
        WorkItemId = workItemId, ExternalId = externalId, Iter = iter, Kind = "choice", Text = externalId + "?", CreatedAt = at,
    };

    /// <summary>Scores 89 and lists the same two items in every review.</summary>
    private static DeliverableLoopRequest RepeatingRequest(string workItemId) => new(
        workItemId, "crew-x", "gen-1", "eval-1",
        Generator: (_, _, _) => Task.FromResult(new GeneratorRunOutput("unchanged", 1m, 100, 50)),
        Evaluator: (_, _, _) => Task.FromResult(new EvaluatorRunOutput(
            Fence + "json\n" + JsonSerializer.Serialize(new
            {
                score = 89,
                notes = "### Still needs improvement\n"
                    + "- [ ] 1. Record the operator's answer to `defender-exclusion` before approval.\n"
                    + "- [ ] 2. Record the operator's answer to `controller-route`, including ownership.\n",
            }) + "\n" + Fence, 0.5m)),
        MaxIterations: 20);

    private static async Task<(ForgeWebApplicationFactory f, ProductDbContext db, DeliverableLoop loop)> SetupLoopAsync(string workItemId)
    {
        var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* triggers boot */ }
        var scope = f.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        db.WorkItems.Add(new WorkItemRow
        {
            Id = workItemId,
            Type = "step",
            State = "active",
            Title = "T",
            PairAttemptCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await control.SaveChangesAsync();
        await db.SaveChangesAsync();
        return (f, db, new DeliverableLoop(control, db));
    }

    private static DeliverableLoopRequest Request(string workItemId, Queue<string> turns, Queue<int> scores, Action onEvaluate) => new(
        workItemId, "crew-x", "gen-1", "eval-1",
        Generator: (_, _, _) => Task.FromResult(new GeneratorRunOutput(turns.Dequeue(), 1m, 100, 50)),
        Evaluator: (_, _, _) =>
        {
            onEvaluate();
            return Task.FromResult(new EvaluatorRunOutput(Fence + "json\n{ \"score\": " + scores.Dequeue() + " }\n" + Fence, 0.5m));
        },
        MaxIterations: 6);
}