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
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
        foreach (var stmt in db.Database.GenerateCreateScript().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (stmt.Trim().Length > 0)
            {
                await db.Database.ExecuteSqlRawAsync(stmt.Trim());
            }
        }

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
}