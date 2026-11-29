// -----------------------------------------------------------------------
// <copyright file="Phase110Migration.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Persistence;

using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 110 — <c>agent_usage.Provider</c>: the agent backend (<c>copilot</c>,
/// <c>claude</c>, ...) that ran each invocation, so the cost view can break
/// spend down by provider as well as by model.
///
/// <para>Existing rows get an empty string. They are not backfilled: the
/// provider that ran them was never recorded, and guessing from today's crew
/// configuration would be indistinguishable from real data. The cost view
/// shows them as "not recorded".</para>
///
/// <para>Control-only. Idempotent: skips when the table is missing (a fresh
/// DB gets the column from the EF model) or the column already exists.</para>
/// </summary>
public static class Phase110Migration
{
    public static async Task ApplyAsync(ControlDbContext control, ProductDbContext db, CancellationToken ct = default)
    {
        _ = db;
        var conn = (SqliteConnection)control.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await using (var table = conn.CreateCommand())
        {
            table.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'agent_usage'";
            if (await table.ExecuteScalarAsync(ct) is null)
            {
                return;
            }
        }

        await using (var probe = conn.CreateCommand())
        {
            probe.CommandText = "SELECT 1 FROM pragma_table_info('agent_usage') WHERE name = 'Provider'";
            if (await probe.ExecuteScalarAsync(ct) is not null)
            {
                return;
            }
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "ALTER TABLE agent_usage ADD COLUMN Provider TEXT NOT NULL DEFAULT ''";
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
