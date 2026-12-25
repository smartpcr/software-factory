// -----------------------------------------------------------------------
// <copyright file="TaskChannel.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Realtime;

using System.Text.Json;
using Forge.Api.Persistence;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// Phase 16.5 / 16.7 — per-work-item live channel. Aggregates the
/// generator's, evaluator's, and (when present) judge's events under a
/// single SignalR group so a UI subscriber sees one ordered transcript
/// instead of stitching three per-agent feeds together.
/// <para>
/// Clients join via the existing <c>ForgeHub.Subscribe("task.{wid}")</c>
/// invocation and leave via <c>Unsubscribe("task.{wid}")</c> — this class
/// is the server-side fan-out + persistence helper that both the
/// dispatcher and the deliverable loop call.
/// </para>
/// </summary>
public sealed class TaskChannel
{
    /// <summary>
    /// Rows a work item's transcript may hold before eviction. Raised from
    /// 10 000 (2026-12-05): one long generator turn streams 5 000–9 000 rows
    /// (4.6 iteration 1: 4 500 in 15 minutes), so the old cap evicted earlier
    /// iterations' tool calls and answers while the workstream was still running.
    /// </summary>
    public const int TranscriptCapPerWorkItem = 50_000;

    /// <summary>
    /// Kinds that are NEVER evicted by the per-work-item cap, and which the
    /// snapshot endpoint pins so they survive its recent-500 window. These
    /// are the sparse, high-value rows the UI depends on being present
    /// regardless of how many token/tool events pile up around them — the
    /// prompt bodies (Overview + Conversation panes), the iteration-boundary
    /// markers (iter pager), and the build/test gate results (Build tab). A
    /// single tool-heavy generator iteration can emit &gt;10 000 token/tool
    /// events on its own; evicting oldest-first would then delete THIS
    /// iteration's <c>task.prompt</c> (the first row of the iter) mid-run,
    /// leaving the Overview pane empty even though the run is live. Excluding
    /// these from eviction keeps
    /// <see cref="Endpoints.TaskExecutionEndpoints"/>'s pinning promise honest
    /// — pinning can only re-surface rows that still exist. The set is tiny
    /// per iteration (≈2 prompts + a few markers/gates), so protecting it
    /// across all iters is bounded.
    /// <para>Single source of truth: <c>TaskExecutionEndpoints</c> references
    /// this same set for its snapshot pinning so the two never drift.</para>
    /// <para>Typed as a concrete <see cref="HashSet{T}"/> (not an interface)
    /// so EF Core reliably translates <c>NeverEvictKinds.Contains(e.Kind)</c>
    /// to a SQL <c>IN</c> at both query sites. Treat as immutable — do not
    /// mutate after static init.</para>
    /// </summary>
    public static readonly HashSet<string> NeverEvictKinds = new(StringComparer.Ordinal)
    {
        "task.prompt", "task.delegated",
        // Plan-doc bookkeeping between iterations (commit, reconcile): sparse,
        // and the only record of what filled the gap between two iterations.
        "task.plan-doc.committed", "task.plan-doc.reconciled",
        "task.iteration.started", "task.iteration.scored",
        "task.iteration.passed", "task.iteration.rejected",
        "task.iteration.iterated", "task.iteration.stalled",
        // Build/test gate events — the authoritative pass/fail rows the Build
        // tab (BuildPane.tsx, FORGE_BUILD_EVENT_KINDS in filters.ts) renders.
        // SPARSE (a handful per iter) and payloads are small, so pinning +
        // never-evicting every gate across all iters is cheap. (Observed
        // 2026-06-01 on repo-scanner: iter-2 `task.test-gate.failed` existed
        // in the full transcript but the Build tab only showed iter-1's gates
        // because iter-2/3 had scrolled past the recent-500 window.)
        "task.build-gate.passed", "task.build-gate.failed", "task.build-gate.skipped",
        "task.build-failed.detected", "task.build-failed.aborted",
        "task.test-gate.passed", "task.test-gate.failed", "task.test-gate.skipped",
        // An agent run's start and end (the end carries its tokens and cost)
        // and a generator turn's time summary: two or three per run, small,
        // and all the trajectory can draw of a run once its tool calls and
        // tokens are evicted (harness:DSH-M4 stage 8.7, 2026-12-05: the
        // 30-minute turns of earlier iterations drew as empty gaps).
        "task.started", "task.finished", "task.turn-summary",
        // The end of a run the host's stop killed (InterruptedRunSweep).
        "task.interrupted",
        // A review fix committed to the branch, and the pre-merge gate that
        // must pass after it: the orchestrator compares their row ids to
        // decide whether the PR may merge, so neither may be evicted.
        "task.review-fix.committed", "task.pre-merge-gate.passed", "task.pre-merge-gate.failed",
        // The operator's Retry: the pre-merge gate counts its failures in a row
        // from the later of the last pass and the last Retry.
        "task.operator.retry",
        // The gate failure a gen/eval loop carries into its next iteration, and
        // its clearing: a new run of the loop (after a restart) takes the failure
        // back from these (GateFailureRecord), so neither may be evicted.
        "task.gate.failure-carried", "task.gate.failure-cleared",
        // The start of a hold on background work the generator declared: the
        // flat-score rule leaves the held iterations out by these
        // (SloppyDetector.HeldIterationsAsync), one event per held iteration.
        "task.waiting.background",
    };

    /// <summary>
    /// SignalR event name. Single name with a typed payload so clients
    /// only need one subscription per work item — the <c>kind</c> field on
    /// the payload distinguishes between iteration / token / tool /
    /// commit / worktree-tick events.
    /// </summary>
    public const string MethodName = "task.event";

    private readonly IHubContext<ForgeHub> hub;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly ILogger<TaskChannel> logger;

    public TaskChannel(IHubContext<ForgeHub> hub, IServiceScopeFactory scopeFactory, ILogger<TaskChannel> logger)
    {
        this.hub = hub;
        this.scopeFactory = scopeFactory;
        this.logger = logger;
    }

    /// <summary>SignalR group name for a work item's live channel.</summary>
    public static string GroupName(string workItemId) => $"task.{workItemId}";

    /// <summary>
    /// Persist a transcript event AND broadcast it to the matching SignalR
    /// group. Persistence is best-effort: a DB write failure should never
    /// stop the live tail (transient SQLite locks happen). The cap
    /// (<see cref="TranscriptCapPerWorkItem"/> rows per work item) is enforced
    /// lazily — every 100th write checks.
    /// </summary>
    public async Task EmitAsync(
        string workItemId,
        string kind,
        object? payload = null,
        string? agentId = null,
        string? crewId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(workItemId)) return;

        var at = DateTimeOffset.UtcNow;
        var json = payload is null ? "{}" : JsonSerializer.Serialize(payload);

        // Persist (best-effort). The scope is freshly created so the helper
        // can be called from background services that don't already have one.
        // Phase 56 follow-up (operator-reported 2026-05-13 "loading full prompt
        // never resolves" on qq:MICROSOFT-TEAMS-MESS) -- capture the persisted
        // row id and ship it on the SignalR broadcast so the live store can
        // address the row directly via GET /api/work-items/{wi}/transcript/
        // {eventId:long}. Pre-fix the broadcast omitted id, the client
        // synthesised one from Date.now()+Math.random() (a float), and the
        // per-event endpoint's :long route constraint always 404'd.
        long persistedId = 0;
        try
        {
            using var scope = this.scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var row = new TaskTranscriptEventRow
            {
                WorkItemId = workItemId,
                Kind = kind,
                AgentId = agentId,
                CrewId = crewId,
                PayloadJson = json,
                At = at,
            };
            db.TaskTranscriptEvents.Add(row);
            await db.SaveChangesAsync(ct);
            persistedId = row.Id;

            // Lazy cap eviction. We only check every ~100th write so the
            // common case is one INSERT, no DELETE.
            if (Random.Shared.Next(100) == 0)
            {
                await EvictOverCapAsync(db, workItemId, TranscriptCapPerWorkItem, ct);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "TaskTranscript persist failed for {WorkItemId}", workItemId);
        }

        // Broadcast. `id` is 0 when the persistence above threw -- the client
        // treats that as "not addressable" and skips the per-event refetch.
        try
        {
            await this.hub.Clients.Group(GroupName(workItemId)).SendAsync(
                MethodName,
                new
                {
                    id = persistedId,
                    workItemId,
                    kind,
                    agentId,
                    crewId,
                    payload,
                    at,
                },
                ct);
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "TaskChannel broadcast failed for {WorkItemId}", workItemId);
        }
    }

    /// <summary>
    /// Evicts rows of a work item once its transcript exceeds
    /// <paramref name="cap"/>, down to four fifths of it so the next check is a
    /// plain count for a while. The middle of the oldest runs of streamed
    /// reasoning/reply fragments goes first: those rows are about nine in ten of
    /// a transcript and the timeline (<see cref="TranscriptTimeline"/>) does not
    /// need them, so every iteration keeps its tool calls and the edges of its
    /// answers. Only if that is not enough are the oldest other rows evicted.
    /// <see cref="NeverEvictKinds"/> are never deleted. Public +
    /// <paramref name="cap"/>-parameterised (mirrors the codebase's
    /// public-test-seam convention, e.g. <c>ChildProcessEnv.CaptureBaseline</c>)
    /// so tests can drive it deterministically with a small cap instead of
    /// seeding 50 000+ rows and relying on the probabilistic trigger.
    /// </summary>
    public static async Task EvictOverCapAsync(ProductDbContext db, string workItemId, int cap, CancellationToken ct)
    {
        var count = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .CountAsync(db.TaskTranscriptEvents, e => e.WorkItemId == workItemId, ct);
        if (count <= cap) return;

        var toEvict = count - (cap - (cap / 5));
        var heads = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions
            .ToListAsync(
                db.TaskTranscriptEvents
                    .Where(e => e.WorkItemId == workItemId)
                    .OrderBy(e => e.Id)
                    .Select(e => new { e.Id, e.Kind, e.AgentId }),
                ct);
        var timeline = Forge.Api.Services.TranscriptTimeline.KeepIds(heads.Select(h => (h.Id, h.Kind, h.AgentId)).ToList()).ToHashSet();
        var evict = heads.Where(h => !timeline.Contains(h.Id)).Select(h => h.Id).Take(toEvict).ToList();
        if (evict.Count < toEvict)
        {
            // Not enough fragments: fall back to the oldest rows that are not
            // protected (tool calls, worktree ticks, fragment run edges).
            var chosen = evict.ToHashSet();
            evict.AddRange(heads
                .Where(h => !chosen.Contains(h.Id) && !NeverEvictKinds.Contains(h.Kind))
                .Select(h => h.Id)
                .Take(toEvict - evict.Count));
        }

        // Bounded statements; a List, not an array (on .NET 10 array.Contains
        // binds to the span overload, which EF Core cannot translate).
        for (var i = 0; i < evict.Count; i += 1000)
        {
            var ids = evict.GetRange(i, Math.Min(1000, evict.Count - i));
            await Microsoft.EntityFrameworkCore.RelationalQueryableExtensions.ExecuteDeleteAsync(
                db.TaskTranscriptEvents.Where(e => e.WorkItemId == workItemId && ids.Contains(e.Id)),
                ct);
        }
    }
}
