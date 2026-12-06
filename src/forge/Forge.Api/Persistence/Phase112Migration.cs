// -----------------------------------------------------------------------
// <copyright file="Phase112Migration.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Persistence;

using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 112 — the agent provider, model and reasoning effort an operator
/// chose for a workstream's generator or evaluator:
/// <c>workstream_agent_overrides</c> (<see cref="WorkstreamAgentOverrideRow"/>).
///
/// <para>Product-only, so <see cref="PhaseMigrationRunner"/> applies it to
/// every per-product <c>{slug}.db</c>. One new table; no migration queries it,
/// so it has no ordering dependency. Idempotent: <c>CREATE ... IF NOT
/// EXISTS</c>, with the index name matching <see cref="DbModelProduct.Configure"/>.</para>
/// </summary>
public static class Phase112Migration
{
    private static readonly string[] Statements =
    {
        """
        CREATE TABLE IF NOT EXISTS workstream_agent_overrides (
            Id                 TEXT NOT NULL PRIMARY KEY,
            WorkstreamId       TEXT NOT NULL,
            Role               TEXT NOT NULL,
            Backend            TEXT NULL,
            Model              TEXT NULL,
            ReasoningEffort    TEXT NULL,
            DefaultBackend     TEXT NULL,
            DefaultModel       TEXT NULL,
            DefaultInvokeMode  TEXT NULL,
            DefaultAgentId     TEXT NULL,
            DefaultReasoningEffort TEXT NULL,
            DefaultsRecordedAt TEXT NULL,
            UpdatedAt          TEXT NULL,
            UpdatedBy          TEXT NULL
        )
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_workstream_agent_overrides_ws_role ON workstream_agent_overrides (WorkstreamId, Role)",
    };

    public static async Task ApplyAsync(ControlDbContext control, ProductDbContext db, CancellationToken ct = default)
    {
        _ = control;
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

        foreach (var sql in Statements)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // DefaultReasoningEffort arrived with the crew-level effort (Phase 113),
        // after this table was first created; add it to tables made before then.
        await using (var probe = conn.CreateCommand())
        {
            probe.CommandText = "SELECT 1 FROM pragma_table_info('workstream_agent_overrides') WHERE name = 'DefaultReasoningEffort'";
            if (await probe.ExecuteScalarAsync(ct) is not null) return;
        }

        await using var alter = conn.CreateCommand();
        alter.CommandText = "ALTER TABLE workstream_agent_overrides ADD COLUMN DefaultReasoningEffort TEXT NULL";
        await alter.ExecuteNonQueryAsync(ct);
    }
}