// -----------------------------------------------------------------------
// <copyright file="ImplRunSlotsTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// A story's implementation stages share per-story run slots. On harness:DSH-M5
/// (2026-12-08) Stage 2.6 was retried after its tag was pushed and sat ninth behind
/// eight stages that took every slot at a restart; the cap was a constant the
/// operator could not change. Now the cap is per story and a resumed stage takes the
/// next free slot ahead of the others.
/// </summary>
[Collection("Phase28")]
public class ImplRunSlotsTests
{
    [Fact]
    public async Task Runs_Up_To_The_Cap_And_Admits_A_Resumed_Stage_Before_Earlier_Waiters()
    {
        var slots = new ImplRunSlots(2);
        await slots.AcquireAsync(resumedStage: false, CancellationToken.None);
        await slots.AcquireAsync(resumedStage: false, CancellationToken.None);

        var order = new List<string>();
        var first = slots.AcquireAsync(false, CancellationToken.None).ContinueWith(_ => { lock (order) order.Add("first"); });
        var second = slots.AcquireAsync(false, CancellationToken.None).ContinueWith(_ => { lock (order) order.Add("second"); });
        var resumed = slots.AcquireAsync(true, CancellationToken.None).ContinueWith(_ => { lock (order) order.Add("resumed"); });

        Assert.Equal(2, slots.Running);
        Assert.Equal(3, slots.Waiting);
        Assert.Equal(1, slots.WaitingResumed);

        slots.Release();
        await resumed;
        slots.Release();
        await first;
        slots.Release();
        await second;

        Assert.Equal(new[] { "resumed", "first", "second" }, order);
        Assert.Equal(2, slots.Running);
        Assert.Equal(0, slots.Waiting);
    }

    [Fact]
    public async Task A_Raised_Cap_Admits_Waiters_At_Once_And_A_Lowered_One_Waits_For_Runs_To_End()
    {
        var slots = new ImplRunSlots(1);
        await slots.AcquireAsync(false, CancellationToken.None);
        var waiting = slots.AcquireAsync(false, CancellationToken.None);
        Assert.False(waiting.IsCompleted);

        slots.SetCapacity(2);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, slots.Running);

        slots.SetCapacity(1);
        var third = slots.AcquireAsync(false, CancellationToken.None);
        slots.Release();
        Assert.False(third.IsCompleted); // still one running, cap 1
        slots.Release();
        await third.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, slots.Running);
    }

    [Fact]
    public async Task A_Cancelled_Waiter_Leaves_The_Queue()
    {
        var slots = new ImplRunSlots(1);
        await slots.AcquireAsync(false, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var cancelled = slots.AcquireAsync(true, cts.Token);
        var next = slots.AcquireAsync(false, CancellationToken.None);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(1, slots.Waiting);

        slots.Release();
        await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, slots.Running);
    }

    [Fact]
    public async Task A_Stage_Is_Resumed_When_Its_Last_Run_Ended_In_A_Stop()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        void Add(string ws, string kind, string payload) => db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow
        {
            WorkItemId = ws,
            Kind = kind,
            PayloadJson = payload,
            At = DateTimeOffset.UtcNow,
        });

        Add("ws-waited", ImplSpawnGuard.SpawnStartedKind, "{}");
        Add("ws-waited", ImplSpawnGuard.SpawnFinishedKind, """{"success":false,"exceptionType":"OperatorStepPendingException"}""");
        Add("ws-cut-off", ImplSpawnGuard.SpawnFinishedKind, """{"success":false}""");
        Add("ws-cut-off", ImplSpawnGuard.SpawnStartedKind, "{}");
        Add("ws-ok", ImplSpawnGuard.SpawnFinishedKind, """{"success":true}""");
        Add("ws-skipped", ImplSpawnGuard.SpawnFinishedKind, """{"success":false,"skippedConcurrent":true}""");
        await db.SaveChangesAsync();

        var resumed = await ImplSpawnGuard.ResumedAfterStopAsync(
            db, new[] { "ws-waited", "ws-cut-off", "ws-ok", "ws-skipped", "ws-new" }, default);

        Assert.Equal(new[] { "ws-waited" }, resumed);
    }

    [Theory]
    [InlineData(null, 8)]
    [InlineData(3, 3)]
    [InlineData(0, 1)]
    [InlineData(99, 32)]
    public void The_Story_Cap_Defaults_To_Eight_And_Stays_In_Range(int? set, int expected)
    {
        var spawn = new StorySpawnRow { MaxParallelImplRuns = set };
        Assert.Equal(expected, StorySpawnOrchestrator.ImplRunCapFor(spawn));
    }
}
