// -----------------------------------------------------------------------
// <copyright file="Phase111Migration.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Persistence;

using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 111 — single rules picked for, or kept out of, a whole story:
/// <c>rule_story_choices</c> (<see cref="RuleStoryChoiceRow"/>).
///
/// <para>Product-only, so <see cref="PhaseMigrationRunner"/> applies it to
/// every per-product <c>{slug}.db</c>. One new table; no migration queries it,
/// so it has no ordering dependency. Idempotent: <c>CREATE ... IF NOT
/// EXISTS</c>, with the index name matching <see cref="DbModelProduct.Configure"/>.</para>
/// </summary>
public static class Phase111Migration
{
    private static readonly string[] Statements =
    {
        """
        CREATE TABLE IF NOT EXISTS rule_story_choices (
            Id        TEXT NOT NULL PRIMARY KEY,
            ProductId TEXT NOT NULL,
            RuleId    TEXT NOT NULL,
            SpawnId   TEXT NOT NULL,
            "On"      INTEGER NOT NULL,
            CreatedAt TEXT NOT NULL,
            CreatedBy TEXT NULL
        )
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_rule_story_choices_rule_spawn ON rule_story_choices (RuleId, SpawnId)",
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
    }
}