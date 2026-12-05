// -----------------------------------------------------------------------
// <copyright file="TranscriptRetentionJanitor.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

using System.Diagnostics;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

/// <summary>
/// 2026-05-07 — periodic janitor that bounds <c>task_transcript_event</c>
/// growth by retaining only the last K iterations of transcript per work
/// item in full. An earlier iteration keeps its timeline (2026-12-05): every
/// event except the inside of each run of streamed reasoning/reply fragments
/// (<see cref="TranscriptTimeline.KeepIds"/>), with long payload strings cut
/// (<see cref="TranscriptTimeline.CompactPayload"/>), so the trajectory's
/// swimlanes still draw what each pruned iteration did and when; fragments are
/// about nine in ten of a transcript's rows. <c>deliverables</c> is NEVER touched, so the
/// <c>GeneratorSummary</c> / <c>Notes</c> / <c>DimsJson</c> fields persist
/// for every iter regardless of pruning — that's the canonical per-iter
/// signal the UI's Summary tab pages through.
/// <para>
/// Retention rules (per the operator-stated policy):
/// </para>
/// <list type="number">
///   <item>
///     Work item is in a <b>completed</b> terminal state
///     (<c>WorkItemRow.State == "closed"</c> or
///     <c>WorkItemRow.ExecutionStatus == "completed"</c>): keep events for
///     the LAST iteration only (earlier ones keep their timeline). The deliverable rows still hold the gen +
///     eval summary text for every prior iter.
///   </item>
///   <item>
///     Work item is NOT completed and has more than
///     <see cref="SyncConstants.TranscriptKeepLastItersForOpen"/>
///     iterations: keep events for the last
///     <see cref="SyncConstants.TranscriptKeepLastItersForOpen"/>
///     iterations.
///   </item>
///   <item>
///     Otherwise (open and ≤ keepN iters, or no iter markers): leave the
///     transcript alone. The pre-existing
///     <see cref="Forge.Api.Realtime.TaskChannel"/> 50k-row-per-WI cap (which evicts the middle of fragment runs first)
///     still bounds runaway growth within a single iteration.
///   </item>
/// </list>
/// <para>
/// Iter boundaries are derived from <c>task.iteration.started</c>
/// transcript events (their <c>Id</c>s are monotonic, robust to clock skew,
/// and live in the same row space as the rows being deleted). The
/// alternative — <c>deliverables.CreatedAt</c> — is fragile because the
/// deliverable row is persisted BEFORE the iteration's wrap-up events
/// (<c>scored</c> / <c>iterated</c> / <c>passed</c>) are emitted; using
/// the next iter's <c>iteration.started</c> Id avoids that off-by-one.
/// </para>
/// <para>
/// Deletes and compactions run in bounded batches (1,000 ids per
/// statement) to keep SQLite write-lock duration small and predictable.
/// </para>
/// <para>
/// VACUUM is NOT run from the periodic tick — on a multi-GB database it
/// can stall writers for tens of seconds. Operators reclaim disk via the
/// admin endpoint <c>POST /api/admin/transcripts/prune?vacuum=true</c>.
/// </para>
/// </summary>
public sealed class TranscriptRetentionJanitor : BackgroundService
{
    // Ids per delete/compact statement: bounds the SQLite write lock and the query parameter.
    private const int PruneIdChunk = 1000;

    private readonly IServiceScopeFactory scopeFactory;
    private readonly ILogger<TranscriptRetentionJanitor> logger;

    public TranscriptRetentionJanitor(
        IServiceScopeFactory scopeFactory,
        ILogger<TranscriptRetentionJanitor> logger)
    {
        this.scopeFactory = scopeFactory;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Stagger initial run so service start isn't overloaded.
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var stats = await this.RunOnceAsync(dryRun: false, vacuum: false, stoppingToken);
                this.logger.LogInformation(
                    "Transcript janitor tick: scanned={Scanned} pruned={Pruned} rowsDeleted={Rows} rowsCompacted={Compacted} ms={Ms}",
                    stats.WorkItemsScanned, stats.WorkItemsPruned, stats.RowsDeleted, stats.RowsCompacted, stats.ElapsedMs);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Transcript janitor tick failed; will retry next interval");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(SyncConstants.TranscriptJanitorIntervalSeconds), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Run one prune sweep across every work item. Exposed publicly so the
    /// admin endpoint and unit tests can trigger it deterministically.
    /// When <paramref name="dryRun"/> is true, computes cutoffs and the
    /// counts of rows that WOULD be deleted but does not modify the DB.
    /// </summary>
    public async Task<PruneStats> RunOnceAsync(bool dryRun, bool vacuum, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var stats = new PruneStats { DryRun = dryRun };
        var statsLock = new object();

        using var scope = this.scopeFactory.CreateScope();
        // Phase G — resolve control DB once at scope level for cross-context reads.
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        // Phase E — fan out per product so each product's transcript table
        // is pruned independently. Before Phase F splits the data, every
        // ProductDbContext binds to forge.db so behavior is identical to
        // the pre-Phase-E single-db scan; after Phase F, each product's
        // transcript lives in its own {slug}.db and this loop is the
        // only path that visits all of them.
        var fanout = scope.ServiceProvider.GetRequiredService<ProductFanout>();

        await fanout.ForEachProductAsync(async (control, db, slug, fct) =>
        {
            await this.PruneOneProductAsync(control, db, slug, dryRun, vacuum, stats, statsLock, fct);
        }, ct);

        sw.Stop();
        stats.ElapsedMs = sw.ElapsedMilliseconds;
        return stats;
    }

    private async Task PruneOneProductAsync(
        ControlDbContext control,
        ProductDbContext db,
        string slug,
        bool dryRun,
        bool vacuum,
        PruneStats stats,
        object statsLock,
        CancellationToken ct)
    {
        // Enumerate every WorkItemId that has any transcript event in
        // THIS product. We include WIs without deliverables
        // (failed-before-first-iter, synthetic IDs, malformed runs)
        // so they are pruned the same way as deliverable-bearing ones.
        var workItemIds = await db.TaskTranscriptEvents.AsNoTracking()
            .Select(e => e.WorkItemId)
            .Distinct()
            .ToListAsync(ct);

        lock (statsLock) stats.WorkItemsScanned += workItemIds.Count;

        foreach (var wid in workItemIds)
        {
            ct.ThrowIfCancellationRequested();
            var keepN = await this.ResolveKeepNAsync(control, db, wid, ct);

            // task.iteration.started events demarcate iteration boundaries.
            var iterStartIds = await db.TaskTranscriptEvents.AsNoTracking()
                .Where(e => e.WorkItemId == wid && e.Kind == "task.iteration.started")
                .OrderBy(e => e.Id)
                .Select(e => e.Id)
                .ToListAsync(ct);

            if (iterStartIds.Count <= keepN) continue;
            var cutoffId = iterStartIds[iterStartIds.Count - keepN];

            // Earlier iterations keep their timeline: only the inside of each
            // fragment run is deleted, and kept rows with a bulky payload are compacted.
            var heads = await db.TaskTranscriptEvents.AsNoTracking()
                .Where(e => e.WorkItemId == wid && e.Id < cutoffId)
                .OrderBy(e => e.Id)
                .Select(e => new { e.Id, e.Kind, e.AgentId, Length = e.PayloadJson.Length })
                .ToListAsync(ct);
            var keep = TranscriptTimeline.KeepIds(heads.Select(h => (h.Id, h.Kind, h.AgentId)).ToList()).ToHashSet();
            var drop = heads.Where(h => !keep.Contains(h.Id)).Select(h => h.Id).ToList();
            var bulky = heads.Where(h => keep.Contains(h.Id) && h.Length > TranscriptTimeline.PrunedPayloadCap).Select(h => h.Id).ToList();
            if (drop.Count == 0 && bulky.Count == 0) continue;

            if (dryRun)
            {
                lock (statsLock)
                {
                    stats.WorkItemsPruned++;
                    stats.RowsDeleted += drop.Count;
                    stats.RowsCompacted += bulky.Count;
                }
                continue;
            }

            // Bounded batched deletes keep the SQLite write lock short. A List,
            // not an array: on .NET 10 array.Contains binds to the span overload,
            // which EF Core cannot translate.
            var deletedTotal = 0;
            for (var i = 0; i < drop.Count; i += PruneIdChunk)
            {
                ct.ThrowIfCancellationRequested();
                var ids = drop.GetRange(i, Math.Min(PruneIdChunk, drop.Count - i));
                deletedTotal += await db.TaskTranscriptEvents
                    .Where(e => e.WorkItemId == wid && ids.Contains(e.Id))
                    .ExecuteDeleteAsync(ct);
            }

            var compacted = 0;
            for (var i = 0; i < bulky.Count; i += PruneIdChunk)
            {
                ct.ThrowIfCancellationRequested();
                var ids = bulky.GetRange(i, Math.Min(PruneIdChunk, bulky.Count - i));
                var rows = await db.TaskTranscriptEvents
                    .Where(e => e.WorkItemId == wid && ids.Contains(e.Id))
                    .ToListAsync(ct);
                foreach (var row in rows)
                {
                    var compact = TranscriptTimeline.CompactPayload(row.PayloadJson);
                    if (!ReferenceEquals(compact, row.PayloadJson))
                    {
                        row.PayloadJson = compact;
                        compacted++;
                    }
                }

                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }

            if (deletedTotal > 0 || compacted > 0)
            {
                lock (statsLock)
                {
                    stats.WorkItemsPruned++;
                    stats.RowsDeleted += deletedTotal;
                    stats.RowsCompacted += compacted;
                }
            }
        }

        if (vacuum && !dryRun)
        {
            // Per-product VACUUM — only when caller opted in.
            int rowsForThisProduct;
            lock (statsLock) rowsForThisProduct = stats.RowsDeleted;
            if (rowsForThisProduct > 0)
            {
                lock (statsLock) stats.VacuumRan = true;
                await db.Database.ExecuteSqlRawAsync("VACUUM", ct);
            }
        }
    }

    /// <summary>
    /// Decide the per-WI retention window. Closed/completed → 1 iter;
    /// every other state → <see cref="SyncConstants.TranscriptKeepLastItersForOpen"/>.
    /// Failed/cancelled deliberately use the open-task window because the
    /// operator may inspect them or even resume them later.
    /// </summary>
    private async Task<int> ResolveKeepNAsync(ControlDbContext control, ProductDbContext db, string workItemId, CancellationToken ct)
    {
        var wi = await db.WorkItems.AsNoTracking()
            .Where(w => w.Id == workItemId)
            .Select(w => new { w.State, w.ExecutionStatus })
            .FirstOrDefaultAsync(ct);
        if (wi is null) return SyncConstants.TranscriptKeepLastItersForOpen;

        var isCompleted =
            string.Equals(wi.State, "closed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(wi.ExecutionStatus, ExecutionStatuses.Completed, StringComparison.OrdinalIgnoreCase);
        return isCompleted
            ? SyncConstants.TranscriptKeepLastItersForClosed
            : SyncConstants.TranscriptKeepLastItersForOpen;
    }
}

/// <summary>
/// Result of one transcript-prune sweep — surfaced by the admin endpoint
/// and consumed by tests.
/// </summary>
public sealed record PruneStats
{
    public bool DryRun { get; init; }
    public int WorkItemsScanned { get; set; }
    public int WorkItemsPruned { get; set; }
    public int RowsDeleted { get; set; }

    /// <summary>Kept timeline rows of pruned iterations whose long payload strings were cut.</summary>
    public int RowsCompacted { get; set; }

    public bool VacuumRan { get; set; }
    public long ElapsedMs { get; set; }
}
