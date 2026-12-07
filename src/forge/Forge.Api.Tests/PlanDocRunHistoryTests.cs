// -----------------------------------------------------------------------
// <copyright file="PlanDocRunHistoryTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// A plan doc interrupted before its first verdict still has run history, so
/// the next drive resumes it instead of resetting it as a new spawn
/// (<see cref="PlanDocRunHistory"/>; harness:DSH-M5 tech-spec.md, 2026-12-07).
/// </summary>
public class PlanDocRunHistoryTests
{
    private const string Spawn = "spawn-history";
    private const string TechSpec = "plan-doc:" + Spawn + ":tech-spec.md";
    private const string Architecture = "plan-doc:" + Spawn + ":architecture.md";

    [Fact]
    public async Task Run_History_Counts_Only_Run_Starts_Since_The_Spawn_Was_Created()
    {
        using var f = new ForgeWebApplicationFactory();
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var spawnCreated = DateTimeOffset.UtcNow.AddHours(-1);

        // A fresh doc: nothing recorded.
        Assert.False(await PlanDocRunHistory.HasRunSinceAsync(db, TechSpec, spawnCreated, CancellationToken.None));

        // History a deleted earlier spawn left behind does not count, and
        // neither does a stream event that is not a run start.
        Add(db, TechSpec, "task.started", spawnCreated.AddHours(-2));
        Add(db, TechSpec, "task.token", spawnCreated.AddMinutes(5));
        Add(db, Architecture, "story.agent-started", spawnCreated.AddMinutes(5));
        await db.SaveChangesAsync();
        Assert.False(await PlanDocRunHistory.HasRunSinceAsync(db, TechSpec, spawnCreated, CancellationToken.None));

        // The doc's own run start in this spawn (the run a restart interrupted).
        Add(db, TechSpec, "task.iteration.started", spawnCreated.AddMinutes(10));
        await db.SaveChangesAsync();
        Assert.True(await PlanDocRunHistory.HasRunSinceAsync(db, TechSpec, spawnCreated, CancellationToken.None));

        // The spawn-wide prefix sees any doc's run.
        Assert.True(await PlanDocRunHistory.HasRunSinceAsync(db, $"plan-doc:{Spawn}:", spawnCreated, CancellationToken.None));
        Assert.False(await PlanDocRunHistory.HasRunSinceAsync(db, "plan-doc:spawn-other:", spawnCreated, CancellationToken.None));
    }

    private static void Add(ProductDbContext db, string workItemId, string kind, DateTimeOffset at) =>
        db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow
        {
            WorkItemId = workItemId,
            Kind = kind,
            PayloadJson = "{}",
            At = at,
        });
}