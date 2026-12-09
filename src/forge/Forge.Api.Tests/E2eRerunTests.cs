// -----------------------------------------------------------------------
// <copyright file="E2eRerunTests.cs" company="Microsoft Corp.">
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
/// A finished E2E stage runs again after its implementation (<see cref="E2eRerun"/>):
/// harness:DSH-M5 stage 1.3-e2e merged with four of five scenarios red (PR #627,
/// 2026-12-08), and a merged workstream cannot be restarted.
/// </summary>
[Collection("Phase28")]
public sealed class E2eRerunTests
{
    private const string SpawnId = "spawn-WI-rerun";
    private const string Impl = "ws-impl";
    private const string E2e = "ws-impl-e2e";

    [Fact]
    public async Task A_Rerun_Is_A_New_E2E_Amend_That_Waits_For_The_Implementation_And_Holds_Its_Dependents()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        await SeedAsync(db);

        var result = await E2eRerun.AddAsync(db, E2e, "scenarios red on main", default);

        Assert.True(result.Created);
        var rerun = result.Rerun!;
        Assert.Equal("phase-a/stage-rules@amend-1/e2e", rerun.PlanAnchor);
        Assert.Equal(WorkstreamCategories.QaE2e, rerun.Category);
        Assert.Equal(E2e, rerun.AmendsWorkstreamId);
        Assert.Equal("planning", rerun.Status);
        Assert.Equal("[]", rerun.PrsJson);
        Assert.Equal("ws/WI-rerun/phase-a-stage-rules-amend-1-e2e", rerun.Branch);
        Assert.Equal("Rules — E2E — re-run 1", rerun.Name);
        Assert.Contains("Rules", Deps(rerun));

        db.ChangeTracker.Clear();
        var dependent = await db.Workstreams.AsNoTracking().SingleAsync(w => w.Id == "ws-later");
        Assert.Contains("Rules — E2E", Deps(dependent));
        Assert.Contains("Rules — E2E — re-run 1", Deps(dependent));

        var item = await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == rerun.Id);
        Assert.Contains(E2eRerun.BriefMarker, item.DescriptionMd);
        Assert.Contains("PR #627", item.DescriptionMd);
        Assert.Contains("scenarios red on main", item.DescriptionMd);
        Assert.Contains("## Test Scenarios\n- Detach outside the allow-list rejected", item.DescriptionMd.Replace("\r\n", "\n"));

        // The merged PR of the original does not count for the re-run.
        var prs = await WorkstreamPrLookup.ByWorkstreamAsync(db, new[] { rerun }, default);
        Assert.False(prs.ContainsKey(rerun.Id));
        Assert.Null(await WorkstreamPrLookup.FinishedElsewhereAsync(db, rerun.Id, default));

        // Asking again returns the open re-run.
        var again = await E2eRerun.AddAsync(db, E2e, null, default);
        Assert.False(again.Created);
        Assert.Equal(rerun.Id, again.Rerun!.Id);
    }

    [Fact]
    public async Task Only_A_Finished_Original_E2E_Stage_Is_Rerun()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        await SeedAsync(db);

        Assert.Contains("not an E2E stage", (await E2eRerun.AddAsync(db, Impl, null, default)).Problem);
        Assert.Contains("not found", (await E2eRerun.AddAsync(db, "ws-missing", null, default)).Problem);

        var e2e = await db.Workstreams.SingleAsync(w => w.Id == E2e);
        e2e.Status = "active";
        await db.SaveChangesAsync();
        Assert.Contains("only a finished E2E stage", (await E2eRerun.AddAsync(db, E2e, null, default)).Problem);
    }

    [Fact]
    public async Task A_Passed_Rerun_Closes_Only_The_Original_Stages_Deferred_Items()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        await SeedAsync(db);
        db.WorkItems.AddRange(
            Deferred(DeferredGaps.ItemId(E2e, "Detach assertions await the checker.")),
            Deferred(DeferredGaps.ItemId("ws-other-e2e", "Other stage's gap.")));
        await db.SaveChangesAsync();

        Assert.Equal(1, await DeferredGaps.CloseForVerifiedStageAsync(db, E2e, "ws-rerun", default));
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();
        var open = await DeferredGaps.OpenAsync(db, "WI-rerun", default);
        Assert.Equal(new[] { DeferredGaps.ItemId("ws-other-e2e", "Other stage's gap.") }, open.Select(w => w.Id));
        var closed = await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == DeferredGaps.ItemId(E2e, "Detach assertions await the checker."));
        Assert.Equal("resolved", closed.State);
        Assert.Contains("`ws-rerun` passed", closed.DescriptionMd);
    }

    private static List<string> Deps(WorkstreamRow w) =>
        JsonSerializer.Deserialize<List<string>>(w.DepsJson ?? "[]") ?? new List<string>();

    private static async Task SeedAsync(ProductDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = SpawnId,
            StoryId = "WI-rerun",
            StoryTitle = "rerun",
            Phase = StorySpawnPhases.Implement,
            DecompositionApproved = true,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.Workstreams.AddRange(
            Ws(Impl, "Rules", "planning", "phase-a/stage-rules", "impl", null, "[]"),
            Ws(E2e, "Rules — E2E", "complete", "phase-a/stage-rules/e2e", WorkstreamCategories.QaE2e, """["Rules"]""", """["PR #627"]"""),
            Ws("ws-later", "Later", "planning", "phase-b/stage-later", "impl", """["Rules — E2E"]""", "[]"));
        db.WorkItems.Add(new WorkItemRow
        {
            Id = E2e,
            ParentId = "WI-rerun",
            Type = "task",
            State = "done",
            Title = "Rules — E2E",
            DescriptionMd = "# Rules — E2E\n\n## Test Scenarios\n- Detach outside the allow-list rejected\n- Second importer rejected\n",
            Points = 3,
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.Prs.Add(new PrRow { Id = "PR #627", Col = "merged", Workstream = E2e, WorkItemId = E2e, Branch = $"ws/{E2e}", Title = "[e2e] Rules" });
        await db.SaveChangesAsync();
    }

    private static WorkstreamRow Ws(string id, string name, string status, string anchor, string category, string? deps, string prs) => new()
    {
        Id = id,
        Name = name,
        Branch = $"ws/{id}",
        Base = "main",
        Epic = "WI-rerun",
        Status = status,
        WorktreeJson = "[]",
        AgentsJson = "[]",
        PrsJson = prs,
        CardsJson = "[]",
        Summary = id,
        StorySpawnId = SpawnId,
        PlanAnchor = anchor,
        Category = category,
        DepsJson = deps,
    };

    private static WorkItemRow Deferred(string id) => new()
    {
        Id = id,
        ParentId = "WI-rerun",
        Type = DeferredGaps.ItemType,
        State = "active",
        Title = id,
        DescriptionMd = "deferred",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };
}