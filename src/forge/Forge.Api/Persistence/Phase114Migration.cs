// -----------------------------------------------------------------------
// <copyright file="Phase114Migration.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Persistence;

using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 114 — <c>workstreams.CancelReason</c>, <c>workstreams.AmendsWorkstreamId</c>
/// and <c>workstreams.PlanScopeHash</c>, for operator-reviewed plan revisions
/// (<see cref="Services.Stories.PlanRevisionService"/>): why a workstream was
/// cancelled, which finished workstream an amend workstream amends, and the stage
/// scope a workstream last took on.
///
/// <para>Product-only, fans out per <c>{slug}.db</c>. Runs at the head of
/// <see cref="PhaseMigrationRunner.ExecutionOrder"/>: the columns are in the
/// <see cref="WorkstreamRow"/> EF model, and Phase 38 materializes that entity.
/// Additive nullable columns; idempotent (<c>pragma_table_info</c>-guarded) and a
/// no-op when the table is missing (a fresh DB gets the columns from the model).</para>
/// </summary>
public static class Phase114Migration
{
    private static readonly string[] Columns = { "CancelReason", "AmendsWorkstreamId", "PlanScopeHash" };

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
            table.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'workstreams'";
            if (await table.ExecuteScalarAsync(ct) is null)
            {
                return;
            }
        }

        foreach (var column in Columns)
        {
            await using (var probe = conn.CreateCommand())
            {
                probe.CommandText = "SELECT 1 FROM pragma_table_info('workstreams') WHERE name = @name";
                probe.Parameters.AddWithValue("@name", column);
                if (await probe.ExecuteScalarAsync(ct) is not null)
                {
                    continue;
                }
            }

            await using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE workstreams ADD COLUMN {column} TEXT NULL";
            await alter.ExecuteNonQueryAsync(ct);
        }
    }
}
