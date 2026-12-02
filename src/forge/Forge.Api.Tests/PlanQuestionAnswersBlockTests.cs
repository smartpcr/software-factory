// -----------------------------------------------------------------------
// <copyright file="PlanQuestionAnswersBlockTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// A stage whose brief says "blocked until the operator answers X" must see the
/// answer to X even when it was given on the plan doc after the plan merged.
/// harness:DSH-VET-BASE Stage 3.4 (2026-12-02) never saw the answer to
/// <c>r3-product-imports-under-pin</c>, wrote notes only, passed with no diff
/// and stalled with nothing to deliver.
/// </summary>
public sealed class PlanQuestionAnswersBlockTests : IAsyncDisposable
{
    private const string SpawnId = "spawn-harness-DSH-VET-BASE";
    private const string StageId = "ws-harness-dsh-vet-base-stage-3-4";
    private const string Brief =
        "- [ ] BLOCKED until the operator answers `r3-product-imports-under-pin`: when the answer arrives, "
        + "split the slice into repair steps. See also stub-exit-signal-scope.";

    private readonly List<SqliteConnection> openConns = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var c in this.openConns) await c.DisposeAsync();
    }

    [Fact]
    public async Task Stage_Gets_The_Latest_Answer_To_Each_Plan_Question_Its_Brief_Names()
    {
        await using var sp = await this.BuildServicesAsync();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
        await SeedAsync(scopeFactory);

        var block = await CrewStoryArtifactStrategy.BuildPlanQuestionAnswersBlockAsync(scopeFactory, StageId, Brief, default);

        Assert.Contains("Operator answers to the plan's questions", block);
        Assert.Contains("**r3-product-imports-under-pin** (raised in implementation-plan.md)", block);
        Assert.Contains("Amend pin 1 to allow a reasoned //lint:ignore scenarioimport", block);
        Assert.DoesNotContain("Keep pin 1 as it is", block); // superseded by the later answer
        Assert.Contains("**stub-exit-signal-scope** (raised in e2e-scenarios.md)", block);
        Assert.DoesNotContain("gofmt-final-newline", block);  // answered, but the brief does not name it
        Assert.DoesNotContain("still-open", block);           // named, but unanswered
        Assert.DoesNotContain("Other story's answer", block); // another spawn's plan question
        Assert.DoesNotContain("**under-pin**", block);        // id inside a longer id is not a mention
        Assert.DoesNotContain("Should not match", block);
    }

    [Fact]
    public async Task Plan_Doc_Work_Items_And_Briefs_Naming_No_Question_Get_Nothing()
    {
        await using var sp = await this.BuildServicesAsync();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
        await SeedAsync(scopeFactory);

        Assert.Equal(string.Empty, await CrewStoryArtifactStrategy.BuildPlanQuestionAnswersBlockAsync(
            scopeFactory, $"plan-doc:{SpawnId}:implementation-plan.md", Brief, default));
        Assert.Equal(string.Empty, await CrewStoryArtifactStrategy.BuildPlanQuestionAnswersBlockAsync(
            scopeFactory, StageId, "Repair the sleeps in the R1 files.", default));
        Assert.Equal(string.Empty, await CrewStoryArtifactStrategy.BuildPlanQuestionAnswersBlockAsync(
            scopeFactory, "ws-unknown", Brief, default));
    }

    [Fact]
    public async Task Generator_And_Evaluator_Blocks_Carry_The_Answers_After_The_Pins()
    {
        await using var sp = await this.BuildServicesAsync();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
        await SeedAsync(scopeFactory);

        var generator = await CrewStoryArtifactStrategy.BuildDecisionPinsBlockAsync(
            scopeFactory, StageId, default, planReferenceText: Brief);
        var evaluator = await CrewStoryArtifactStrategy.BuildEvaluatorOperatorContextBlockAsync(
            scopeFactory, StageId, default, planReferenceText: Brief);
        var withoutBrief = await CrewStoryArtifactStrategy.BuildDecisionPinsBlockAsync(scopeFactory, StageId, default);

        foreach (var block in new[] { generator, evaluator })
        {
            Assert.Contains("Fix the code, never the check.", block);
            Assert.Contains("Amend pin 1 to allow a reasoned //lint:ignore scenarioimport", block);
            Assert.True(
                block.IndexOf("Fix the code, never the check.", StringComparison.Ordinal)
                    < block.IndexOf("Operator answers to the plan's questions", StringComparison.Ordinal),
                "the answers follow the pins");
        }

        Assert.Contains("Fix the code, never the check.", withoutBrief);
        Assert.DoesNotContain("Operator answers to the plan's questions", withoutBrief);
    }

    private static async Task SeedAsync(IServiceScopeFactory scopeFactory)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = SpawnId,
            StoryId = "harness:DSH-VET-BASE",
            Phase = "implement",
            DecisionPinsJson = System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new { workItemId = (string?)null, text = "Fix the code, never the check." },
            }),
        });
        db.Workstreams.Add(new WorkstreamRow { Id = StageId, Name = "Stage 3.4", StorySpawnId = SpawnId, Status = "active" });

        var t = DateTimeOffset.UtcNow;
        Question(db, $"plan-doc:{SpawnId}:implementation-plan.md", "r3-product-imports-under-pin", 4, "How should the R3 imports be repaired?", "Keep pin 1 as it is", t.AddMinutes(-20));
        Question(db, $"plan-doc:{SpawnId}:implementation-plan.md", "r3-product-imports-under-pin", 5, "How should the R3 imports be repaired?", "Amend pin 1 to allow a reasoned //lint:ignore scenarioimport on these 12 files only", t);
        Question(db, $"plan-doc:{SpawnId}:e2e-scenarios.md", "stub-exit-signal-scope", 3, "Which exit signal?", "Exit code only", t);
        Question(db, $"plan-doc:{SpawnId}:architecture.md", "gofmt-final-newline", 2, "Fix final newlines?", "Yes", t);
        Question(db, $"plan-doc:{SpawnId}:architecture.md", "under-pin", 2, "Short id inside a longer one?", "Should not match", t);
        Question(db, $"plan-doc:{SpawnId}:implementation-plan.md", "still-open", 5, "Unanswered", null, t);
        Question(db, "plan-doc:spawn-other:implementation-plan.md", "stub-exit-signal-scope", 1, "Other", "Other story's answer", t.AddMinutes(5));
        await db.SaveChangesAsync();
    }

    private static void Question(ProductDbContext db, string workItemId, string id, int iter, string text, string? answer, DateTimeOffset at) =>
        db.DeliverableQuestions.Add(new DeliverableQuestionRow
        {
            ExternalId = id,
            WorkItemId = workItemId,
            Iter = iter,
            Kind = "choice",
            Text = text,
            Answer = answer,
            AnsweredAt = answer is null ? null : at,
            CreatedAt = at,
        });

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