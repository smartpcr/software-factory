// -----------------------------------------------------------------------
// <copyright file="MachineLaneSlot.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The machine-wide lane slot. A stage whose agent declared background work in
/// <c>.forge/waiting.json</c> (a full harness-gate lane run, typically) holds the
/// slot while any declared job still runs, and every other stage's build and test
/// gates wait behind it instead of sharing the CPU with it.
/// <para>
/// Observed 2026-12-09/10 on harness:DSH-M5 stage 1.4: its Windows lane ran the
/// whole repository's tests while 5 to 10 other workstreams ran their own gates on
/// the same machine. Every package ran 2.15x slower in total than in the quiet
/// stage 1.3 runs, the two largest packages crossed Go's 10 minute per-package
/// limit, and the lane failed on load alone, four times. The same packages passed
/// in WSL and in the quiet runs.
/// </para>
/// <para>
/// The holder's own gates wait for its lanes too (CrewStoryArtifactStrategy holds
/// them until the declaration ends). A gate already running when a lane starts is
/// not stopped. A gate
/// waits at most <c>maxWait</c>, then runs anyway, so a long or forgotten
/// declaration cannot starve the other stages. A holder is known from its first
/// gate chain or hold after it declares, so after a Forge restart a holder that is
/// still in its agent turn is not seen until that turn ends.
/// </para>
/// </summary>
public sealed class MachineLaneSlot
{
    private readonly ConcurrentDictionary<string, BackgroundWait> holders = new(StringComparer.Ordinal);

    /// <summary>Gets the slot every stage on this Forge host shares.</summary>
    public static MachineLaneSlot Shared { get; } = new();

    /// <summary>
    /// Records <paramref name="workItemId"/>'s declaration in <paramref name="workspace"/>:
    /// the stage holds the slot when the declaration parses, has a job still running and
    /// is inside its limit, and is released otherwise. Returns true when it holds.
    /// </summary>
    public bool ClaimFromWorkspace(string workItemId, string workspace, Func<BackgroundJob, bool> isDone, DateTimeOffset now)
    {
        var wait = BackgroundWait.Read(workspace, out _);
        if (wait is not null && IsRunning(wait, isDone, now))
        {
            this.holders[workItemId] = wait;
            return true;
        }

        this.Release(workItemId);
        return false;
    }

    /// <summary>Records that <paramref name="workItemId"/> runs the lanes <paramref name="wait"/> declares.</summary>
    public void Claim(string workItemId, BackgroundWait wait) => this.holders[workItemId] = wait;

    /// <summary>Releases <paramref name="workItemId"/>'s hold, if it has one.</summary>
    public void Release(string workItemId) => this.holders.TryRemove(workItemId, out _);

    /// <summary>
    /// The stages other than <paramref name="workItemId"/> that hold the slot now, each
    /// with the jobs still running. A holder whose jobs have all ended, or whose limit
    /// has passed, is released.
    /// </summary>
    public IReadOnlyList<LaneHolder> OtherHolders(string workItemId, Func<BackgroundJob, bool> isDone, DateTimeOffset now)
    {
        var result = new List<LaneHolder>();
        foreach (var (id, wait) in this.holders)
        {
            var running = wait.Jobs.Where(j => !isDone(j)).Select(j => j.Name).ToList();
            if (running.Count == 0 || now >= wait.Deadline)
            {
                // Only drop the declaration this pass saw; a newer one stays.
                this.holders.TryRemove(new KeyValuePair<string, BackgroundWait>(id, wait));
                continue;
            }

            if (!string.Equals(id, workItemId, StringComparison.Ordinal))
            {
                result.Add(new LaneHolder(id, wait.Reason, running));
            }
        }

        return result.OrderBy(h => h.WorkItemId, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Waits while another stage holds the slot, for at most <paramref name="maxWait"/>.
    /// <paramref name="onWait"/> runs once, before the first delay, with the holders
    /// found; it does not run when there are none.
    /// </summary>
    public async Task<LaneWaitOutcome> WaitForOthersAsync(
        string workItemId,
        Func<BackgroundJob, bool> isDone,
        Func<DateTimeOffset> now,
        Func<TimeSpan, CancellationToken, Task> delay,
        TimeSpan poll,
        TimeSpan maxWait,
        Func<IReadOnlyList<LaneHolder>, Task> onWait,
        CancellationToken ct)
    {
        var start = now();
        var holders = this.OtherHolders(workItemId, isDone, start);
        if (holders.Count == 0) return new LaneWaitOutcome(false, false, Array.Empty<LaneHolder>(), TimeSpan.Zero);

        await onWait(holders);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var at = now();
            var waited = at - start;
            if (waited >= maxWait) return new LaneWaitOutcome(true, true, holders, waited);

            var left = maxWait - waited;
            await delay(left < poll ? left : poll, ct);
            holders = this.OtherHolders(workItemId, isDone, now());
            if (holders.Count == 0) return new LaneWaitOutcome(true, false, holders, now() - start);
        }
    }

    private static bool IsRunning(BackgroundWait wait, Func<BackgroundJob, bool> isDone, DateTimeOffset now) =>
        now < wait.Deadline && wait.Jobs.Any(j => !isDone(j));
}

/// <summary>A stage that holds the lane slot.</summary>
/// <param name="WorkItemId">The holding workstream.</param>
/// <param name="Reason">What its agent said the background work is.</param>
/// <param name="Running">The declared jobs still running.</param>
public sealed record LaneHolder(string WorkItemId, string Reason, IReadOnlyList<string> Running);

/// <summary>How a gate's wait for the lane slot ended.</summary>
/// <param name="Waited">True when another stage held the slot and the gate waited.</param>
/// <param name="TimedOut">True when the gate stopped waiting at its limit with the slot still held.</param>
/// <param name="StillHolding">The holders when the wait ended; empty unless it timed out.</param>
/// <param name="Duration">How long the gate waited.</param>
public sealed record LaneWaitOutcome(bool Waited, bool TimedOut, IReadOnlyList<LaneHolder> StillHolding, TimeSpan Duration);