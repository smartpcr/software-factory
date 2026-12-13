// -----------------------------------------------------------------------
// <copyright file="GateChainHistoryTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Realtime;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// <see cref="GateChainHistory"/>: a stage whose recent gate chains each took a
/// few seconds runs its gates beside another stage's lanes instead of waiting for
/// them (hci:HUB-E2E 8.6a1, 2026-12-11: 1 to 20 second cargo chains waited 87 and
/// 130 minutes for the harness DSH-M5 lanes).
/// </summary>
public sealed class GateChainHistoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task LongestRecentAsync_Takes_The_Longest_Of_The_Last_Three_Chains()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrate */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string wi = "ws-chain-longest";

        Assert.Null(await GateChainHistory.LongestRecentAsync(db, wi, default));

        // An old slow chain, then three fast ones: only the last three count.
        AddTimed(db, wi, 600, T0);
        AddTimed(db, wi, 2.1, T0.AddMinutes(10));
        AddTimed(db, wi, 19.4, T0.AddMinutes(20));
        AddTimed(db, wi, 1.7, T0.AddMinutes(30));

        // Another stage's chain and another kind are not this stage's history.
        AddTimed(db, "ws-other", 900, T0.AddMinutes(40));
        db.TaskTranscriptEvents.Add(Row(wi, "task.test-gate.passed", """{"durationSec":800}""", T0.AddMinutes(41)));
        await db.SaveChangesAsync();

        var recent = await GateChainHistory.LongestRecentAsync(db, wi, default);
        Assert.Equal((TimeSpan.FromSeconds(19.4), 3), recent);
        Assert.True(GateChainHistory.IsLight(recent?.Longest, TimeSpan.FromSeconds(60)));

        // A slow chain among the last three makes the stage heavy again.
        AddTimed(db, wi, 75, T0.AddMinutes(50));
        await db.SaveChangesAsync();
        recent = await GateChainHistory.LongestRecentAsync(db, wi, default);
        Assert.Equal(TimeSpan.FromSeconds(75), recent?.Longest);
        Assert.False(GateChainHistory.IsLight(recent?.Longest, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task A_Record_That_Does_Not_Parse_Makes_The_History_Unknown()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrate */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string wi = "ws-chain-bad";

        AddTimed(db, wi, 2, T0);
        db.TaskTranscriptEvents.Add(Row(wi, GateChainHistory.TimedKind, """{"stage":"per-iter"}""", T0.AddMinutes(1)));
        await db.SaveChangesAsync();

        Assert.Null(await GateChainHistory.LongestRecentAsync(db, wi, default));
    }

    [Fact]
    public void IsLight_Needs_A_Known_Time_Within_A_Nonzero_Limit()
    {
        Assert.True(GateChainHistory.IsLight(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)));
        Assert.False(GateChainHistory.IsLight(TimeSpan.FromSeconds(60.5), TimeSpan.FromSeconds(60)));
        Assert.False(GateChainHistory.IsLight(null, TimeSpan.FromSeconds(60)));
        Assert.False(GateChainHistory.IsLight(TimeSpan.FromSeconds(1), TimeSpan.Zero));
    }

    [Fact]
    public async Task A_Light_Stage_Runs_Its_Gates_Beside_Another_Stages_Lanes()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrate */ }
        const string wi = "ws-chain-light";
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            AddTimed(db, wi, 1.2, T0);
            AddTimed(db, wi, 19.4, T0.AddMinutes(10));
            await db.SaveChangesAsync();
        }

        var strategy = NewStrategy(f, HeldSlot());
        var ws = Directory.CreateTempSubdirectory("forge-light-gates-").FullName;
        try
        {
            // Would wait up to the 180-minute limit; the light stage returns at once.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await strategy.WaitForOtherStagesLanesAsync(wi, ws, 3, "per-iter", "YS4", "crew-1", cts.Token);
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }

        var kinds = await Kinds(f, wi);
        Assert.Contains(GateChainHistory.LanesWaitSkippedKind, kinds);
        Assert.DoesNotContain("task.gate.waiting-for-lanes", kinds);

        var skipped = await Payload(f, wi, GateChainHistory.LanesWaitSkippedKind);
        Assert.Equal(19.4, skipped.GetProperty("longestRecentChainSec").GetDouble());
        Assert.Equal(2, skipped.GetProperty("recentChains").GetInt32());
        Assert.Equal("ws-harness-lanes", skipped.GetProperty("holders")[0].GetProperty("workItemId").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(75.0)]
    public async Task A_Stage_Without_Light_History_Still_Waits_For_Another_Stages_Lanes(double? chainSeconds)
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrate */ }
        var wi = $"ws-chain-heavy-{chainSeconds?.ToString() ?? "none"}";
        if (chainSeconds is { } seconds)
        {
            using var scope = f.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            AddTimed(db, wi, seconds, T0);
            await db.SaveChangesAsync();
        }

        var strategy = NewStrategy(f, HeldSlot());
        var ws = Directory.CreateTempSubdirectory("forge-heavy-gates-").FullName;
        try
        {
            // It waits (the slot stays held), so the test stops it.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => strategy.WaitForOtherStagesLanesAsync(wi, ws, 3, "per-iter", "YS4", "crew-1", cts.Token));
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }

        var kinds = await Kinds(f, wi);
        Assert.Contains("task.gate.waiting-for-lanes", kinds);
        Assert.DoesNotContain(GateChainHistory.LanesWaitSkippedKind, kinds);
    }

    private static MachineLaneSlot HeldSlot()
    {
        // Another stage runs its lanes: a job whose process (this one) is alive.
        var slot = new MachineLaneSlot(readDeclaration: _ => null);
        var wait = BackgroundWait.Parse(
            $$"""{"reason":"harness lanes","maxMinutes":180,"holdsMachine":true,"jobs":[{"name":"runner","pid":{{Environment.ProcessId}}}]}""",
            "C:\\harness-ws",
            DateTimeOffset.UtcNow,
            out _)!;
        slot.Claim("ws-harness-lanes", wait);
        return slot;
    }

    private static CrewStoryArtifactStrategy NewStrategy(ForgeWebApplicationFactory f, MachineLaneSlot slot) => new(
        f.Services.GetRequiredService<IServiceScopeFactory>(),
        null!,
        f.Services.GetRequiredService<TaskChannel>(),
        f.Services.GetRequiredService<IConfiguration>(),
        null!,
        null!,
        null!,
        null!)
    {
        LaneSlot = slot,
    };

    private static async Task<string[]> Kinds(ForgeWebApplicationFactory f, string wi)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return await db.TaskTranscriptEvents.AsNoTracking().Where(e => e.WorkItemId == wi).Select(e => e.Kind).ToArrayAsync();
    }

    private static async Task<JsonElement> Payload(ForgeWebApplicationFactory f, string wi, string kind)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var json = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == wi && e.Kind == kind)
            .Select(e => e.PayloadJson)
            .SingleAsync();
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static void AddTimed(ProductDbContext db, string wi, double seconds, DateTimeOffset at) =>
        db.TaskTranscriptEvents.Add(Row(wi, GateChainHistory.TimedKind, JsonSerializer.Serialize(new { stage = "per-iter", iter = 1, outcome = "passed", durationSec = seconds }), at));

    private static TaskTranscriptEventRow Row(string wi, string kind, string json, DateTimeOffset at) => new()
    {
        WorkItemId = wi,
        Kind = kind,
        PayloadJson = json,
        At = at,
    };
}