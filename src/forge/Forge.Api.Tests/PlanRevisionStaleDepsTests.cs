// -----------------------------------------------------------------------
// <copyright file="PlanRevisionStaleDepsTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// After a plan revision merges, the plan reconciler rewrites the story's
/// dependencies through its own context, while the scheduler's context still
/// holds the rows <see cref="PlanGaps.FinishAsync"/> loaded. Regression for
/// harness:IMPLEMENT-E2E-USING stage 1.7 (2026-12-08 22:07:38): the revision
/// made it wait for the new "H0 Gate Recovery — E2E" stage, but the same tick
/// read its old DepsJson and started it 15 s before the edge was written.
/// </summary>
public sealed class PlanRevisionStaleDepsTests
{
    private const string NewDeps = "[\"Closing PR Finalization Tooling — E2E\",\"H0 Gate Recovery — E2E\"]";

    [Fact]
    public async Task A_tracked_workstream_keeps_its_old_deps_until_reloaded()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        try
        {
            await using var scheduler = NewContext(conn);
            foreach (var stmt in scheduler.Database.GenerateCreateScript().Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (stmt.Trim().Length > 0)
                {
                    await scheduler.Database.ExecuteSqlRawAsync(stmt.Trim());
                }
            }

            scheduler.Workstreams.Add(new WorkstreamRow
            {
                Id = "ws-1-7", Name = "Process Rules and H0 Closure", Branch = "ws/1-7", Epic = "E",
                Status = "stalled", StorySpawnId = "spawn-x",
                DepsJson = "[\"Closing PR Finalization Tooling — E2E\"]",
            });
            await scheduler.SaveChangesAsync();

            // FinishAsync's load: the scheduler's context now tracks the row.
            var row = await scheduler.Workstreams.SingleAsync(w => w.Id == "ws-1-7");
            row.Status = "active";
            await scheduler.SaveChangesAsync();

            // The reconciler, in its own context, writes the revised plan's deps.
            await using (var reconciler = NewContext(conn))
            {
                var fresh = await reconciler.Workstreams.SingleAsync(w => w.Id == "ws-1-7");
                fresh.DepsJson = NewDeps;
                await reconciler.SaveChangesAsync();
            }

            var stale = await scheduler.Workstreams.Where(w => w.StorySpawnId == "spawn-x").ToListAsync();
            Assert.DoesNotContain("H0 Gate Recovery", stale.Single().DepsJson);

            await StorySpawnOrchestrator.ReloadTrackedWorkstreamsAsync(scheduler, CancellationToken.None);

            var reread = await scheduler.Workstreams.Where(w => w.StorySpawnId == "spawn-x").ToListAsync();
            Assert.Equal(NewDeps, reread.Single().DepsJson);
            Assert.Equal("active", reread.Single().Status);
        }
        finally
        {
            await conn.DisposeAsync();
        }
    }

    private static ProductDbContext NewContext(SqliteConnection conn) =>
        new(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
}