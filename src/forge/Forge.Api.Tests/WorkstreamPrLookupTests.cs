// -----------------------------------------------------------------------
// <copyright file="WorkstreamPrLookupTests.cs" company="Microsoft Corp.">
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
/// <see cref="WorkstreamPrLookup"/> finds the PR the crew queue worker opened
/// (a PR row with the work item id and branch, no workstream column) and tells
/// a loop when its work already shipped. On harness:DSH-M4 stage 7.4-e2e
/// (2026-12-04) the orchestrator read only PrsJson, missed PR #505, demoted the
/// 96 pass and ran three iterations after the merge.
/// </summary>
public sealed class WorkstreamPrLookupTests
{
    private const string WsId = "ws-harness-dsh-m4-stage-7.4-e2e";
    private const string Branch = "ws/harness-DSH-M4/stage-7.4-e2e";

    private static async Task<(SqliteConnection Conn, ProductDbContext Db)> OpenAsync()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
        foreach (var stmt in db.Database.GenerateCreateScript().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = stmt.Trim();
            if (trimmed.Length > 0)
            {
                await db.Database.ExecuteSqlRawAsync(trimmed);
            }
        }

        return (conn, db);
    }

    private static WorkstreamRow Workstream(string status = "active") => new()
    {
        Id = WsId, Name = "Stage 7.4 e2e", Branch = Branch, Base = "main", Epic = "DSH-M4", Status = status,
    };

    private static PrRow Pr(string id, string col, bool isActive, string? workItemId = null, string workstream = "", string branch = Branch) => new()
    {
        Id = id, Col = col, IsActive = isActive, WorkItemId = workItemId, Workstream = workstream, Branch = branch,
        Base = "main", Title = id,
    };

    [Fact]
    public async Task ByWorkstream_FindsTheQueueWorkersPr_ByWorkItemIdAndBranch()
    {
        var (conn, db) = await OpenAsync();
        using (conn)
        {
            var ws = Workstream();
            db.Workstreams.Add(ws);
            db.Prs.Add(Pr("PR smartpcr/agent-plugin#505", "implementation", isActive: true, workItemId: WsId));
            await db.SaveChangesAsync();

            var byWs = await WorkstreamPrLookup.ByWorkstreamAsync(db, new[] { ws }, default);

            Assert.Equal(new[] { "PR smartpcr/agent-plugin#505" }, byWs[WsId]);
        }
    }

    [Fact]
    public async Task ByWorkstream_MatchesOnBranchAlone_AfterTheSyncClearedTheOtherColumns()
    {
        var (conn, db) = await OpenAsync();
        using (conn)
        {
            var ws = Workstream();
            db.Workstreams.Add(ws);
            db.Prs.Add(Pr("PR smartpcr/agent-plugin#505", "merged", isActive: false));
            db.Prs.Add(Pr("PR smartpcr/agent-plugin#9", "implementation", isActive: true, branch: "ws/other"));
            await db.SaveChangesAsync();

            var byWs = await WorkstreamPrLookup.ByWorkstreamAsync(db, new[] { ws }, default);

            Assert.Equal(new[] { "PR smartpcr/agent-plugin#505" }, byWs[WsId]);
        }
    }

    [Fact]
    public async Task ByWorkstream_IgnoresAPrAnOperatorRestartAbandoned()
    {
        var (conn, db) = await OpenAsync();
        using (conn)
        {
            var ws = Workstream();
            db.Workstreams.Add(ws);
            db.Prs.Add(Pr("PR smartpcr/agent-plugin#480", "abandoned", isActive: false, workItemId: WsId, workstream: WsId));
            db.Prs.Add(Pr("PR smartpcr/agent-plugin#481", "implementation", isActive: false, workItemId: WsId));
            await db.SaveChangesAsync();

            var byWs = await WorkstreamPrLookup.ByWorkstreamAsync(db, new[] { ws }, default);

            Assert.False(byWs.ContainsKey(WsId));
        }
    }

    [Fact]
    public async Task FinishedElsewhere_WhenThePrFromTheBranchMerged()
    {
        var (conn, db) = await OpenAsync();
        using (conn)
        {
            db.Workstreams.Add(Workstream());
            db.Prs.Add(Pr("PR smartpcr/agent-plugin#505", "merged", isActive: true, workItemId: WsId));
            await db.SaveChangesAsync();

            var reason = await WorkstreamPrLookup.FinishedElsewhereAsync(db, WsId, default);

            Assert.Equal($"PR smartpcr/agent-plugin#505 from {Branch} has merged", reason);
        }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("cancelled")]
    public async Task FinishedElsewhere_WhenTheWorkstreamIsClosed(string status)
    {
        var (conn, db) = await OpenAsync();
        using (conn)
        {
            db.Workstreams.Add(Workstream(status));
            await db.SaveChangesAsync();

            var reason = await WorkstreamPrLookup.FinishedElsewhereAsync(db, WsId, default);

            Assert.Equal($"workstream {WsId} is {status}", reason);
        }
    }

    [Fact]
    public async Task NotFinished_WhileThePrIsOnlyOpen_OrTheItemIsNoWorkstream()
    {
        var (conn, db) = await OpenAsync();
        using (conn)
        {
            db.Workstreams.Add(Workstream("review"));
            db.Prs.Add(Pr("PR smartpcr/agent-plugin#505", "implementation", isActive: true, workItemId: WsId));
            await db.SaveChangesAsync();

            Assert.Null(await WorkstreamPrLookup.FinishedElsewhereAsync(db, WsId, default));
            Assert.Null(await WorkstreamPrLookup.FinishedElsewhereAsync(db, "plan-doc:spawn-x:architecture.md", default));
        }
    }
}