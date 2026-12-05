// -----------------------------------------------------------------------
// <copyright file="TranscriptTimelineTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Persistence;
using Forge.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// The timeline keeps every event except the inside of a run of streamed
/// fragments, so a 15-minute generator turn (4.6 iteration 1: 125 tool calls,
/// 8,309 fragments) is drawn on the trajectory's swimlanes instead of as an
/// empty band.
/// </summary>
public class TranscriptTimelineTests
{
    [Fact]
    public void KeepsEveryNonFragment_AndTheEdgesOfEachFragmentRun()
    {
        var rows = new List<(long, string, string?)>
        {
            (1, "task.started", "XH"),
            (2, "task.reasoning", "XH"),
            (3, "task.reasoning", "XH"),
            (4, "task.reasoning", "XH"),
            (5, "task.token", "XH"),
            (6, "task.token", "XH"),
            (7, "task.token", "XH"),
            (8, "task.toolcall", "XH"),
            (9, "task.toolresult", "XH"),
            (10, "task.reasoning", "XH"),
            (11, "task.finished", "XH"),
            (12, "task.build-gate.passed", null),
        };

        Assert.Equal(new long[] { 1, 2, 4, 5, 7, 8, 9, 10, 11, 12 }, TranscriptTimeline.KeepIds(rows));
    }

    [Fact]
    public void RunsAreTakenPerAgent_SoInterleavedAgentsKeepTheirOwnEdges()
    {
        var rows = new List<(long, string, string?)>
        {
            (1, "task.token", "R1"),
            (2, "task.token", "R2"),
            (3, "task.token", "R1"),
            (4, "task.token", "R2"),
            (5, "task.token", "R1"),
            (6, "task.toolcall", "R1"),
            (7, "task.token", "R2"),
        };

        // R1: 1..5 is one run (keep 1 and 5); R2: 2,4,7 is one run (keep 2 and 7).
        Assert.Equal(new long[] { 1, 2, 5, 6, 7 }, TranscriptTimeline.KeepIds(rows));
    }

    [Fact]
    public void ARunStillOpenAtTheEnd_KeepsItsLastFragment()
    {
        var rows = new List<(long, string, string?)>
        {
            (1, "task.reasoning", "XH"),
            (2, "task.reasoning", "XH"),
            (3, "task.reasoning", "XH"),
        };

        Assert.Equal(new long[] { 1, 3 }, TranscriptTimeline.KeepIds(rows));
    }

    [Fact]
    public void ThinsTheStoryCrewFragmentKindsToo()
    {
        var rows = new List<(long, string, string?)>
        {
            (1, "story.agent-reasoning", "R1"),
            (2, "story.agent-reasoning", "R1"),
            (3, "story.agent-reasoning", "R1"),
            (4, "story.agent-token", "R1"),
            (5, "story.agent-token", "R1"),
            (6, "story.agent-token", "R1"),
            (7, "story.agent-toolcall", "R1"),
        };

        Assert.Equal(new long[] { 1, 3, 4, 6, 7 }, TranscriptTimeline.KeepIds(rows));
    }

    [Fact]
    public async Task LoadAsync_ReadsTheKeptRowsInOrder_AcrossIdChunks_AndAfterAnId()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
        foreach (var stmt in db.Database.GenerateCreateScript().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (stmt.Trim().Length > 0)
            {
                await db.Database.ExecuteSqlRawAsync(stmt.Trim());
            }
        }

        // 700 tool calls, each followed by three reasoning fragments: 700 calls
        // plus 1,400 run edges are kept, more than one id chunk of 500.
        var id = 0L;
        var at = DateTimeOffset.Parse("2026-12-05T08:35:00Z");
        for (var i = 0; i < 700; i++)
        {
            db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow { Id = ++id, WorkItemId = "ws", Kind = "task.toolcall", AgentId = "XH", At = at });
            for (var f = 0; f < 3; f++)
            {
                db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow { Id = ++id, WorkItemId = "ws", Kind = "task.reasoning", AgentId = "XH", At = at });
            }
        }

        db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow { Id = ++id, WorkItemId = "other", Kind = "task.toolcall", AgentId = "XH", At = at });
        await db.SaveChangesAsync();

        var (rows, total) = await TranscriptTimeline.LoadAsync(db, "ws", 0, CancellationToken.None);

        Assert.Equal(2800, total);
        Assert.Equal(2100, rows.Count);
        Assert.Equal(rows.Select(r => r.Id).Order(), rows.Select(r => r.Id));
        Assert.All(rows, r => Assert.Equal("ws", r.WorkItemId));
        Assert.Equal(700, rows.Count(r => r.Kind == "task.toolcall"));

        var (after, afterTotal) = await TranscriptTimeline.LoadAsync(db, "ws", 2796, CancellationToken.None);
        Assert.Equal(4, afterTotal);
        Assert.Equal(new long[] { 2797, 2798, 2800 }, after.Select(r => r.Id));
    }
}