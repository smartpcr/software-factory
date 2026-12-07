// -----------------------------------------------------------------------
// <copyright file="InterruptedRunSweep.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

using System.Text.Json;
using Forge.Api.Persistence;
using Forge.Api.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Startup sweep that records an agent run the previous Forge.Api process
/// left without an end. A run killed with its host writes no
/// <c>task.finished</c>, so the trajectory showed the run stopping mid-call
/// and then nothing until the scheduler dispatched a new one: it looked like
/// lost events (harness:DSH-M4 10.4-e2e, 2026-12-06). For each such run this
/// writes one <see cref="Kind"/> event, which closes the run and names why.
/// <para>
/// It runs before the workers that dispatch runs start, so the event lands
/// after the killed run's events and before its replacement's, which keeps
/// the transcript in order. It looks only at work that was running when the
/// host stopped: a workstream that is active, in review or merging, or a work
/// item marked live. On each of those it checks only the latest run, so a run
/// a later run already replaced is left alone.
/// </para>
/// </summary>
public sealed class InterruptedRunSweep : IHostedService
{
    /// <summary>The transcript kind this sweep writes.</summary>
    public const string Kind = "task.interrupted";

    private static readonly string[] StartKinds = { "task.started", "story.agent-started" };

    private static readonly string[] EndKinds =
    {
        "task.finished", "task.failed", "task.generator.ended-at-budget", "task.cancelled", "task.aborted",
        "story.agent-finished", "story.agent-failed", Kind,
    };

    private static readonly string[] RunningStatuses = { "active", "review", "merging" };

    private readonly IServiceScopeFactory scopeFactory;
    private readonly TaskChannel channel;
    private readonly ILogger<InterruptedRunSweep> logger;

    public InterruptedRunSweep(IServiceScopeFactory scopeFactory, TaskChannel channel, ILogger<InterruptedRunSweep> logger)
    {
        this.scopeFactory = scopeFactory;
        this.channel = channel;
        this.logger = logger;
    }

    /// <summary>A run left without an end, found on one product database.</summary>
    public sealed record Interruption(
        string WorkItemId, string InvocationId, string? Role, string? AgentId, string? CrewId,
        DateTimeOffset StartedAt, DateTimeOffset LastEventAt);

    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            await this.SweepAsync(DateTimeOffset.UtcNow, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed sweep costs a marker, never the boot.
            this.logger.LogWarning(ex, "InterruptedRunSweep failed; runs interrupted by the last stop are not marked.");
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Marks every product's interrupted runs; returns how many it marked.</summary>
    public async Task<int> SweepAsync(DateTimeOffset detectedAt, CancellationToken ct)
    {
        var marked = 0;
        using var scope = this.scopeFactory.CreateScope();
        var fanout = scope.ServiceProvider.GetRequiredService<ProductFanout>();
        await fanout.ForEachProductAsync(async (_, db, slug, token) =>
        {
            foreach (var run in await FindAsync(db, token))
            {
                await this.channel.EmitAsync(run.WorkItemId, Kind, new
                {
                    invocationId = run.InvocationId,
                    role = run.Role,
                    agentId = run.AgentId,
                    crewId = run.CrewId,
                    reason = "Forge.Api stopped while this run was in progress",
                    startedAt = run.StartedAt,
                    lastEventAt = run.LastEventAt,
                    detectedAt,
                }, run.AgentId, run.CrewId, token);
                Interlocked.Increment(ref marked);
                this.logger.LogInformation(
                    "InterruptedRunSweep: {Slug} {WorkItemId} run {InvocationId} ({Role}) had no end; last event {LastEventAt}.",
                    slug, run.WorkItemId, run.InvocationId, run.Role, run.LastEventAt);
            }
        }, ct);
        return marked;
    }

    /// <summary>
    /// The runs on one product database that were running when the host
    /// stopped: on each running workstream or live work item, its latest run
    /// when that run has no end event.
    /// </summary>
    public static async Task<List<Interruption>> FindAsync(ProductDbContext db, CancellationToken ct)
    {
        var candidates = await db.Workstreams.AsNoTracking()
            .Where(w => RunningStatuses.Contains(w.Status))
            .Select(w => w.Id)
            .ToListAsync(ct);
        candidates.AddRange(await db.WorkItems.AsNoTracking()
            .Where(w => w.ExecutionStatus == ExecutionStatuses.Live)
            .Select(w => w.Id)
            .ToListAsync(ct));

        var found = new List<Interruption>();
        foreach (var workItemId in candidates.Distinct(StringComparer.Ordinal))
        {
            var start = await db.TaskTranscriptEvents.AsNoTracking()
                .Where(e => e.WorkItemId == workItemId && StartKinds.Contains(e.Kind))
                .OrderByDescending(e => e.Id)
                .FirstOrDefaultAsync(ct);
            if (start is null) continue;
            var payload = ReadPayload(start.PayloadJson);
            var invocationId = Str(payload, "invocationId");
            if (invocationId is null) continue;

            // An end event of this run, or one that names no run at all
            // (some failure paths write task.failed without an invocation id).
            var ended = await db.TaskTranscriptEvents.AsNoTracking()
                .AnyAsync(e => e.WorkItemId == workItemId && e.Id > start.Id && EndKinds.Contains(e.Kind)
                    && (e.PayloadJson.Contains(invocationId) || !e.PayloadJson.Contains("\"invocationId\"")), ct);
            if (ended) continue;

            var lastAt = await db.TaskTranscriptEvents.AsNoTracking()
                .Where(e => e.WorkItemId == workItemId && e.Id >= start.Id && e.PayloadJson.Contains(invocationId))
                .OrderByDescending(e => e.Id)
                .Select(e => e.At)
                .FirstAsync(ct);
            found.Add(new Interruption(
                workItemId, invocationId, Str(payload, "role"), start.AgentId ?? Str(payload, "agentId"),
                start.CrewId ?? Str(payload, "crewId"), start.At, lastAt));
        }

        return found;
    }

    private static JsonElement? ReadPayload(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement? payload, string name) =>
        payload is { } p && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s
            : null;
}