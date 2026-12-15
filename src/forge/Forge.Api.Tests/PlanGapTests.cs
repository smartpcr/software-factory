// -----------------------------------------------------------------------
// <copyright file="PlanGapTests.cs" company="Microsoft Corp.">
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
/// Questions belong to the plan phase. On hci:HUB-E2E and
/// harness:IMPLEMENT-E2E-USING (2026-12-07) implementation agents asked the
/// operator about prerequisites the plan should have settled (a lapsed lab
/// reservation, who lands a patch in another repository, a minimum version),
/// and "pause until ..." answers added stages to the plan mid-implementation.
/// Now an implementation agent reports a plan gap instead: the loop stops
/// before the evaluator, only that workstream waits, the gap becomes a
/// steering directive on implementation-plan.md, which is revised while the
/// other workstreams keep going, and once the revision merges the waiting
/// workstream resumes and the other active ones are told the plan changed.
/// </summary>
[Collection("Phase28")]
public sealed class PlanGapTests
{
    private const string Fence = "```";

    [Fact]
    public void Extractor_Reads_The_Plan_Gaps_Section_And_Habitual_Questions()
    {
        var text = """
            ## Change Summary
            - wired the probe harness

            ## Plan Gaps
            - The ro1601 reservation ended on 11/04/26; the plan names no one who renews it.
            - Stage 4.3 needs record-store path A or B,
              which waits on HE-0.4 and the plan does not say who runs it.

            ```json open-questions
            { "openQuestions": [ { "id": "min-version", "text": "Which BddSuite version supports --events?", "type": "open" } ] }
            ```
            """;

        var gaps = PlanGapExtractor.Extract(text);

        Assert.Equal(3, gaps.Count);
        Assert.Equal("The ro1601 reservation ended on 11/04/26; the plan names no one who renews it.", gaps[0]);
        Assert.Equal("Stage 4.3 needs record-store path A or B, which waits on HE-0.4 and the plan does not say who runs it.", gaps[1]);
        Assert.Equal("Which BddSuite version supports --events?", gaps[2]);
    }

    /// <summary>
    /// harness:DSH-M5 stage 4.2 (2026-12-13, 8:56 PM): the plan was reopened to settle
    /// "Is that acceptable?", the last sentence of a bullet whose first sentence said
    /// what was being asked about. A bullet that asks nothing is not a gap.
    /// </summary>
    [Fact]
    public void A_Habitual_Question_Keeps_The_Sentence_It_Asks_About()
    {
        var text = "## Iteration Summary\nSix of seven items are fixed.\n\n### Open questions\n"
            + "- The vendor SDKs fetch credentials through their own HTTP clients, outside the egress layer. Is that acceptable?\n"
            + "- The shared Entra token is stored as a plaintext file with 0600 permissions.\n"
            + "- The store lock stays held during the network refresh, for at most 30s.\n\n"
            + "### Prior feedback resolution\n1. ADDRESSED - was the gate run again?\n";

        var gaps = PlanGapExtractor.Extract(text);

        Assert.Equal(
            new[] { "The vendor SDKs fetch credentials through their own HTTP clients, outside the egress layer. Is that acceptable?" },
            gaps);
    }

    [Theory]
    [InlineData("## Plan Gaps\n- none\n")]
    [InlineData("## Plan Gaps\nNo plan gaps found.\n")]
    [InlineData("## Change Summary\n- edited the runner\n")]
    [InlineData("")]
    [InlineData("## Plan Gaps\n- None new. A `self`-gate timeout on Windows would become one.\n\nDONE")]
    [InlineData("## Plan Gaps\n- No new gaps; the plan covers the rerun.\n")]
    [InlineData("## Plan Gaps\n- None \u2014 P-33 (2) covers the Windows rerun.\n")]
    [InlineData("## Plan Gaps\n- None (the plan settles it).\n")]
    [InlineData("## Plan Gaps\nNone so far.\nDONE\n")]
    [InlineData("## Plan Gaps\n- None yet.\n")]
    [InlineData("## Plan Gaps\n- None found yet.\n\nDONE")]
    [InlineData("## Plan Gaps\n- None identified so far.\n")]
    [InlineData("## Plan Gaps\n- None at this time.\n")]
    [InlineData("## Plan Gaps\n- No open gaps yet; P-75 covers the staticcheck findings.\n")]
    [InlineData("## Plan Gaps\n- Nothing new to report\n")]
    public void Extractor_Finds_No_Gap_When_None_Is_Reported(string text)
    {
        Assert.Empty(PlanGapExtractor.Extract(text));
    }

    /// <summary>
    /// harness:DSH-M5 stage 3.12 (2026-12-14): "None yet." ended iteration 14 before the
    /// evaluator and opened a plan revision. Only words that say when or in what state
    /// there is no gap are dropped after "none"; any other word keeps the item a gap.
    /// </summary>
    [Theory]
    [InlineData("None owns the lab lease.")]
    [InlineData("None yet owns the lab lease.")]
    [InlineData("Nothing in the plan says who renews the lease.")]
    [InlineData("No open gaps in coverage are allowed, and the plan names no stage for manifest.")]
    public void A_Short_Gap_That_Starts_With_None_Is_Still_A_Gap(string gap)
    {
        Assert.Equal(new[] { gap }, PlanGapExtractor.Extract($"## Plan Gaps\n- {gap}\n\nDONE\n"));
    }

    /// <summary>
    /// harness:DSH-M5 stage 1.4 (2026-12-10): "None new. ..." paused the stage for a plan
    /// revision, with the closing "DONE" read into the gap. A gap that only starts with
    /// "none" is still a gap, and "DONE" is never part of one.
    /// </summary>
    [Fact]
    public void A_Gap_That_Starts_With_None_Is_Still_A_Gap_And_Done_Ends_The_Section()
    {
        var gaps = PlanGapExtractor.Extract("## Plan Gaps\n- None of the stages owns the lab reservation.\n- Nobody renews the signing certificate.\n\nDONE\n");

        Assert.Equal(new[] { "None of the stages owns the lab reservation.", "Nobody renews the signing certificate." }, gaps);
    }

    [Fact]
    public async Task A_Reported_Gap_Ends_The_Run_Before_The_Evaluator_And_Stores_No_Question()
    {
        var (f, db, loop) = await SetupAsync("ws-gap-stop");
        try
        {
            var evaluated = 0;
            var turns = new Queue<string>(new[] { "## Plan Gaps\n- The plan never says who renews the lab reservation.\n" });
            var result = await loop.RunAsync(
                Request("ws-gap-stop", turns, new Queue<int>(), () => evaluated++, gapMode: true),
                CancellationToken.None);

            Assert.Equal(DeliverableLoop.PlanGapVerdict, result.FinalVerdict);
            Assert.Equal(new[] { "The plan never says who renews the lab reservation." }, result.PlanGaps);
            Assert.Equal(0, evaluated);
            var row = await db.Deliverables.AsNoTracking().SingleAsync(d => d.WorkItemId == "ws-gap-stop");
            Assert.Equal(DeliverableLoop.PlanGapVerdict, row.Verdict);
            Assert.Contains("who renews the lab reservation", row.Notes);
            Assert.False(await db.DeliverableQuestions.AnyAsync(q => q.WorkItemId == "ws-gap-stop"));
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public void Extractor_Reads_Operator_Steps_Apart_From_Plan_Gaps()
    {
        var text = """
            ## Change Summary
            - deploy config writer done locally

            ## Waiting On Operator
            - Renew the ro1601 reservation (implementation-plan.md Stage 2.1): Test-HubLabReservation returns ok=False, reservedUntil 11/04/26.
            """;

        Assert.Equal(
            new[] { "Renew the ro1601 reservation (implementation-plan.md Stage 2.1): Test-HubLabReservation returns ok=False, reservedUntil 11/04/26." },
            PlanGapExtractor.ExtractOperatorWaits(text));
        Assert.Empty(PlanGapExtractor.Extract(text));
    }

    /// <summary>
    /// Implementation never waits for a human once the plan is settled (harness:DSH-M5
    /// Stage 3.7 stalled for the operator's security review, 2026-12-08): a step only
    /// the operator can do is a plan gap, and the work resumes once the revised plan
    /// gives it to an agent or settles it.
    /// </summary>
    [Fact]
    public async Task A_Step_Only_The_Operator_Can_Do_Is_A_Plan_Gap_And_The_Work_Resumes_After_The_Revision()
    {
        var (f, db, loop) = await SetupAsync("ws-op-wait");
        try
        {
            var evaluated = 0;
            var result = await loop.RunAsync(
                Request("ws-op-wait", new Queue<string>(new[] { "## Waiting On Operator\n- Renew the ro1601 reservation (Stage 2.1).\n" }), new Queue<int>(), () => evaluated++, gapMode: true),
                CancellationToken.None);

            Assert.Equal(DeliverableLoop.PlanGapVerdict, result.FinalVerdict);
            Assert.Equal(new[] { $"{DeliverableLoop.OperatorStepGapPrefix}: Renew the ro1601 reservation (Stage 2.1)." }, result.PlanGaps);
            Assert.Null(result.OperatorWaits);
            Assert.Equal(0, evaluated);

            var resumed = await loop.RunAsync(
                Request("ws-op-wait", new Queue<string>(new[] { "rolled out on the renewed lab" }), new Queue<int>(new[] { 95 }), () => evaluated++, gapMode: true),
                CancellationToken.None);
            Assert.Equal("pass", resumed.FinalVerdict);
            Assert.Equal(2, resumed.Iterations);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task A_Plan_Gap_Reported_With_An_Operator_Step_Carries_Both()
    {
        var (f, _, loop) = await SetupAsync("ws-op-and-gap");
        try
        {
            var result = await loop.RunAsync(
                Request(
                    "ws-op-and-gap",
                    new Queue<string>(new[] { "## Plan Gaps\n- Record-store path A or B is undecided.\n\n## Waiting On Operator\n- Renew ro1601.\n" }),
                    new Queue<int>(),
                    () => { },
                    gapMode: true),
                CancellationToken.None);

            Assert.Equal(DeliverableLoop.PlanGapVerdict, result.FinalVerdict);
            Assert.Equal(new[] { "Record-store path A or B is undecided.", $"{DeliverableLoop.OperatorStepGapPrefix}: Renew ro1601." }, result.PlanGaps);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task After_The_Plan_Returns_The_Work_Resumes_At_The_Next_Iteration()
    {
        var (f, db, loop) = await SetupAsync("ws-gap-resume");
        try
        {
            var evaluated = 0;
            await loop.RunAsync(
                Request("ws-gap-resume", new Queue<string>(new[] { "## Plan Gaps\n- Undecided record-store path.\n" }), new Queue<int>(), () => evaluated++, gapMode: true),
                CancellationToken.None);

            var resumed = await loop.RunAsync(
                Request("ws-gap-resume", new Queue<string>(new[] { "implemented path A as the revised plan says" }), new Queue<int>(new[] { 95 }), () => evaluated++, gapMode: true),
                CancellationToken.None);

            Assert.Equal("pass", resumed.FinalVerdict);
            Assert.Equal(2, resumed.Iterations);
            Assert.Equal(1, evaluated);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task Questions_Left_Unanswered_By_An_Earlier_Build_Do_Not_Hold_Implementation()
    {
        var (f, db, loop) = await SetupAsync("ws-gap-legacy-q");
        try
        {
            db.DeliverableQuestions.Add(new DeliverableQuestionRow
            {
                ExternalId = "who-lands-the-patch",
                WorkItemId = "ws-gap-legacy-q",
                Iter = 1,
                Text = "Who lands the patch in the other repository?",
                Kind = "choice",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();

            var result = await loop.RunAsync(
                Request("ws-gap-legacy-q", new Queue<string>(new[] { "done" }), new Queue<int>(new[] { 95 }), () => { }, gapMode: true),
                CancellationToken.None);

            Assert.Equal("pass", result.FinalVerdict);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task A_Passed_Doc_Replays_Its_Pass_Unless_Reopened_Then_Iterates_After_It()
    {
        var (f, db, loop) = await SetupAsync("plan-doc:spawn-x:implementation-plan.md");
        try
        {
            db.Deliverables.Add(new DeliverableRow
            {
                WorkItemId = "plan-doc:spawn-x:implementation-plan.md",
                CrewId = "crew-x",
                GeneratorAgentId = "gen-1",
                EvaluatorAgentId = "eval-1",
                Iter = 4,
                PairAttempt = 1,
                Score = 93,
                DimsJson = "{}",
                Verdict = "pass",
                Notes = "passed",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            var item = await db.WorkItems.SingleAsync(w => w.Id == "plan-doc:spawn-x:implementation-plan.md");
            item.ExecutionStatus = ExecutionStatuses.Completed;
            await db.SaveChangesAsync();

            var evaluated = 0;
            var replay = await loop.RunAsync(
                Request("plan-doc:spawn-x:implementation-plan.md", new Queue<string>(new[] { "unused" }), new Queue<int>(new[] { 95 }), () => evaluated++),
                CancellationToken.None);
            Assert.True(replay.ReplayedFromHistory);
            Assert.Equal(0, evaluated);

            // A reopened doc reads live while it is revised, not "completed".
            string? statusWhileRevised = null;
            var reopened = await loop.RunAsync(
                Request(
                    "plan-doc:spawn-x:implementation-plan.md",
                    new Queue<string>(new[] { "settled the gap" }),
                    new Queue<int>(new[] { 95 }),
                    () =>
                    {
                        evaluated++;
                        statusWhileRevised = db.WorkItems.AsNoTracking().Single(w => w.Id == "plan-doc:spawn-x:implementation-plan.md").ExecutionStatus;
                    },
                    reopen: true),
                CancellationToken.None);
            Assert.False(reopened.ReplayedFromHistory);
            Assert.Equal("pass", reopened.FinalVerdict);
            Assert.Equal(5, reopened.Iterations);
            Assert.Equal(1, evaluated);
            Assert.Equal(ExecutionStatuses.Live, statusWhileRevised);
        }
        finally { f.Dispose(); }
    }

    [Fact]
    public async Task A_Gap_Pauses_Only_Its_Workstream_And_Finishing_Resumes_It_And_Notifies_The_Others()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string SpawnId = "spawn-WI-gap";
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = SpawnId,
            StoryId = "WI-gap",
            StoryTitle = "gap",
            Phase = StorySpawnPhases.Implement,
            DecompositionApproved = true,
            PlanDocPrsJson = """[{"key":"architecture","branch":null,"prId":"PR #1"},{"key":"implementation-plan","branch":null,"prId":"PR #3"}]""",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        db.Workstreams.AddRange(
            Ws(SpawnId, "ws-reporter", "active", "phase-a/stage-probes"),
            Ws(SpawnId, "ws-running", "active", "phase-a/stage-runner"),
            Ws(SpawnId, "ws-in-review", "review", "phase-a/stage-review"),
            Ws(SpawnId, "ws-not-started", "planning", "phase-a/stage-next"),
            Ws(SpawnId, "ws-done", "complete", "phase-a/stage-done"),
            Ws(SpawnId, "ws-operator-paused", "paused", "phase-a/stage-held"));
        db.TaskQueue.Add(new TaskQueueRow
        {
            WorkItemId = "ws-reporter",
            TargetId = "crew-x",
            State = TaskQueueStates.PickedUp,
            EnqueuedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var result = await PlanGaps.RecordAsync(db, SpawnId, "ws-reporter", new[] { "The plan never says who renews the ro1601 reservation." }, default);

        Assert.True(result.Recorded);
        Assert.True(await PlanGaps.HasOpenAsync(db, SpawnId, default));
        var spawn = await db.StorySpawns.AsNoTracking().FirstAsync(s => s.Id == SpawnId);
        Assert.Equal(StorySpawnPhases.Implement, spawn.Phase);
        Assert.StartsWith(PlanGaps.SpawnNotePrefix, spawn.LastError);
        Assert.Null(PlanDocStateHelpers.GetEntry(spawn, "implementation-plan").PrId);
        Assert.Equal("PR #1", PlanDocStateHelpers.GetEntry(spawn, "architecture").PrId);

        var gap = await db.OperatorPrompts.AsNoTracking().SingleAsync();
        Assert.Equal(PlanGaps.DocWorkItemId(SpawnId), gap.WorkstreamId);
        Assert.Equal(PlanGaps.Author, gap.CreatedBy);
        Assert.Contains("who renews the ro1601 reservation", gap.Body);
        Assert.Contains("phase-a/stage-probes", gap.Body);
        Assert.True(await PlanGaps.OpenSinceAsync(db, PlanGaps.DocWorkItemId(SpawnId), gap.CreatedAt.AddSeconds(-1), default));
        Assert.False(await PlanGaps.OpenSinceAsync(db, PlanGaps.DocWorkItemId(SpawnId), gap.CreatedAt.AddSeconds(1), default));

        var rows = await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == SpawnId).ToDictionaryAsync(w => w.Id);
        Assert.Equal("paused", rows["ws-reporter"].Status);
        Assert.Equal("active", rows["ws-reporter"].PausedFromStatus);
        Assert.StartsWith(PlanGaps.WaitingReasonPrefix, rows["ws-reporter"].StallReason);
        Assert.Equal("active", rows["ws-running"].Status);
        Assert.Equal("review", rows["ws-in-review"].Status);
        Assert.Equal("planning", rows["ws-not-started"].Status);
        Assert.Equal(TaskQueueStates.Cancelled, (await db.TaskQueue.AsNoTracking().SingleAsync(q => q.WorkItemId == "ws-reporter")).State);

        db.ChangeTracker.Clear();
        var finish = await PlanGaps.FinishAsync(db, SpawnId, "PR #9", default);

        Assert.Equal(new[] { "ws-reporter" }, finish.Resumed);
        Assert.Equal(new[] { "ws-in-review", "ws-running" }, finish.Notified.OrderBy(x => x, StringComparer.Ordinal));
        rows = await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == SpawnId).ToDictionaryAsync(w => w.Id);
        Assert.Equal("active", rows["ws-reporter"].Status);
        Assert.Null(rows["ws-reporter"].StallReason);
        Assert.Equal("paused", rows["ws-operator-paused"].Status);
        Assert.False(await PlanGaps.HasOpenAsync(db, SpawnId, default));
        var notices = await db.OperatorPrompts.AsNoTracking().Where(p => p.CreatedBy == PlanGaps.RevisedAuthor).ToListAsync();
        Assert.Equal(2, notices.Count);
        Assert.All(notices, n =>
        {
            Assert.Null(n.DismissedAt);
            Assert.StartsWith("PLAN REVISED", n.Body);
            Assert.Contains("PR #9", n.Body);
            Assert.Contains("who renews the ro1601 reservation", n.Body);
        });
        Assert.Null((await db.StorySpawns.AsNoTracking().FirstAsync(s => s.Id == SpawnId)).LastError);

        // A second revision replaces the earlier notice instead of stacking it.
        db.ChangeTracker.Clear();
        await PlanGaps.RecordAsync(db, SpawnId, "ws-not-started", new[] { "Undecided minimum version." }, default);
        db.ChangeTracker.Clear();
        await PlanGaps.FinishAsync(db, SpawnId, "PR #10", default);
        var live = await db.OperatorPrompts.AsNoTracking()
            .Where(p => p.WorkstreamId == "ws-running" && p.CreatedBy == PlanGaps.RevisedAuthor && p.DismissedAt == null)
            .ToListAsync();
        Assert.Contains("PR #10", Assert.Single(live).Body);
        Assert.Empty((await PlanGaps.FinishAsync(db, SpawnId, null, default)).Resumed);
    }

    [Fact]
    public async Task A_Plan_Revised_Notice_Expires_After_The_Iteration_That_Read_It()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var read = DateTimeOffset.UtcNow;
        db.OperatorPrompts.AddRange(
            new OperatorPromptRow { WorkstreamId = "ws-n", Body = "PLAN REVISED: seen", CreatedBy = PlanGaps.RevisedAuthor, CreatedAt = read.AddMinutes(-5) },
            new OperatorPromptRow { WorkstreamId = "ws-n", Body = "PLAN REVISED: arrived mid-turn", CreatedBy = PlanGaps.RevisedAuthor, CreatedAt = read.AddMinutes(1) },
            new OperatorPromptRow { WorkstreamId = "ws-n", Body = "use the v2 API", CreatedBy = "operator", CreatedAt = read.AddMinutes(-5) });
        await db.SaveChangesAsync();

        Assert.Equal(1, await PlanGaps.ExpireNoticesAsync(db, "ws-n", read, default));

        var live = await db.OperatorPrompts.AsNoTracking().Where(p => p.DismissedAt == null).Select(p => p.Body).ToListAsync();
        Assert.Equal(new[] { "PLAN REVISED: arrived mid-turn", "use the v2 API" }, live.OrderBy(b => b, StringComparer.Ordinal));
        Assert.Equal(0, await PlanGaps.ExpireNoticesAsync(db, "ws-n", read, default));
    }

    /// <summary>
    /// harness:DSH-M5 (2026-12-08): a plan revision passed and merged with two questions
    /// open; the operator answered after the merge, a plain resume replayed the pass, and
    /// the answers never reached the plan. Late answers now reopen the plan as a gap.
    /// </summary>
    [Fact]
    public async Task Answers_Given_After_The_Plan_Passed_Reopen_It_With_The_Answers()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string SpawnId = "spawn-WI-late";
        var docId = PlanGaps.DocWorkItemId(SpawnId);
        var passedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = SpawnId,
            StoryId = "WI-late",
            StoryTitle = "late",
            Phase = StorySpawnPhases.Plan,
            DecompositionApproved = true,
            PlanDocPrsJson = """[{"key":"architecture","branch":null,"prId":"PR #1"},{"key":"implementation-plan","branch":null,"prId":"PR #3"}]""",
            CreatedAt = passedAt,
            UpdatedAt = passedAt,
        });
        db.Deliverables.Add(new DeliverableRow { WorkItemId = docId, Iter = 24, Score = 94, Verdict = "pass", CreatedAt = passedAt });
        db.DeliverableQuestions.AddRange(
            new DeliverableQuestionRow { WorkItemId = docId, ExternalId = "update-key-security-review", Iter = 24, Text = "Who reviews the signing files?", Kind = "choice", CreatedAt = passedAt },
            new DeliverableQuestionRow { WorkItemId = docId, ExternalId = "src-go-m5-tag", Iter = 24, Text = "Which src/go tag?", Kind = "choice", CreatedAt = passedAt });
        await db.SaveChangesAsync();

        // Still in the plan phase: the plan doc's own loop takes the answers.
        Assert.False(await PlanGaps.ReopenForLateAnswersAsync(db, SpawnId, default));

        var spawn = await db.StorySpawns.FirstAsync(s => s.Id == SpawnId);
        spawn.Phase = StorySpawnPhases.Implement;
        await db.SaveChangesAsync();

        // No answer yet: nothing to write in, and the questions hold a revision's merge.
        Assert.False(await PlanGaps.ReopenForLateAnswersAsync(db, SpawnId, default));
        Assert.Equal(2, (await PlanGaps.UnansweredQuestionsAsync(db, docId, 24, default)).Count);

        foreach (var q in await db.DeliverableQuestions.ToListAsync())
        {
            q.Answer = q.ExternalId == "src-go-m5-tag" ? "Tag M as src/go/v0.1.5" : "The operator reviews them on the Stage 3.7 PR";
            q.AnsweredAt = passedAt.AddMinutes(5);
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Empty(await PlanGaps.UnansweredQuestionsAsync(db, docId, 24, default));
        Assert.True(await PlanGaps.ReopenForLateAnswersAsync(db, SpawnId, default));

        var gap = await db.OperatorPrompts.AsNoTracking().SingleAsync();
        Assert.Equal(docId, gap.WorkstreamId);
        Assert.Equal(PlanGaps.Author, gap.CreatedBy);
        Assert.Contains("`src-go-m5-tag` (Which src/go tag?): Tag M as src/go/v0.1.5.", gap.Body);
        Assert.Contains("`update-key-security-review`", gap.Body);
        Assert.True(await PlanGaps.OpenSinceAsync(db, docId, passedAt, default));
        spawn = await db.StorySpawns.AsNoTracking().FirstAsync(s => s.Id == SpawnId);
        Assert.Null(PlanDocStateHelpers.GetEntry(spawn, "implementation-plan").PrId);
        Assert.Equal("PR #1", PlanDocStateHelpers.GetEntry(spawn, "architecture").PrId);
        Assert.StartsWith(PlanGaps.SpawnNotePrefix, spawn.LastError);

        // Once the revision with the answers passed, the same answers reopen nothing.
        db.Deliverables.Add(new DeliverableRow { WorkItemId = docId, Iter = 25, Score = 95, Verdict = "pass", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        Assert.False(await PlanGaps.ReopenForLateAnswersAsync(db, SpawnId, default));
    }

    /// <summary>
    /// A plan question nobody answered in time takes the recommended option
    /// (<see cref="OpenQuestionAutoAnswer.FindDuePlanAsync"/>). The plan records it as a
    /// default, and the answer the operator changes it to afterwards replaces it, whether
    /// or not the plan's last iteration passed.
    /// </summary>
    [Fact]
    public async Task An_Answer_Forge_Picked_Is_Written_In_As_A_Default_And_A_Changed_Answer_Reopens_The_Plan()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string SpawnId = "spawn-WI-default";
        var docId = PlanGaps.DocWorkItemId(SpawnId);
        var passedAt = DateTimeOffset.UtcNow.AddHours(-2);
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = SpawnId,
            StoryId = "WI-default",
            StoryTitle = "default",
            Phase = StorySpawnPhases.Implement,
            DecompositionApproved = true,
            PlanDocPrsJson = """[{"key":"implementation-plan","branch":null,"prId":"PR #3"}]""",
            CreatedAt = passedAt,
            UpdatedAt = passedAt,
        });
        db.Deliverables.Add(new DeliverableRow { WorkItemId = docId, Iter = 24, Score = 94, Verdict = "pass", CreatedAt = passedAt });
        var question = new DeliverableQuestionRow
        {
            WorkItemId = docId, ExternalId = "lane-gate-overlap", Iter = 24, Text = "May two lanes overlap?", Kind = "choice", CreatedAt = passedAt,
            Answer = "No, queue them", AnsweredAt = passedAt.AddHours(2), AnsweredBy = OpenQuestionAutoAnswer.Actor,
        };
        db.DeliverableQuestions.Add(question);
        await db.SaveChangesAsync();

        Assert.True(await PlanGaps.ReopenForLateAnswersAsync(db, SpawnId, default));

        var gap = await db.OperatorPrompts.AsNoTracking().SingleAsync();
        Assert.Contains(
            "`lane-gate-overlap` (May two lanes overlap?): No, queue them. (Nobody answered in time, so Forge took this recommended option. "
            + "Record it in the plan as a default the operator can still change.)",
            gap.Body);
        var spawn = await db.StorySpawns.AsNoTracking().FirstAsync(s => s.Id == SpawnId);
        Assert.StartsWith(PlanGaps.SpawnNotePrefix + ": nobody answered 1 question(s) on implementation-plan.md in time, so Forge took the recommended option", spawn.LastError);
        Assert.Null(PlanDocStateHelpers.GetEntry(spawn, "implementation-plan").PrId);

        // The revision with the default is still being written (its last scored iteration did
        // not pass) when the operator changes the answer: the change still reaches the plan.
        db.Deliverables.Add(new DeliverableRow { WorkItemId = docId, Iter = 25, Score = 80, Verdict = "iterate", CreatedAt = DateTimeOffset.UtcNow });
        question.Answer = "Yes, on different machines";
        question.AnsweredBy = "operator";
        question.AnsweredAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        Assert.False(await PlanGaps.ReopenForChangedAnswersAsync(db, SpawnId, new[] { question.Id + 1000 }, default));
        Assert.True(await PlanGaps.ReopenForChangedAnswersAsync(db, SpawnId, new[] { question.Id }, default));

        var change = (await db.OperatorPrompts.AsNoTracking().ToListAsync()).Single(p => p.Id != gap.Id);
        Assert.Equal(docId, change.WorkstreamId);
        Assert.Equal(PlanGaps.Author, change.CreatedBy);
        Assert.Contains("THE OPERATOR CHANGED", change.Body);
        Assert.Contains("`lane-gate-overlap` (May two lanes overlap?): Yes, on different machines.", change.Body);
        Assert.DoesNotContain("Forge took this recommended option", change.Body);
        spawn = await db.StorySpawns.AsNoTracking().FirstAsync(s => s.Id == SpawnId);
        Assert.StartsWith(PlanGaps.SpawnNotePrefix + ": you changed 1 answer(s) on implementation-plan.md", spawn.LastError);

        // A plan still in the plan phase takes changed answers through its own loop.
        var tracked = await db.StorySpawns.FirstAsync(s => s.Id == SpawnId);
        tracked.Phase = StorySpawnPhases.Plan;
        await db.SaveChangesAsync();
        Assert.False(await PlanGaps.ReopenForChangedAnswersAsync(db, SpawnId, new[] { question.Id }, default));
    }

    [Fact]
    public async Task Unanswered_Questions_Are_Those_The_Latest_Iteration_Asks_And_Nobody_Answered()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string Doc = "plan-doc:spawn-WI-q:implementation-plan.md";
        db.DeliverableQuestions.AddRange(
            new DeliverableQuestionRow { WorkItemId = Doc, ExternalId = "dropped", Iter = 1, Text = "No longer asked" },
            new DeliverableQuestionRow { WorkItemId = Doc, ExternalId = "answered", Iter = 2, Text = "Answered earlier", Answer = "yes", AnsweredAt = DateTimeOffset.UtcNow },
            new DeliverableQuestionRow { WorkItemId = Doc, ExternalId = "answered", Iter = 3, Text = "Answered earlier, asked again" },
            new DeliverableQuestionRow { WorkItemId = Doc, ExternalId = "open", Iter = 2, Text = "Open, older wording" },
            new DeliverableQuestionRow { WorkItemId = Doc, ExternalId = "open", Iter = 3, Text = "Open, current wording" });
        await db.SaveChangesAsync();

        Assert.Equal(new[] { "Open, current wording" }, await PlanGaps.UnansweredQuestionsAsync(db, Doc, 3, default));
    }

    [Fact]
    public async Task A_Merged_Revision_Resumes_Stages_Stalled_On_An_Operator_Step()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string SpawnId = "spawn-WI-opwait";
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = SpawnId,
            StoryId = "WI-opwait",
            StoryTitle = "opwait",
            Phase = StorySpawnPhases.Implement,
            DecompositionApproved = true,
            PlanDocPrsJson = """[{"key":"implementation-plan","branch":null,"prId":"PR #3"}]""",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        var waiting = Ws(SpawnId, "ws-op-wait", WorkstreamStatuses.Stalled, "phase-a/stage-publisher");
        waiting.StallReason = $"{PlanGaps.OperatorWaitReasonPrefix}: the security review question is unanswered.";
        var offTask = Ws(SpawnId, "ws-off-task", WorkstreamStatuses.Stalled, "phase-a/stage-share");
        offTask.StallReason = "Off-task: the agent left its declared scope.";
        db.Workstreams.AddRange(waiting, offTask, Ws(SpawnId, "ws-reporter", "active", "phase-a/stage-tools"));
        db.WorkItems.Add(new WorkItemRow
        {
            Id = "ws-op-wait",
            Type = "step",
            State = "active",
            Title = "publisher",
            ExecutionStatus = ExecutionStatuses.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        await PlanGaps.RecordAsync(db, SpawnId, "ws-reporter", new[] { "The tool registry path is undecided." }, default);
        db.ChangeTracker.Clear();

        var finish = await PlanGaps.FinishAsync(db, SpawnId, "PR #7", default);

        Assert.Equal(new[] { "ws-op-wait", "ws-reporter" }, finish.Resumed.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(new[] { "ws-off-task", "ws-op-wait" }, finish.Notified.OrderBy(x => x, StringComparer.Ordinal));
        var rows = await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == SpawnId).ToDictionaryAsync(w => w.Id);
        Assert.Equal("active", rows["ws-op-wait"].Status);
        Assert.Null(rows["ws-op-wait"].StallReason);
        Assert.Equal(WorkstreamStatuses.Stalled, rows["ws-off-task"].Status);
        Assert.StartsWith("Off-task", rows["ws-off-task"].StallReason);
        Assert.Equal(ExecutionStatuses.Queued, (await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == "ws-op-wait")).ExecutionStatus);
        Assert.Contains("PR #7", (await db.OperatorPrompts.AsNoTracking().SingleAsync(p => p.WorkstreamId == "ws-op-wait" && p.CreatedBy == PlanGaps.RevisedAuthor)).Body);
    }

    [Fact]
    public async Task A_Stage_Marked_Stalled_That_Reports_A_Gap_Runs_Again_After_The_Revision()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string SpawnId = "spawn-WI-stalledgap";
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = SpawnId,
            StoryId = "WI-stalledgap",
            StoryTitle = "stalledgap",
            Phase = StorySpawnPhases.Implement,
            DecompositionApproved = true,
            PlanDocPrsJson = """[{"key":"implementation-plan","branch":null,"prId":"PR #3"}]""",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        // The run that reports the gap started just before the stall was recorded.
        var reporter = Ws(SpawnId, "ws-stalled-reporter", WorkstreamStatuses.Stalled, "phase-a/stage-catalogue-e2e");
        reporter.StallReason = "qa-e2e producer failed: InvalidOperationException: Gen-eval loop ended with verdict=stalled-no-convergence";

        // A row an earlier build paused: it kept "stalled" as the status to go back to.
        var earlier = Ws(SpawnId, "ws-paused-by-earlier-build", "paused", "phase-a/stage-notes-e2e");
        earlier.PausedFromStatus = WorkstreamStatuses.Stalled;
        earlier.StallReason = $"{PlanGaps.WaitingReasonPrefix}: implementation-plan.md is being revised to settle a gap this stage found.";
        db.Workstreams.AddRange(reporter, earlier);
        await db.SaveChangesAsync();

        await PlanGaps.RecordAsync(db, SpawnId, "ws-stalled-reporter", new[] { "The tree check names a commit the merged head no longer matches." }, default);

        var rows = await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == SpawnId).ToDictionaryAsync(w => w.Id);
        Assert.Equal("paused", rows["ws-stalled-reporter"].Status);
        Assert.Equal("active", rows["ws-stalled-reporter"].PausedFromStatus);
        Assert.StartsWith(PlanGaps.WaitingReasonPrefix, rows["ws-stalled-reporter"].StallReason);

        db.ChangeTracker.Clear();
        var finish = await PlanGaps.FinishAsync(db, SpawnId, "PR #8", default);

        Assert.Equal(
            new[] { "ws-paused-by-earlier-build", "ws-stalled-reporter" },
            finish.Resumed.OrderBy(x => x, StringComparer.Ordinal));
        rows = await db.Workstreams.AsNoTracking().Where(w => w.StorySpawnId == SpawnId).ToDictionaryAsync(w => w.Id);
        Assert.All(rows.Values, w =>
        {
            Assert.Equal("active", w.Status);
            Assert.Null(w.StallReason);
            Assert.Null(w.PausedFromStatus);
        });
    }

    [Fact]
    public async Task A_Legacy_Single_Branch_Plan_Records_No_Gap()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = "spawn-WI-legacy",
            StoryId = "WI-legacy",
            StoryTitle = "legacy",
            Phase = StorySpawnPhases.Implement,
            PlanDocPrsJson = null,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        db.Workstreams.Add(Ws("spawn-WI-legacy", "ws-legacy", "active", "phase-a/stage-a"));
        await db.SaveChangesAsync();

        var result = await PlanGaps.RecordAsync(db, "spawn-WI-legacy", "ws-legacy", new[] { "gap" }, default);

        Assert.False(result.Recorded);
        Assert.Equal("active", (await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == "ws-legacy")).Status);
        Assert.False(await db.OperatorPrompts.AnyAsync());
    }

    private static WorkstreamRow Ws(string spawnId, string id, string status, string anchor) => new()
    {
        Id = id,
        Name = id,
        Branch = $"ws/{id}",
        Base = "main",
        Epic = "WI-gap",
        Status = status,
        WorktreeJson = "[]",
        AgentsJson = "[]",
        PrsJson = "[]",
        CardsJson = "[]",
        Summary = id,
        StorySpawnId = spawnId,
        PlanAnchor = anchor,
    };

    private static async Task<(ForgeWebApplicationFactory f, ProductDbContext db, DeliverableLoop loop)> SetupAsync(string workItemId)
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
        await control.SaveChangesAsync(); await db.SaveChangesAsync();
        return (f, db, new DeliverableLoop(control, db));
    }

    private static DeliverableLoopRequest Request(
        string workItemId,
        Queue<string> turns,
        Queue<int> scores,
        Action onEvaluate,
        bool gapMode = false,
        bool reopen = false) => new(
            workItemId, "crew-x", "gen-1", "eval-1",
            Generator: (_, _, _) => Task.FromResult(new GeneratorRunOutput(turns.Dequeue(), 1m, 100, 50)),
            Evaluator: (_, _, _) =>
            {
                onEvaluate();
                return Task.FromResult(new EvaluatorRunOutput(Fence + "json\n{ \"score\": " + scores.Dequeue() + " }\n" + Fence, 0.5m));
            },
            MaxIterations: 6,
            PlanGapsInsteadOfQuestions: gapMode,
            ReopenAfterPass: reopen);
}