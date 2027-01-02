// -----------------------------------------------------------------------
// <copyright file="OpenQuestionAutoAnswerTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Forge.Api.Persistence;
using Forge.Api.Services;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Chat;
using Forge.Api.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// An open question nobody answers within the timeout (30 minutes) gets its
/// default option picked by Forge, recorded as <see cref="OpenQuestionAutoAnswer.Actor"/>,
/// so the workstream continues instead of waiting on the operator.
/// </summary>
public sealed class OpenQuestionAutoAnswerTests : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan PlanTimeout = TimeSpan.FromHours(2);
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] Options = { "Use the cache", "Skip the cache", QuestionOptions.BestJudgmentChoice, QuestionOptions.DeferChoice };

    private readonly List<SqliteConnection> openConns = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var c in this.openConns) await c.DisposeAsync();
    }

    [Fact]
    public void Default_Is_The_Recommendation_Then_Best_Judgment_Then_The_First_Option_Not_Defer()
    {
        Assert.Equal(
            new AutoAnswerPick("Skip the cache", OpenQuestionAutoAnswer.BasisRecommended),
            OpenQuestionAutoAnswer.PickDefault(new[] { Row("q", Options, Explanation(recommendation: " skip THE cache ")) }));
        Assert.Equal(
            new AutoAnswerPick(QuestionOptions.BestJudgmentChoice, OpenQuestionAutoAnswer.BasisBestJudgment),
            OpenQuestionAutoAnswer.PickDefault(new[] { Row("q", Options, Explanation(recommendation: "Not one of the options")) }));
        Assert.Equal(
            new AutoAnswerPick("Use the cache", OpenQuestionAutoAnswer.BasisFirstOption),
            OpenQuestionAutoAnswer.PickDefault(new[] { Row("q", new[] { QuestionOptions.DeferChoice, "Use the cache" }, null) }));
        Assert.Equal(
            new AutoAnswerPick(QuestionOptions.DeferChoice, OpenQuestionAutoAnswer.BasisFirstOption),
            OpenQuestionAutoAnswer.PickDefault(new[] { Row("q", new[] { QuestionOptions.DeferChoice }, null) }));
    }

    [Fact]
    public void Default_Never_Parks_The_Work_And_Needs_An_Option()
    {
        // The recommendation parks the workstream, so the next default is used.
        var parksRecommended = Explanation(recommendation: "Use the cache", parks: new[] { "use the cache" });
        Assert.Equal(
            QuestionOptions.BestJudgmentChoice,
            OpenQuestionAutoAnswer.PickDefault(new[] { Row("q", Options, parksRecommended) })!.Choice);

        Assert.Null(OpenQuestionAutoAnswer.PickDefault(new[] { Row("q", new[] { "Wait for PR #12" }, Explanation(null, new[] { "Wait for PR #12" })) }));
        Assert.Null(OpenQuestionAutoAnswer.PickDefault(new[] { Row("q", Array.Empty<string>(), null) }));
        Assert.Null(OpenQuestionAutoAnswer.PickDefault(Array.Empty<DeliverableQuestionRow>()));
    }

    [Fact]
    public void Default_Reads_The_Explanation_From_Any_Row_And_Options_From_The_Newest()
    {
        var older = Row("q", Options, Explanation(recommendation: "Skip the cache"), iter: 1);
        var newer = Row("q", Options, null, iter: 2);

        Assert.Equal("Skip the cache", OpenQuestionAutoAnswer.PickDefault(new[] { newer, older })!.Choice);
    }

    [Fact]
    public async Task Only_Questions_Waiting_Past_The_Timeout_On_Running_Work_Are_Due()
    {
        await using var sp = await this.BuildServicesAsync();
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();

        db.Workstreams.AddRange(
            new WorkstreamRow { Id = "ws-active", Name = "active", Status = "active" },
            new WorkstreamRow { Id = "ws-complete", Name = "complete", Status = "complete" },
            new WorkstreamRow { Id = "ws-planning", Name = "planning", Status = "planning" },
            new WorkstreamRow { Id = "ws-parked", Name = "parked", Status = "stalled", StallReason = "Evaluator terminal verdict 'stalled-questions' at iter 4" },
            new WorkstreamRow { Id = "ws-stalled-other", Name = "stalled", Status = "stalled", StallReason = "2 generator turns in a row exceeded the wall-clock budget" });
        db.WorkItems.AddRange(
            new WorkItemRow { Id = "wi-awaiting", ExecutionStatus = ExecutionStatuses.AwaitingAnswers },
            new WorkItemRow { Id = "wi-completed", ExecutionStatus = ExecutionStatuses.Completed });

        Add(db, "ws-active", "overdue", Now.AddMinutes(-31), recommendation: "Skip the cache");
        Add(db, "ws-active", "fresh", Now.AddMinutes(-29));
        // Re-asked recently, but first asked 45 minutes ago: the wait runs from the first ask.
        Add(db, "ws-active", "re-asked", Now.AddMinutes(-45), iter: 1);
        Add(db, "ws-active", "re-asked", Now.AddMinutes(-2), iter: 3);
        // Answered on an older row; the re-asked row is blank but the question is answered.
        Add(db, "ws-active", "answered-earlier", Now.AddHours(-2), iter: 1, answer: "Use the cache");
        Add(db, "ws-active", "answered-earlier", Now.AddHours(-1), iter: 2);
        Add(db, "ws-active", "parks-only", Now.AddHours(-1), choices: new[] { "Wait for PR #12" }, parks: new[] { "Wait for PR #12" });
        Add(db, "ws-parked", "parked-q", Now.AddHours(-1));
        Add(db, "wi-awaiting", "bare-q", Now.AddHours(-1));
        Add(db, "ws-complete", "old", Now.AddDays(-30));
        Add(db, "ws-planning", "not-started", Now.AddHours(-1));
        Add(db, "ws-stalled-other", "timeouts", Now.AddHours(-1));
        Add(db, "wi-completed", "done", Now.AddHours(-1));
        Add(db, "plan-doc:spawn-x:architecture.md", "design", Now.AddHours(-1));
        await db.SaveChangesAsync();

        var due = await OpenQuestionAutoAnswer.FindDueAsync(db, Now, Timeout, default);

        Assert.Equal(
            new[] { "wi-awaiting/bare-q", "ws-active/overdue", "ws-active/re-asked", "ws-parked/parked-q" },
            due.Select(d => $"{d.WorkItemId}/{d.ExternalId}").OrderBy(s => s, StringComparer.Ordinal));
        var overdue = due.Single(d => d.ExternalId == "overdue");
        Assert.Equal("Skip the cache", overdue.Choice);
        Assert.Equal(OpenQuestionAutoAnswer.BasisRecommended, overdue.Basis);
        var reAsked = due.Single(d => d.ExternalId == "re-asked");
        Assert.Equal(Now.AddMinutes(-45), reAsked.FirstAskedAt);
        Assert.Equal(
            await db.DeliverableQuestions.Where(q => q.ExternalId == "re-asked" && q.Iter == 3).Select(q => q.Id).SingleAsync(),
            reAsked.Revision);
    }

    [Fact]
    public async Task Next_Prompt_Says_Which_Answers_Were_Picked_Automatically()
    {
        await using var sp = await this.BuildServicesAsync();
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        Add(db, "ws-a", "by-operator", Now, answer: "Use the cache");
        var auto = Add(db, "ws-a", "by-forge", Now, answer: "Skip the cache");
        auto.AnsweredBy = OpenQuestionAutoAnswer.Actor;
        await db.SaveChangesAsync();

        var block = await DeliverableLoop.BuildOperatorAnswersBlockAsync(control, db, "ws-a", default);

        var operatorPart = block[block.IndexOf("**by-operator**", StringComparison.Ordinal)..];
        var forgePart = block[block.IndexOf("**by-forge**", StringComparison.Ordinal)..block.IndexOf("**by-operator**", StringComparison.Ordinal)];
        Assert.Contains("→ Skip the cache", forgePart);
        Assert.Contains("Auto-answered", forgePart);
        Assert.DoesNotContain("Auto-answered", operatorPart);
    }

    [Fact]
    public async Task Reconciler_Answers_Overdue_Questions_Resumes_The_Stage_And_Leaves_The_Rest()
    {
        await using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrations */ }
        await f.SeedProductAsync();

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            db.WorkItems.Add(new WorkItemRow { Id = "ws-auto-parked", RepoId = "repo-p", ExecutionStatus = ExecutionStatuses.AwaitingAnswers });
            db.Workstreams.AddRange(
                new WorkstreamRow { Id = "ws-auto-parked", RepoId = "repo-p", Status = "stalled", StallReason = "Evaluator terminal verdict 'stalled-questions' at iter 3" },
                new WorkstreamRow { Id = "ws-auto-fresh", RepoId = "repo-p", Status = "active" });
            Add(db, "ws-auto-parked", "cache-mode", Now.AddMinutes(-40), recommendation: "Skip the cache");
            Add(db, "ws-auto-parked", "naming", Now.AddMinutes(-35));
            Add(db, "ws-auto-fresh", "fresh", Now.AddMinutes(-5));
            await db.SaveChangesAsync();
        }

        var reconciler = f.Services.GetRequiredService<OpenQuestionAutoAnswerReconciler>();
        Assert.Equal(2, await reconciler.RunOnceAsync(Now, default));
        Assert.Equal(0, await reconciler.RunOnceAsync(Now, default)); // nothing left to answer

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var parked = await db.DeliverableQuestions.AsNoTracking().Where(q => q.WorkItemId == "ws-auto-parked").ToListAsync();
            Assert.Equal("Skip the cache", parked.Single(q => q.ExternalId == "cache-mode").Answer);
            Assert.Equal(QuestionOptions.BestJudgmentChoice, parked.Single(q => q.ExternalId == "naming").Answer);
            Assert.All(parked, q => Assert.Equal(OpenQuestionAutoAnswer.Actor, q.AnsweredBy));

            var ws = await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == "ws-auto-parked");
            Assert.Equal("active", ws.Status);
            Assert.Null(ws.StallReason);
            Assert.Equal(ExecutionStatuses.Queued, (await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == "ws-auto-parked")).ExecutionStatus);
            Assert.Equal(2, await db.ChatActionReceipts.CountAsync(r => r.TargetId == "ws-auto-parked" && r.Action == OpenQuestionAutoAnswer.ReceiptAction));

            Assert.Null((await db.DeliverableQuestions.AsNoTracking().SingleAsync(q => q.WorkItemId == "ws-auto-fresh")).Answer);

            // One chat notice for the stage, naming both questions and the options picked.
            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var notice = await control.ChatNotifications.AsNoTracking()
                .SingleAsync(n => n.Kind == Forge.Api.Services.Chat.ChatEventCatalog.QuestionsAutoAnswered);
            Assert.Equal("ws-auto-parked", notice.WorkItemId);
            Assert.Contains("Question cache-mode\n  → Skip the cache (★ recommended)", notice.Body);
            Assert.Contains("Question naming\n  → " + QuestionOptions.BestJudgmentChoice, notice.Body);
        }
    }

    [Fact]
    public async Task Auto_Answer_Never_Overwrites_An_Operator_Answer()
    {
        await using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrations */ }
        await f.SeedProductAsync();

        long revision;
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            db.Workstreams.Add(new WorkstreamRow { Id = "ws-auto-race", RepoId = "repo-p", Status = "active" });
            var q = Add(db, "ws-auto-race", "cache-mode", Now.AddHours(-1), answer: "Use the cache");
            q.AnsweredBy = "operator";
            await db.SaveChangesAsync();
            revision = q.Id;
        }

        using var productScope = ProductDbContextFactory.PushAsyncLocalSlug("p");
        OpenQuestionAnswerResult result;
        using (var scope = f.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<IOpenQuestionService>();
            result = await svc.AutoAnswerAsync("ws-auto-race", new[] { new OpenQuestionAnswer("cache-mode", "Skip the cache", revision, EditExisting: true) }, default);
        }

        Assert.Equal(0, result.AcceptedCount);
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var q = await db.DeliverableQuestions.AsNoTracking().SingleAsync(x => x.WorkItemId == "ws-auto-race");
            Assert.Equal("Use the cache", q.Answer);
            Assert.Equal("operator", q.AnsweredBy);
        }
    }

    /// <summary>
    /// A question on the implementation plan of a story being implemented holds the
    /// revised plan's merge, and the stages that wait for the plan with it. Nobody
    /// answering for 2 hours, it takes the plan agent's recommended option. Every other
    /// plan-doc question stays with the operator.
    /// </summary>
    [Fact]
    public async Task Plan_Questions_Are_Due_Only_On_A_Plan_Being_Implemented_After_Two_Hours_With_A_Recommendation()
    {
        await using var sp = await this.BuildServicesAsync();
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();

        db.StorySpawns.AddRange(
            Spawn("spawn-impl", StorySpawnPhases.Implement),
            Spawn("spawn-plan", StorySpawnPhases.Plan),
            Spawn("spawn-paused", StorySpawnPhases.Paused),
            Spawn("spawn-legacy", StorySpawnPhases.Implement, perDocBranches: false));
        var plan = PlanGaps.DocWorkItemId("spawn-impl");
        db.Deliverables.Add(new DeliverableRow { WorkItemId = plan, Iter = 5, Score = 93, Verdict = "pass", CreatedAt = Now.AddHours(-3) });
        Add(db, plan, "overdue", Now.AddMinutes(-121), iter: 5, recommendation: "Skip the cache");
        Add(db, plan, "fresh", Now.AddMinutes(-119), iter: 5, recommendation: "Skip the cache");
        // No recommendation: a plan question never falls back to "best judgment".
        Add(db, plan, "no-recommendation", Now.AddHours(-3), iter: 5);
        // Asked by iteration 3 and dropped since: it no longer holds the plan.
        Add(db, plan, "dropped", Now.AddHours(-5), iter: 3, recommendation: "Skip the cache");
        Add(db, plan, "answered", Now.AddHours(-3), iter: 5, answer: "Use the cache", recommendation: "Skip the cache");
        Add(db, "plan-doc:spawn-impl:architecture.md", "design", Now.AddHours(-3), recommendation: "Skip the cache");
        foreach (var other in new[] { "spawn-plan", "spawn-paused", "spawn-legacy" })
        {
            Add(db, PlanGaps.DocWorkItemId(other), "q-" + other, Now.AddHours(-3), recommendation: "Skip the cache");
        }

        await db.SaveChangesAsync();

        var only = Assert.Single(await OpenQuestionAutoAnswer.FindDuePlanAsync(db, Now, PlanTimeout, default));
        Assert.Equal(
            (plan, "overdue", "Skip the cache", OpenQuestionAutoAnswer.BasisRecommended, Now.AddMinutes(-121)),
            (only.WorkItemId, only.ExternalId, only.Choice, only.Basis, only.FirstAskedAt));

        // The 30-minute sweep for running work still leaves every plan-doc question alone.
        Assert.Empty(await OpenQuestionAutoAnswer.FindDueAsync(db, Now, Timeout, default));
    }

    /// <summary>
    /// hci:CSV-BENCH (2027-01-01): a plan reopened through a gap counts its iterations from
    /// 1 again. Its latest revision parked on one question at iteration 10, while an earlier
    /// revision had reached iteration 28, so the question was never due and the plan waited
    /// 8 hours. The iteration a plan is on is its newest one, not its highest number, and a
    /// parked plan is held by every unanswered question, also one its last iteration dropped.
    /// </summary>
    [Fact]
    public async Task Plan_Questions_Are_Due_On_The_Newest_Iteration_When_An_Earlier_Revision_Reached_A_Higher_Number()
    {
        await using var sp = await this.BuildServicesAsync();
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();

        db.StorySpawns.AddRange(Spawn("spawn-parked", StorySpawnPhases.Implement), Spawn("spawn-passed", StorySpawnPhases.Implement));
        foreach (var (spawnId, verdict) in new[] { ("spawn-parked", "stalled-questions"), ("spawn-passed", "pass") })
        {
            var plan = PlanGaps.DocWorkItemId(spawnId);
            // An earlier revision: 28 iterations, its question answered.
            db.Deliverables.Add(new DeliverableRow { WorkItemId = plan, Iter = 28, Score = 89, Verdict = "stalled-no-convergence", CreatedAt = Now.AddHours(-14) });
            Add(db, plan, "controller-route", Now.AddHours(-15), iter: 28, answer: "Use the cache", recommendation: "Skip the cache");
            // The latest revision: iteration 4 asked a question iteration 10 dropped, and
            // iterations 3 to 10 asked the one the plan ends on.
            Add(db, plan, "dropped", Now.AddHours(-8), iter: 4, recommendation: "Skip the cache");
            Add(db, plan, "lab8-recovery", Now.AddHours(-8), iter: 3, recommendation: "Skip the cache");
            Add(db, plan, "lab8-recovery", Now.AddHours(-7), iter: 10, recommendation: "Skip the cache");
            db.Deliverables.Add(new DeliverableRow { WorkItemId = plan, Iter = 10, Score = 89, Verdict = verdict, CreatedAt = Now.AddHours(-7) });
        }

        await db.SaveChangesAsync();

        var due = (await OpenQuestionAutoAnswer.FindDuePlanAsync(db, Now, PlanTimeout, default))
            .Select(d => (d.WorkItemId, d.ExternalId, d.Choice, d.FirstAskedAt))
            .OrderBy(d => d.WorkItemId, StringComparer.Ordinal).ThenBy(d => d.ExternalId, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(
            new[]
            {
                (PlanGaps.DocWorkItemId("spawn-parked"), "dropped", "Skip the cache", Now.AddHours(-8)),
                (PlanGaps.DocWorkItemId("spawn-parked"), "lab8-recovery", "Skip the cache", Now.AddHours(-8)),
                (PlanGaps.DocWorkItemId("spawn-passed"), "lab8-recovery", "Skip the cache", Now.AddHours(-8)),
            },
            due);
    }

    /// <summary>
    /// harness:DSH-M5 (2026-12-11): a plan revision passed at 4:34 AM asking one question,
    /// and the stage that reported the gap stayed paused until the operator answered at
    /// 10:46 AM. The reconciler now takes the recommended option, which reopens the plan
    /// to write it in as a default, and tells the operator in chat.
    /// </summary>
    [Fact]
    public async Task Reconciler_Takes_The_Recommended_Option_For_A_Held_Plan_Question_And_Reopens_The_Plan()
    {
        await using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrations */ }
        await f.SeedProductAsync();
        const string SpawnId = "spawn-auto-plan";
        var plan = PlanGaps.DocWorkItemId(SpawnId);

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            db.StorySpawns.Add(Spawn(SpawnId, StorySpawnPhases.Implement));
            db.Deliverables.Add(new DeliverableRow { WorkItemId = plan, Iter = 24, Score = 94, Verdict = "pass", CreatedAt = Now.AddHours(-3) });
            Add(db, plan, "lane-gate-overlap", Now.AddHours(-3), iter: 24, recommendation: "Skip the cache");
            await db.SaveChangesAsync();
        }

        var reconciler = f.Services.GetRequiredService<OpenQuestionAutoAnswerReconciler>();
        Assert.Equal(1, await reconciler.RunOnceAsync(Now, default));
        Assert.Equal(0, await reconciler.RunOnceAsync(Now, default)); // nothing left to answer

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var question = await db.DeliverableQuestions.AsNoTracking().SingleAsync(q => q.WorkItemId == plan);
            Assert.Equal("Skip the cache", question.Answer);
            Assert.Equal(OpenQuestionAutoAnswer.Actor, question.AnsweredBy);

            // The answer went to the plan as a gap, marked as a default the operator did not choose.
            var gap = await db.OperatorPrompts.AsNoTracking().SingleAsync(p => p.WorkstreamId == plan && p.CreatedBy == PlanGaps.Author);
            Assert.Contains("ANSWERS ARRIVED", gap.Body);
            Assert.Contains("`lane-gate-overlap` (Question lane-gate-overlap): Skip the cache. (Nobody answered in time, so Forge took this recommended option.", gap.Body);

            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var notice = await control.ChatNotifications.AsNoTracking()
                .SingleAsync(n => n.Kind == Forge.Api.Services.Chat.ChatEventCatalog.QuestionsAutoAnswered);
            Assert.Equal(plan, notice.WorkItemId);
            Assert.Equal(SpawnId, notice.SpawnId);
            Assert.Contains("Nobody answered within 2 h", notice.Body);
            Assert.Contains("Question lane-gate-overlap\n  → Skip the cache (★ recommended)", notice.Body);
        }
    }

    /// <summary>
    /// The Questions panel shows when a plan question will take its recommended option.
    /// The operator can overrule an option Forge picked: changing the answer there
    /// reopens the plan again, with the new answer and no "default" mark.
    /// </summary>
    [Fact]
    public async Task Operator_Change_To_An_Automatic_Plan_Answer_Reopens_The_Plan_With_The_New_Answer()
    {
        await using var f = new ChatRuntimeTestFactory();
        await f.SetupAsync();
        // The factory's story: in the implement phase, on a repo "owner-p" may act on.
        const string SpawnId = "shared";
        var plan = PlanGaps.DocWorkItemId(SpawnId);
        await f.WithAsync(async sp =>
        {
            var db = sp.GetRequiredService<IProductDbContextFactory>().CreateFor("p");
            (await db.StorySpawns.SingleAsync(s => s.Id == SpawnId)).PlanDocPrsJson = Spawn(SpawnId, StorySpawnPhases.Implement).PlanDocPrsJson;
            var picked = Add(db, plan, "lane-gate-overlap", DateTimeOffset.UtcNow.AddMinutes(-5), iter: 24, answer: "Skip the cache");
            picked.AnsweredBy = OpenQuestionAutoAnswer.Actor;
            Add(db, plan, "host-count", Now, iter: 24, recommendation: "Skip the cache");
            await db.SaveChangesAsync();
        });
        var question = await f.ReadAsync(sp => sp.GetRequiredService<IProductDbContextFactory>().CreateFor("p")
            .DeliverableQuestions.AsNoTracking().SingleAsync(q => q.WorkItemId == plan && q.ExternalId == "lane-gate-overlap"));

        using var client = await f.PairedClientAsync("owner-p");
        client.DefaultRequestHeaders.Add("X-Forge-ProductId", "p");
        var questions = $"/api/work-items/{Uri.EscapeDataString(plan)}/questions";

        using (var listed = await client.GetAsync(questions + "?productId=p"))
        {
            Assert.True(listed.IsSuccessStatusCode, await listed.Content.ReadAsStringAsync());
            var items = (await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray()
                .ToDictionary(i => i.GetProperty("externalId").GetString()!);
            Assert.Equal("Skip the cache", items["host-count"].GetProperty("autoAnswerChoice").GetString());
            Assert.Equal(Now + PlanTimeout, items["host-count"].GetProperty("autoAnswerAt").GetDateTimeOffset());
            Assert.True(items["lane-gate-overlap"].GetProperty("autoAnswered").GetBoolean());
            Assert.Equal(JsonValueKind.Null, items["lane-gate-overlap"].GetProperty("autoAnswerAt").ValueKind);
        }

        var endpoint = questions + "/answer?productId=p";
        var change = new
        {
            answers = new[]
            {
                new
                {
                    externalId = "lane-gate-overlap", answer = "Use the cache", expectedRevision = question.Id, editExisting = true,
                    expectedAnswerRevision = question.AnsweredAt!.Value.ToString("O"),
                },
            },
        };
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(endpoint, change)).StatusCode);

        var gap = await f.ReadAsync(sp => sp.GetRequiredService<IProductDbContextFactory>().CreateFor("p")
            .OperatorPrompts.AsNoTracking().SingleAsync(p => p.WorkstreamId == plan && p.CreatedBy == PlanGaps.Author));
        Assert.Contains("THE OPERATOR CHANGED", gap.Body);
        Assert.Contains("`lane-gate-overlap` (Question lane-gate-overlap): Use the cache.", gap.Body);
        Assert.DoesNotContain("Forge took this recommended option", gap.Body);
    }

    private static StorySpawnRow Spawn(string id, string phase, bool perDocBranches = true) => new()
    {
        Id = id,
        StoryId = "WI-" + id,
        StoryTitle = id,
        Phase = phase,
        DecompositionApproved = true,
        PlanDocPrsJson = perDocBranches ? """[{"key":"implementation-plan","branch":null,"prId":"PR #3"}]""" : null,
    };

    private static DeliverableQuestionRow Add(
        ProductDbContext db, string workItemId, string id, DateTimeOffset createdAt, int iter = 1, string? answer = null,
        string? recommendation = null, string[]? choices = null, string[]? parks = null)
    {
        var row = Row(id, choices ?? Options, Explanation(recommendation, parks), iter);
        row.WorkItemId = workItemId;
        row.CreatedAt = createdAt;
        row.Answer = answer;
        row.AnsweredAt = answer is null ? null : createdAt;
        db.DeliverableQuestions.Add(row);
        return row;
    }

    private static DeliverableQuestionRow Row(string id, string[] choices, string? explanationJson, int iter = 1) => new()
    {
        ExternalId = id,
        WorkItemId = "ws",
        Iter = iter,
        Kind = "choice",
        Text = "Question " + id,
        ChoicesJson = JsonSerializer.Serialize(choices),
        ExplanationJson = explanationJson,
        CreatedAt = Now,
    };

    private static string? Explanation(string? recommendation, string[]? parks = null)
    {
        if (recommendation is null && parks is null) return null;
        var explanation = new Dictionary<string, object>();
        if (recommendation is not null) explanation["recommendation"] = recommendation;
        if (parks is not null) explanation["parks"] = parks;
        return JsonSerializer.Serialize(explanation);
    }

    private async Task<ServiceProvider> BuildServicesAsync()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        this.openConns.Add(conn);

        var services = new ServiceCollection();
        services.AddDbContext<ControlDbContext>(opt => opt.UseSqlite(conn));
        services.AddDbContext<ProductDbContext>(opt => opt.UseSqlite(conn));
        var sp = services.BuildServiceProvider();

        using var scope = sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ControlDbContext>().Database.EnsureCreatedAsync();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        foreach (var stmt in db.Database.GenerateCreateScript().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = stmt.Trim();
            if (trimmed.Length == 0) continue;
            try { await db.Database.ExecuteSqlRawAsync(trimmed); }
            catch { /* tables Control already created */ }
        }

        return sp;
    }
}