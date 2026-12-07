// -----------------------------------------------------------------------
// <copyright file="DeferredGapsTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// A passing verdict's <c>Deferred (outside this stage):</c> bullets become
/// open work items under the story, and the story does not close while one is
/// open (<see cref="DeferredGaps"/>).
/// </summary>
public class DeferredGapsTests
{
    private const string Notes7_3 = "All four acceptance scenarios have Gherkin coverage.\n"
        + "Still needs improvement:\n- No remaining stage-local defect identified.\n"
        + "Deferred (outside this stage):\n"
        + "- Windows network-denied execution awaits the required local sandbox implementation.\n"
        + "- Tool timeout/partial-result handling, process cleanup and unknown-tool nested logging\n"
        + "  await product fixes identified by the authored tests.\n"
        + "\n"
        + "- STORAGE-3 spill recovery and JOBS-1 background execution await missing product behavior.\n"
        + "Why this score: the fixture defect is corrected.\n"
        + "- not a deferral";

    [Fact]
    public void Parse_Reads_The_Deferred_Bullets_And_Stops_At_The_Next_Section()
    {
        var items = DeferredGaps.Parse(Notes7_3);

        Assert.Equal(
            new[]
            {
                "Windows network-denied execution awaits the required local sandbox implementation.",
                "Tool timeout/partial-result handling, process cleanup and unknown-tool nested logging await product fixes identified by the authored tests.",
                "STORAGE-3 spill recovery and JOBS-1 background execution await missing product behavior.",
            },
            items);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Still needs improvement:\n- fix X\nWhy this score: fine")]
    [InlineData("Deferred (outside this stage): none\nWhy this score: fine\n- not a deferral")]
    public void Parse_Finds_Nothing_Without_A_Deferred_List(string? notes)
    {
        Assert.Empty(DeferredGaps.Parse(notes));
    }

    [Fact]
    public void Parse_Accepts_A_Bullet_On_The_Heading_Line_And_Checkboxes()
    {
        var items = DeferredGaps.Parse("Deferred (outside this stage): - A waits on DH-S-22.\n- [ ] B waits on the lab.\nOpen question: why?");
        Assert.Equal(new[] { "A waits on DH-S-22.", "B waits on the lab." }, items);
    }

    [Fact]
    public void ItemId_Is_Stable_Across_Case_And_Punctuation()
    {
        Assert.Equal(
            DeferredGaps.ItemId("ws-a", "JOBS-1 background execution awaits product."),
            DeferredGaps.ItemId("ws-a", "jobs 1  background execution, awaits product"));
        Assert.NotEqual(DeferredGaps.ItemId("ws-a", "X"), DeferredGaps.ItemId("ws-b", "X"));
    }

    [Fact]
    public async Task Record_Opens_One_Item_Per_Deferral_Once_And_Story_Stays_Open_Until_They_Close()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        const string Story = "harness:DSH-gaps";
        const string Ws = "ws-gaps-stage-e2e";

        var story = new WorkItemRow { Id = Story, RepoId = "r", Provider = "local", Type = "feature", State = "active", Title = "story" };
        db.WorkItems.Add(story);
        db.WorkItems.Add(new WorkItemRow { Id = Ws, ParentId = Story, FeatureRef = Story, RepoId = "r", Provider = "local", Type = "task", State = "active", Title = "stage" });
        db.WorkItems.Add(new WorkItemRow { Id = "plain-task", RepoId = "r", Provider = "local", Type = "task", State = "active", Title = "not a stage" });
        db.Workstreams.Add(new WorkstreamRow { Id = Ws, RepoId = "r", Name = "Stage -- E2E", Status = "active" });
        await db.SaveChangesAsync();

        Assert.Equal(3, await DeferredGaps.RecordAsync(db, Ws, 15, 92, Notes7_3, CancellationToken.None));
        Assert.Equal(0, await DeferredGaps.RecordAsync(db, Ws, 16, 93, Notes7_3, CancellationToken.None));
        Assert.Equal(0, await DeferredGaps.RecordAsync(db, "plain-task", 1, 95, Notes7_3, CancellationToken.None));

        var open = await DeferredGaps.OpenAsync(db, Story, CancellationToken.None);
        Assert.Equal(3, open.Count);
        Assert.All(open, g =>
        {
            Assert.Equal(DeferredGaps.ItemType, g.Type);
            Assert.Null(g.AssignedToJson);
            Assert.Contains("iteration 15 with score 92", g.DescriptionMd);
        });

        var orchestrator = f.Services.GetRequiredService<StorySpawnOrchestrator>();
        var spawn = new StorySpawnRow { Id = "spawn-gaps", StoryId = Story, RepoId = "r" };
        Assert.False(await DriveDoneAsync(orchestrator, control, db, spawn, story));
        Assert.Equal("active", (await db.WorkItems.AsNoTracking().FirstAsync(w => w.Id == Story)).State);

        foreach (var g in await db.WorkItems.Where(w => w.Type == DeferredGaps.ItemType).ToListAsync())
        {
            g.State = "closed";
        }

        await db.SaveChangesAsync();
        Assert.Empty(await DeferredGaps.OpenAsync(db, Story, CancellationToken.None));
        Assert.True(await DriveDoneAsync(orchestrator, control, db, spawn, story));
        Assert.Equal("closed", (await db.WorkItems.AsNoTracking().FirstAsync(w => w.Id == Story)).State);
    }

    private static async Task<bool> DriveDoneAsync(
        StorySpawnOrchestrator orchestrator, ControlDbContext control, ProductDbContext db, StorySpawnRow spawn, WorkItemRow story)
    {
        var method = typeof(StorySpawnOrchestrator).GetMethod("DriveDoneAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<bool>)method.Invoke(orchestrator, new object?[] { control, db, null, spawn, story, null, CancellationToken.None })!;
        return await task;
    }
}