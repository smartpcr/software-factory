// -----------------------------------------------------------------------
// <copyright file="LaneIndependenceTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.IO;
using System.Linq;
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
/// Stages run in parallel: no stage's lanes hold another stage's gates, and gates
/// run at below-normal priority so they do not slow a lane down. Until 2026-12-13 a
/// machine-wide lane slot queued every stage behind any stage's lanes
/// (hci:HUB-E2E-PORT stage 3.2 spent about 4 of 7 hours waiting for harness:DSH-M5
/// lanes, although its own gates took 6 seconds).
/// </summary>
public sealed class LaneIndependenceTests
{
    [Fact]
    public async Task Another_Stages_Running_Lanes_Do_Not_Hold_This_Stages_Gates()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrate */ }
        var strategy = NewStrategy(f);
        var other = Directory.CreateTempSubdirectory("forge-other-lanes-").FullName;
        var mine = Directory.CreateTempSubdirectory("forge-my-gates-").FullName;
        try
        {
            // Another stage declares machine-holding lanes whose process (this one) runs.
            DeclareRunningLanes(other);

            // This stage declared nothing: its gates start at once.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await strategy.WaitForOwnLanesAsync("ws-my-gates", mine, 3, "per-iter", "HB", "crew-1", cts.Token);
            Assert.False(cts.IsCancellationRequested);
        }
        finally
        {
            Directory.Delete(other, recursive: true);
            Directory.Delete(mine, recursive: true);
        }

        var kinds = await Kinds(f, "ws-my-gates");
        Assert.DoesNotContain(kinds, k => k.StartsWith("task.gate.waiting-for", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Stages_Own_Running_Lanes_Still_Hold_Its_Gates()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrate */ }
        var strategy = NewStrategy(f);
        var ws = Directory.CreateTempSubdirectory("forge-own-lanes-").FullName;
        try
        {
            DeclareRunningLanes(ws);

            // It waits for its own lanes (they stay running), so the test stops it.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => strategy.WaitForOwnLanesAsync("ws-own-lanes", ws, 2, "per-iter", "HB", "crew-1", cts.Token));
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }

        Assert.Contains("task.gate.waiting-for-own-lanes", await Kinds(f, "ws-own-lanes"));
    }

    [Fact]
    public async Task A_Gates_Process_Tree_Runs_At_Below_Normal_Priority()
    {
        if (!OperatingSystem.IsWindows()) return;

        var ws = Directory.CreateTempSubdirectory("forge-gate-priority-").FullName;
        try
        {
            var log = Path.Combine(ws, "gate.log");

            // cmd starts powershell, which reports its own priority: a grandchild of the gate.
            var result = await StoryBuildRunner.RunBuildAsync(
                ws,
                CancellationToken.None,
                timeout: TimeSpan.FromMinutes(1),
                buildCommand: "cmd.exe /c powershell.exe -NoProfile -Command (Get-Process -Id $PID).PriorityClass",
                logFilePath: log,
                logRelPath: "gate.log");

            Assert.True(result.Success, result.ErrorSummary);
            Assert.Contains("BelowNormal", await File.ReadAllTextAsync(log));
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }
    }

    [Fact]
    public void The_Brief_Tells_Lane_Runners_Not_To_Queue_For_The_Machine()
    {
        var words = string.Join(' ', CrewStoryArtifactStrategy.BackgroundWaitSection.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Other stages never wait for your lanes, and your lanes never wait for them", words);
        Assert.Contains("Do not make a runner wait for other stages' gates or lanes", words);
        Assert.DoesNotContain("running-gates.json", words);
    }

    [Fact]
    public void The_Brief_Limits_A_Lane_To_Half_The_Machine()
    {
        var cores = Math.Max(2, Environment.ProcessorCount / 2);
        Assert.Equal(cores, CrewStoryArtifactStrategy.LaneCores);
        Assert.Equal((1L << cores) - 1, Convert.ToInt64(CrewStoryArtifactStrategy.LaneAffinityMask, 16));

        var words = string.Join(' ', CrewStoryArtifactStrategy.BackgroundWaitSection.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains($"a lane uses at most {cores} of its {Environment.ProcessorCount} cores", words);
        Assert.Contains($"GOFLAGS=-p={cores}", words);
        Assert.Contains($"GOMAXPROCS={cores}", words);
        Assert.Contains($"CARGO_BUILD_JOBS={cores}", words);
        Assert.Contains($"$p.ProcessorAffinity = {CrewStoryArtifactStrategy.LaneAffinityMask}", words);
        Assert.Contains($"`RUST_TEST_THREADS={cores}`, and pass `-maxcpucount:{cores}` to `dotnet build` and `-- RunConfiguration.MaxCpuCount={cores}` to `dotnet test`. On Windows", words);

        var other = string.Join(' ', CrewStoryArtifactStrategy.BuildBackgroundWaitSection(dotnet: false).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains($"`RUST_TEST_THREADS={cores}`. On Windows", other);
        Assert.DoesNotContain("`dotnet ", other);
    }

    private static void DeclareRunningLanes(string workspace)
    {
        Directory.CreateDirectory(Path.Combine(workspace, ".forge"));
        File.WriteAllText(
            Path.Combine(workspace, ".forge", "waiting.json"),
            $$"""{"reason":"harness lanes","maxMinutes":180,"holdsMachine":true,"jobs":[{"name":"runner","pid":{{Environment.ProcessId}}}]}""");
    }

    private static CrewStoryArtifactStrategy NewStrategy(ForgeWebApplicationFactory f) => new(
        f.Services.GetRequiredService<IServiceScopeFactory>(),
        null!,
        f.Services.GetRequiredService<TaskChannel>(),
        f.Services.GetRequiredService<IConfiguration>(),
        null!,
        null!,
        null!,
        null!);

    private static async Task<string[]> Kinds(ForgeWebApplicationFactory f, string wi)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return await db.TaskTranscriptEvents.AsNoTracking().Where(e => e.WorkItemId == wi).Select(e => e.Kind).ToArrayAsync();
    }
}