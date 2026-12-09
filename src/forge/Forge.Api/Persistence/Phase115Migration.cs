// -----------------------------------------------------------------------
// <copyright file="Phase115Migration.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Persistence;

using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 115 — <c>story_spawns.MaxParallelImplRuns</c>: the per-story cap on
/// implementation stages running at once (null = the default).
///
/// <para>Product-only, fans out per <c>{slug}.db</c>. Runs at the head of
/// <see cref="PhaseMigrationRunner.ExecutionOrder"/>: the column is in the
/// <see cref="StorySpawnRow"/> EF model, and Phases 38 and 40 materialize that
/// entity. An additive nullable column; idempotent (<c>pragma_table_info</c>-guarded)
/// and a no-op when the table is missing (a fresh DB gets it from the model).</para>
/// </summary>
public static class Phase115Migration
{
    public static async Task ApplyAsync(ControlDbContext control, ProductDbContext db, CancellationToken ct = default)
    {
        _ = control;
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await using (var table = conn.CreateCommand())
        {
            table.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'story_spawns'";
            if (await table.ExecuteScalarAsync(ct) is null)
            {
                return;
            }
        }

        await using (var probe = conn.CreateCommand())
        {
            probe.CommandText = "SELECT 1 FROM pragma_table_info('story_spawns') WHERE name = 'MaxParallelImplRuns'";
            if (await probe.ExecuteScalarAsync(ct) is not null)
            {
                return;
            }
        }

        await using var alter = conn.CreateCommand();
        alter.CommandText = "ALTER TABLE story_spawns ADD COLUMN MaxParallelImplRuns INTEGER NULL";
        await alter.ExecuteNonQueryAsync(ct);
    }
}
