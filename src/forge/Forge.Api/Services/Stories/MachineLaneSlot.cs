// -----------------------------------------------------------------------
// <copyright file="MachineLaneSlot.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
/// declaration cannot starve the other stages.
/// </para>
/// <para>
/// A holder is known from the moment its agent writes the declaration, not only
/// once Forge's hold starts: the slot remembers every stage's workspace from its
/// turns and gate chains (<see cref="Track"/>) and reads their declarations when a
/// gate asks. In the other direction, the gate chains running now are published to
/// <see cref="StatusPath"/>, so an agent's lane runner can wait for them to end
/// before it starts. Observed 2026-12-10: a 30-minute <c>dotnet test</c> gate of
/// another product started at 12:46 PM, the stage 1.4 Windows lane at 12:51 and
/// Forge's hold at 12:53, so the two ran side by side and the lane's test gate
/// took twice as long.
/// </para>
/// </summary>
public sealed class MachineLaneSlot
{
    private readonly ConcurrentDictionary<string, BackgroundWait> holders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> workspaces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RunningGates> gates = new(StringComparer.Ordinal);
    private readonly Func<string, BackgroundWait?> readDeclaration;
    private readonly object statusLock = new();
    private string? statusPath;
    private IReadOnlyList<LaneHolder> lanes = Array.Empty<LaneHolder>();
    private Timer? refreshTimer;
    private int refreshing;

    /// <summary>Initializes a new instance of the <see cref="MachineLaneSlot"/> class.</summary>
    /// <param name="statusPath">Where the running gate chains are published; null publishes nothing.</param>
    /// <param name="readDeclaration">Reads a workspace's declaration; by default <see cref="BackgroundWait.Read"/>.</param>
    public MachineLaneSlot(string? statusPath = null, Func<string, BackgroundWait?>? readDeclaration = null)
    {
        this.statusPath = statusPath;
        this.readDeclaration = readDeclaration ?? (ws => BackgroundWait.Read(ws, out _));
        this.Publish(DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Gets where this host publishes the gate chains it is running and the stages
    /// holding the machine: <c>%LOCALAPPDATA%\Forge\running-gates.json</c>. An agent's
    /// lane runner starts once its <c>gates</c> list is empty and no stage in its
    /// <c>lanes</c> list declared before its own. Observed 2026-12-11: after a Forge
    /// restart the opa-net stage 5.7 runner (12:10:34 AM) and the harness stage 1.4
    /// runner (12:10:57 AM) started their Windows lanes side by side, because a
    /// runner only waited for gate chains.
    /// </summary>
    public static string StatusPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Forge", "running-gates.json");

    /// <summary>
    /// Gets the slot every stage on this Forge host shares. It publishes nothing
    /// until the host calls <see cref="PublishTo"/>, so a test process that builds
    /// a strategy never overwrites the running host's status file.
    /// </summary>
    public static MachineLaneSlot Shared { get; } = new();

    /// <summary>
    /// Publishes the running gate chains and the lane holders to <paramref name="path"/>
    /// from now on, starting with the current lists. With <paramref name="refreshEvery"/>
    /// the holders are read again on that period (<see cref="Refresh"/>), so a lane
    /// runner sees a stage's declaration, and its end, without waiting for a gate.
    /// </summary>
    public void PublishTo(string path, TimeSpan? refreshEvery = null)
    {
        this.statusPath = path;
        this.Publish(DateTimeOffset.UtcNow);
        if (refreshEvery is { } period && period > TimeSpan.Zero && this.refreshTimer is null)
        {
            static bool IsDone(BackgroundJob j) => BackgroundWait.IsDone(j, BackgroundWait.ProcessAlive, BackgroundWait.ReadLogTail);
            this.refreshTimer = new Timer(
                _ =>
                {
                    // One refresh at a time: a slow log read must not stack them up.
                    if (Interlocked.Exchange(ref this.refreshing, 1) != 0) return;
                    try
                    {
                        this.Refresh(IsDone, DateTimeOffset.UtcNow);
                    }
                    catch (Exception)
                    {
                        // Best-effort, like the file itself: the next tick tries again.
                    }
                    finally
                    {
                        Interlocked.Exchange(ref this.refreshing, 0);
                    }
                },
                null,
                TimeSpan.Zero,
                period);
        }
    }

    /// <summary>
    /// Reads every tracked stage's declaration, drops the holders whose jobs ended
    /// or whose limit passed, and publishes the holders left, oldest declaration first.
    /// </summary>
    public IReadOnlyList<LaneHolder> Refresh(Func<BackgroundJob, bool> isDone, DateTimeOffset now)
    {
        var all = this.OtherHolders(string.Empty, isDone, now)
            .OrderBy(h => h.Since)
            .ThenBy(h => h.WorkItemId, StringComparer.Ordinal)
            .ToList();
        this.lanes = all;
        this.Publish(now);
        return all;
    }

    /// <summary>
    /// Remembers that <paramref name="workItemId"/> works in <paramref name="workspace"/>,
    /// so a declaration written there during its agent turn holds the slot at once.
    /// </summary>
    public void Track(string workItemId, string workspace)
    {
        if (!string.IsNullOrEmpty(workItemId) && !string.IsNullOrEmpty(workspace)) this.workspaces[workItemId] = workspace;
    }

    /// <summary>
    /// Records that <paramref name="workItemId"/>'s gate chain (<paramref name="stage"/>)
    /// runs from <paramref name="now"/> until the returned handle is disposed, and
    /// publishes the running chains to the status file.
    /// </summary>
    public IDisposable EnterGates(string workItemId, string stage, DateTimeOffset now)
    {
        var entry = new RunningGates(workItemId, stage, now);
        this.gates[workItemId] = entry;
        this.Publish(now);
        return new GateHandle(this, entry);
    }

    /// <summary>The gate chains running now, oldest first.</summary>
    public IReadOnlyList<RunningGates> RunningGateChains() =>
        this.gates.Values.OrderBy(g => g.StartedAt).ThenBy(g => g.WorkItemId, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Records <paramref name="workItemId"/>'s declaration in <paramref name="workspace"/>:
    /// the stage holds the slot when the declaration parses, has a job still running and
    /// is inside its limit, and is released otherwise. Returns true when it holds.
    /// </summary>
    public bool ClaimFromWorkspace(string workItemId, string workspace, Func<BackgroundJob, bool> isDone, DateTimeOffset now)
    {
        this.Track(workItemId, workspace);
        var wait = this.readDeclaration(workspace);
        if (wait is not null && wait.HoldsMachine && IsRunning(wait, isDone, now))
        {
            this.holders[workItemId] = wait;
            return true;
        }

        this.Release(workItemId);
        return false;
    }

    /// <summary>
    /// Records that <paramref name="workItemId"/> runs the lanes <paramref name="wait"/>
    /// declares; a declaration that does not say it holds the machine claims nothing.
    /// </summary>
    public void Claim(string workItemId, BackgroundWait wait)
    {
        if (wait.HoldsMachine) this.holders[workItemId] = wait;
    }

    /// <summary>Releases <paramref name="workItemId"/>'s hold, if it has one.</summary>
    public void Release(string workItemId) => this.holders.TryRemove(workItemId, out _);

    /// <summary>
    /// The stages other than <paramref name="workItemId"/> that hold the slot now, each
    /// with the jobs still running. A holder whose jobs have all ended, or whose limit
    /// has passed, is released.
    /// </summary>
    public IReadOnlyList<LaneHolder> OtherHolders(string workItemId, Func<BackgroundJob, bool> isDone, DateTimeOffset now)
    {
        // A stage whose agent declared running jobs holds the slot from that moment,
        // before Forge's hold on it starts.
        foreach (var (id, workspace) in this.workspaces)
        {
            if (string.Equals(id, workItemId, StringComparison.Ordinal) || this.holders.ContainsKey(id)) continue;
            var declared = this.readDeclaration(workspace);
            if (declared is not null && declared.HoldsMachine && IsRunning(declared, isDone, now)) this.holders.TryAdd(id, declared);
        }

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
                result.Add(new LaneHolder(id, wait.Reason, running, wait.Workspace, wait.WrittenAt));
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

    private void Leave(RunningGates entry)
    {
        // Only the chain this handle entered: a newer chain of the same stage stays.
        if (this.gates.TryRemove(new KeyValuePair<string, RunningGates>(entry.WorkItemId, entry))) this.Publish(DateTimeOffset.UtcNow);
    }

    /// <summary>Writes the running gate chains to the status file; best-effort.</summary>
    private void Publish(DateTimeOffset now)
    {
        if (this.statusPath is null) return;
        lock (this.statusLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(this.statusPath)!);
                var json = JsonSerializer.Serialize(new
                {
                    updatedAt = now,
                    hostPid = Environment.ProcessId,
                    gates = this.RunningGateChains().Select(g => new { workItemId = g.WorkItemId, stage = g.Stage, startedAt = g.StartedAt }),
                    lanes = this.lanes.Select(h => new { workItemId = h.WorkItemId, workspace = h.Workspace, since = h.Since, reason = h.Reason, running = h.Running }),
                });
                var temp = this.statusPath + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, this.statusPath, overwrite: true);
            }
            catch (IOException)
            {
                // A reader holding the file open; the next change writes it again.
            }
            catch (UnauthorizedAccessException)
            {
                // Same: best-effort.
            }
        }
    }

    private sealed class GateHandle(MachineLaneSlot slot, RunningGates entry) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 0) slot.Leave(entry);
        }
    }
}

/// <summary>A gate chain running on this host.</summary>
/// <param name="WorkItemId">The workstream whose gates run.</param>
/// <param name="Stage">Which gate chain: the iteration's, post-pass, and so on.</param>
/// <param name="StartedAt">When it passed the lane slot and started.</param>
public sealed record RunningGates(string WorkItemId, string Stage, DateTimeOffset StartedAt);

/// <summary>A stage that holds the lane slot.</summary>
/// <param name="WorkItemId">The holding workstream.</param>
/// <param name="Reason">What its agent said the background work is.</param>
/// <param name="Running">The declared jobs still running.</param>
/// <param name="Workspace">The worktree its declaration is in.</param>
/// <param name="Since">When its declaration was written: lane runners queue in this order.</param>
public sealed record LaneHolder(string WorkItemId, string Reason, IReadOnlyList<string> Running, string Workspace = "", DateTimeOffset Since = default);

/// <summary>How a gate's wait for the lane slot ended.</summary>
/// <param name="Waited">True when another stage held the slot and the gate waited.</param>
/// <param name="TimedOut">True when the gate stopped waiting at its limit with the slot still held.</param>
/// <param name="StillHolding">The holders when the wait ended; empty unless it timed out.</param>
/// <param name="Duration">How long the gate waited.</param>
public sealed record LaneWaitOutcome(bool Waited, bool TimedOut, IReadOnlyList<LaneHolder> StillHolding, TimeSpan Duration);