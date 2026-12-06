// -----------------------------------------------------------------------
// <copyright file="Phase113Migration.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Persistence;

using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 113 — <c>crews.GeneratorEffort</c> and <c>crews.EvaluatorEffort</c>:
/// the reasoning effort each half of a crew's pair runs with. Null keeps the
/// model's own default.
///
/// <para>Control-only. Runs at the head of
/// <see cref="PhaseMigrationRunner.ExecutionOrder"/>: the columns are in the
/// <see cref="CrewRow"/> EF model, and Phase 22 loads crews through EF, so the
/// columns must exist before it runs. Idempotent: skips when the table is
/// missing (a fresh DB gets the columns from the EF model) or a column
/// already exists.</para>
/// </summary>
public static class Phase113Migration
{
    private static readonly string[] Columns = { "GeneratorEffort", "EvaluatorEffort" };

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
            table.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'crews'";
            if (await table.ExecuteScalarAsync(ct) is null)
            {
                return;
            }
        }

        foreach (var column in Columns)
        {
            await using (var probe = conn.CreateCommand())
            {
                probe.CommandText = "SELECT 1 FROM pragma_table_info('crews') WHERE name = @name";
                probe.Parameters.AddWithValue("@name", column);
                if (await probe.ExecuteScalarAsync(ct) is not null)
                {
                    continue;
                }
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"ALTER TABLE crews ADD COLUMN {column} TEXT NULL";
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}