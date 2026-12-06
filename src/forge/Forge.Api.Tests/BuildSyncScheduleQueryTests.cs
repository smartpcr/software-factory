// -----------------------------------------------------------------------
// <copyright file="BuildSyncScheduleQueryTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// The build sweep's schedule lookup runs against a real SQLite product
/// database. Built as C# 14 against EF Core 8, its <c>array.Contains</c>
/// filters bound to the ReadOnlySpan overload that EF 8 cannot evaluate, so
/// every sweep threw "GenericArguments[1], 'System.ReadOnlySpan`1[System.String]'
/// ... violates the constraint of type 'TRet'" and no build was ever stored
/// (the builds table was empty in every product on 2026-12-06).
/// </summary>
public sealed class BuildSyncScheduleQueryTests
{
    [Fact]
    public async Task Loads_each_PRs_last_build_sync_and_each_repos_interval()
    {
        var (conn, db) = await NewProductDbAsync();
        await using var _ = conn;
        await using var __ = db;

        db.Repos.Add(new RepoRow { Id = "r1", ProductId = "p", Kind = "github", RemoteUrl = "u1", DisplayName = "r1", CloneRoot = "c1", BuildSyncIntervalSeconds = 120 });
        db.Repos.Add(new RepoRow { Id = "r2", ProductId = "p", Kind = "github", RemoteUrl = "u2", DisplayName = "r2", CloneRoot = "c2" });
        db.Builds.Add(new BuildRow { Provider = "gh", ProviderBuildId = "b1", PrId = "pr1", RepoId = "r1", LastSyncAt = "2026-12-06T10:00:00Z" });
        db.Builds.Add(new BuildRow { Provider = "gh", ProviderBuildId = "b2", PrId = "pr1", RepoId = "r1", LastSyncAt = "2026-12-06T11:00:00Z" });
        db.Builds.Add(new BuildRow { Provider = "gh", ProviderBuildId = "b3", PrId = "other", RepoId = "r1", LastSyncAt = "2026-12-06T12:00:00Z" });
        await db.SaveChangesAsync();

        var candidates = new[]
        {
            new BuildSyncJob.BuildSweepCandidate("pr1", "github", "r1", "main", null),
            new BuildSyncJob.BuildSweepCandidate("pr2", "github", "r2", "main", null),
        };
        var (lastByPr, intervals) = await BuildSyncJob.LoadSweepScheduleAsync(db, candidates, CancellationToken.None);

        Assert.Equal("2026-12-06T11:00:00Z", lastByPr["pr1"]);
        Assert.Single(lastByPr);
        Assert.Equal(120, intervals["r1"]);
        Assert.Null(intervals["r2"]);
    }

    /// <summary>
    /// A parallel sweep that inserted the same build first (two active PRs on
    /// one branch; two products sharing the control DB) is recognised and
    /// skipped; any other constraint failure is not.
    /// </summary>
    [Fact]
    public async Task Recognises_a_duplicate_build_insert_and_nothing_else()
    {
        var (conn, db) = await NewProductDbAsync();
        await using var _ = conn;
        await using var __ = db;

        // Production's unique index comes from Phase31Migration, not the EF model.
        await db.Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX IF NOT EXISTS UX_builds_Provider_ProviderBuildId ON builds (Provider, ProviderBuildId)");
        db.Builds.Add(new BuildRow { Provider = "github", ProviderBuildId = "run-1", PrId = "pr38", RepoId = "r1" });
        await db.SaveChangesAsync();

        var duplicate = new BuildRow { Provider = "github", ProviderBuildId = "run-1", PrId = "pr39", RepoId = "r1" };
        db.Builds.Add(duplicate);
        var unique = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.True(BuildSyncJob.IsUniqueViolation(unique));
        db.Entry(duplicate).State = EntityState.Detached;

        var missingState = new BuildRow { Provider = "github", ProviderBuildId = "run-2", PrId = "pr39", RepoId = "r1", State = null! };
        db.Builds.Add(missingState);
        var notNull = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.False(BuildSyncJob.IsUniqueViolation(notNull));
    }

    private static async Task<(SqliteConnection Conn, ProductDbContext Db)> NewProductDbAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
        foreach (var stmt in db.Database.GenerateCreateScript().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (stmt.Trim().Length > 0)
            {
                await db.Database.ExecuteSqlRawAsync(stmt.Trim());
            }
        }

        return (conn, db);
    }
}