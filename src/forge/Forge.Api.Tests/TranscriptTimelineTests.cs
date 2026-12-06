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

    // ── the step list: fragment runs merged ──────────────────────────────

    [Fact]
    public void MergeFragmentRuns_PutsARunsTextOnItsFirstFragment_AndKeepsItsLast()
    {
        var rows = new List<TaskTranscriptEventRow>
        {
            Row(1, "task.started", "DC"),
            Row(2, "task.reasoning", "DC", "I'm "),
            Row(3, "task.reasoning", "DC", "checking "),
            Row(4, "task.reasoning", "DC", "the fields"),
            Row(5, "task.reasoning", "DC", "."),
            Row(6, "task.toolcall", "DC"),
            Row(7, "task.reasoning", "DC", "Alone."),
        };

        var merged = TranscriptTimeline.MergeFragmentRuns(rows);

        Assert.Equal(new long[] { 1, 2, 5, 6, 7 }, merged.Select(r => r.Id));
        Assert.Equal("I'm checking the fields", Text(merged[1]));
        Assert.Equal(".", Text(merged[2]));
        Assert.Equal("Alone.", Text(merged[4]));

        // The first fragment's other fields and time are kept.
        Assert.Equal(rows[1].At, merged[1].At);
        Assert.Contains("\"invocationId\":\"inv\"", merged[1].PayloadJson);
    }

    [Fact]
    public void MergeFragmentRuns_TakesRunsPerAgent()
    {
        var rows = new List<TaskTranscriptEventRow>
        {
            Row(1, "task.token", "R1", "a"),
            Row(2, "task.token", "R2", "x"),
            Row(3, "task.token", "R1", "b"),
            Row(4, "task.token", "R2", "y"),
            Row(5, "task.token", "R1", "c"),
            Row(6, "task.token", "R2", "z"),
        };

        var merged = TranscriptTimeline.MergeFragmentRuns(rows);

        Assert.Equal(new long[] { 1, 2, 5, 6 }, merged.Select(r => r.Id));
        Assert.Equal("ab", Text(merged[0]));
        Assert.Equal("xy", Text(merged[1]));
    }

    [Fact]
    public void MergeFragmentRuns_LeavesTheClosingWholeReplyOnItsOwn_SoTheReplyIsNotDoubled()
    {
        // The runner's closing reply event repeats the whole reply; the step
        // list replaces the fragments with it. Merging it in would double the
        // text, and the next reply would be glued onto it.
        var rows = new List<TaskTranscriptEventRow>
        {
            Row(1, "task.token", "DC", "Writ"),
            Row(2, "task.token", "DC", "ing the "),
            Row(3, "task.token", "DC", "file."),
            Row(4, "task.token", "DC", "Writing the file."),
            Row(5, "task.token", "DC", "Next"),
            Row(6, "task.token", "DC", " one."),
        };

        var merged = TranscriptTimeline.MergeFragmentRuns(rows);

        Assert.Equal(new long[] { 1, 3, 4, 5, 6 }, merged.Select(r => r.Id));
        Assert.Equal("Writing the ", Text(merged[0]));
        Assert.Equal("file.", Text(merged[1]));
        Assert.Equal("Writing the file.", Text(merged[2]));
        Assert.Equal("Next", Text(merged[3]));
    }

    [Fact]
    public async Task LoadNewestMerged_ReachesTheToolCallsBehindTheFragments_AndPagesBackWithoutGapsOrRepeats()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        await using var db = await NewDbAsync(conn);

        // The 9.2-e2e shape: 70 tool calls, each after an answer streamed as 30
        // reasoning fragments; 2,170 rows. A page of the newest 500 raw rows
        // reached only 16 of the tool calls.
        var id = 0L;
        var at = DateTimeOffset.Parse("2026-12-05T23:14:33Z");
        db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow { Id = ++id, WorkItemId = "ws", Kind = "task.prompt", AgentId = "DC", At = at });
        for (var i = 0; i < 70; i++)
        {
            for (var f = 0; f < 30; f++)
            {
                db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow { Id = ++id, WorkItemId = "ws", Kind = "task.reasoning", AgentId = "DC", PayloadJson = $"{{\"text\":\"{i}.{f} \"}}", At = at });
            }

            db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow { Id = ++id, WorkItemId = "ws", Kind = "task.toolcall", AgentId = "DC", At = at });
        }

        await db.SaveChangesAsync();

        var (page, windowStart) = await TranscriptTimeline.LoadNewestMergedAsync(db, "ws", beforeId: null, size: 100, CancellationToken.None);

        Assert.True(page.Count(r => r.Kind == "task.toolcall") >= 33, $"tool calls on the first page: {page.Count(r => r.Kind == "task.toolcall")}");
        Assert.Equal(page.Min(r => r.Id), windowStart);
        Assert.Equal(page.Select(r => r.Id).Order(), page.Select(r => r.Id));

        // Paging back from the window's start reaches the first event, with
        // every row read once and every answer's text whole.
        var all = new List<TaskTranscriptEventRow>(page);
        var before = windowStart;
        for (var guard = 0; guard < 10 && before is long b && b > 1; guard++)
        {
            (page, before) = await TranscriptTimeline.LoadNewestMergedAsync(db, "ws", b, 100, CancellationToken.None);
            all.AddRange(page);
        }

        Assert.Equal(1, before);
        Assert.Equal(all.Count, all.Select(r => r.Id).Distinct().Count());
        Assert.Equal(70, all.Count(r => r.Kind == "task.toolcall"));
        var text = string.Concat(all.OrderBy(r => r.Id).Where(r => r.Kind == "task.reasoning").Select(Text));
        Assert.Equal(string.Concat(Enumerable.Range(0, 70).SelectMany(i => Enumerable.Range(0, 30).Select(f => $"{i}.{f} "))), text);
    }

    private static TaskTranscriptEventRow Row(long id, string kind, string agent, string? text = null) => new()
    {
        Id = id,
        WorkItemId = "ws",
        Kind = kind,
        AgentId = agent,
        PayloadJson = text is null ? "{\"invocationId\":\"inv\"}" : $"{{\"invocationId\":\"inv\",\"text\":{System.Text.Json.JsonSerializer.Serialize(text)}}}",
        At = DateTimeOffset.Parse("2026-12-05T23:14:33Z").AddSeconds(id),
    };

    private static string Text(TaskTranscriptEventRow row)
        => System.Text.Json.JsonDocument.Parse(row.PayloadJson).RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;

    private static async Task<ProductDbContext> NewDbAsync(SqliteConnection conn)
    {
        var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
        foreach (var stmt in db.Database.GenerateCreateScript().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (stmt.Trim().Length > 0)
            {
                await db.Database.ExecuteSqlRawAsync(stmt.Trim());
            }
        }

        return db;
    }
}