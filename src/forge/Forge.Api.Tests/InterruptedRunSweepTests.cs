// -----------------------------------------------------------------------
// <copyright file="InterruptedRunSweepTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Text.Json;
using Forge.Api.Persistence;
using Forge.Api.Services;
using Forge.Api.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// <see cref="InterruptedRunSweep.FindAsync"/> finds the runs Forge.Api's last
/// stop killed: the latest run of a running workstream or a live work item
/// that has no end event. A finished run, a run a later run replaced, a run of
/// a finished workstream and a run already marked are left alone.
/// </summary>
[Collection("Phase28")]
public class InterruptedRunSweepTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FindAsync_MarksOnlyTheLatestOpenRunOfRunningWork()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + apply migrations */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();

        // Killed mid-call: started, a tool call, no end. An earlier run on the
        // same workstream was also left open, but a later run replaced it.
        db.Workstreams.Add(new WorkstreamRow { Id = "ws-killed", RepoId = "r", Status = "active" });
        Add(db, "ws-killed", "task.started", 0, Run("inv-old", "generator"));
        Add(db, "ws-killed", "task.started", 60, Run("inv-killed", "generator"));
        Add(db, "ws-killed", "task.toolcall", 90, Run("inv-killed", "generator"));

        // Finished normally.
        db.Workstreams.Add(new WorkstreamRow { Id = "ws-done-run", RepoId = "r", Status = "review" });
        Add(db, "ws-done-run", "task.started", 0, Run("inv-done", "evaluator"));
        Add(db, "ws-done-run", "task.finished", 30, Run("inv-done", "evaluator"));

        // Ended by a failure that names no run.
        db.Workstreams.Add(new WorkstreamRow { Id = "ws-failed", RepoId = "r", Status = "active" });
        Add(db, "ws-failed", "task.started", 0, Run("inv-failed", "generator"));
        Add(db, "ws-failed", "task.failed", 20, new { error = "budget" });

        // Open, but the workstream is complete: not running work.
        db.Workstreams.Add(new WorkstreamRow { Id = "ws-complete", RepoId = "r", Status = "complete" });
        Add(db, "ws-complete", "task.started", 0, Run("inv-complete", "generator"));

        // A plain work item marked live, written by the story crew.
        db.WorkItems.Add(new WorkItemRow { Id = "wi-live", RepoId = "r", Type = "task", ExecutionStatus = ExecutionStatuses.Live });
        Add(db, "wi-live", "story.agent-started", 0, Run("inv-live", "generator"));
        Add(db, "wi-live", "story.agent-token", 40, Run("inv-live", "generator"));
        await db.SaveChangesAsync();

        var found = (await InterruptedRunSweep.FindAsync(db, default)).OrderBy(r => r.InvocationId, StringComparer.Ordinal).ToList();

        Assert.Equal(new[] { "inv-killed", "inv-live" }, found.Select(r => r.InvocationId));
        var killed = found[0];
        Assert.Equal(("ws-killed", "generator", "DC"), (killed.WorkItemId, killed.Role, killed.AgentId));
        Assert.Equal(T0.AddSeconds(60), killed.StartedAt);
        Assert.Equal(T0.AddSeconds(90), killed.LastEventAt);
        Assert.Equal(T0.AddSeconds(40), found[1].LastEventAt);

        // Once marked, the next start leaves the run alone.
        Add(db, "ws-killed", InterruptedRunSweep.Kind, 300, Run("inv-killed", "generator"));
        Add(db, "wi-live", InterruptedRunSweep.Kind, 300, Run("inv-live", "generator"));
        await db.SaveChangesAsync();
        Assert.Empty(await InterruptedRunSweep.FindAsync(db, default));
    }

    private static object Run(string invocationId, string role) =>
        new { invocationId, role, agentId = "DC", crewId = "crew-qa" };

    private static void Add(ProductDbContext db, string workItemId, string kind, int sec, object payload) =>
        db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow
        {
            WorkItemId = workItemId,
            Kind = kind,
            PayloadJson = JsonSerializer.Serialize(payload),
            At = T0.AddSeconds(sec),
        });
}