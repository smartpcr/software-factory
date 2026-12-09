// -----------------------------------------------------------------------
// <copyright file="ImplRunSlots.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

/// <summary>
/// The run slots of one story's implementation stages: at most <see cref="Capacity"/>
/// stages run at once, and the rest wait. A stage resumed after it stopped (the
/// operator's Retry, or a merged plan revision that resumes a stage waiting on the
/// operator or on the plan) waits ahead of stages that are only starting or
/// continuing, so a stage the operator just unblocked does not queue behind the
/// whole story (harness:DSH-M5 Stage 2.6, 2026-12-08: retried after its tag was
/// pushed, it sat ninth behind eight stages that took the slots at a restart).
/// Within each group, stages are served in the order they asked.
///
/// <para>The capacity can change while stages run: a higher cap lets waiting
/// stages in at once, a lower one takes effect as running stages finish.</para>
/// </summary>
public sealed class ImplRunSlots
{
    private readonly object sync = new();
    private readonly LinkedList<Waiter> resumed = new();
    private readonly LinkedList<Waiter> others = new();
    private int capacity;
    private int running;

    /// <summary>Creates slots for <paramref name="capacity"/> concurrent runs (at least one).</summary>
    public ImplRunSlots(int capacity)
    {
        this.capacity = Math.Max(1, capacity);
    }

    /// <summary>How many stages may run at once.</summary>
    public int Capacity
    {
        get { lock (this.sync) { return this.capacity; } }
    }

    /// <summary>How many stages hold a slot now.</summary>
    public int Running
    {
        get { lock (this.sync) { return this.running; } }
    }

    /// <summary>How many stages wait for a slot, resumed ones included.</summary>
    public int Waiting
    {
        get { lock (this.sync) { return this.resumed.Count + this.others.Count; } }
    }

    /// <summary>How many of the waiting stages are resumed ones, served first.</summary>
    public int WaitingResumed
    {
        get { lock (this.sync) { return this.resumed.Count; } }
    }

    /// <summary>Changes the capacity (at least one) and lets waiting stages in if it grew.</summary>
    public void SetCapacity(int value)
    {
        List<Waiter> admitted;
        lock (this.sync)
        {
            this.capacity = Math.Max(1, value);
            admitted = this.AdmitLocked();
        }

        Complete(admitted);
    }

    /// <summary>
    /// Waits for a slot. A <paramref name="resumedStage"/> waits ahead of every
    /// stage that is not one. Call <see cref="Release"/> once the run ends.
    /// </summary>
    public Task AcquireAsync(bool resumedStage, CancellationToken ct)
    {
        Waiter waiter;
        lock (this.sync)
        {
            var queueEmpty = this.resumed.Count == 0 && (resumedStage || this.others.Count == 0);
            if (this.running < this.capacity && queueEmpty)
            {
                this.running++;
                return Task.CompletedTask;
            }

            waiter = new Waiter();
            var queue = resumedStage ? this.resumed : this.others;
            waiter.Node = queue.AddLast(waiter);
            waiter.Queue = queue;
        }

        if (ct.CanBeCanceled)
        {
            waiter.Registration = ct.Register(() => this.Cancel(waiter, ct));
        }

        return waiter.Completion.Task;
    }

    /// <summary>Frees the slot a finished run held and lets the next waiting stage in.</summary>
    public void Release()
    {
        List<Waiter> admitted;
        lock (this.sync)
        {
            if (this.running > 0)
            {
                this.running--;
            }

            admitted = this.AdmitLocked();
        }

        Complete(admitted);
    }

    private static void Complete(List<Waiter> admitted)
    {
        foreach (var waiter in admitted)
        {
            waiter.Registration.Dispose();
            waiter.Completion.TrySetResult();
        }
    }

    private List<Waiter> AdmitLocked()
    {
        var admitted = new List<Waiter>();
        while (this.running < this.capacity)
        {
            var node = this.resumed.First ?? this.others.First;
            if (node is null)
            {
                break;
            }

            node.List!.Remove(node);
            node.Value.Queue = null;
            this.running++;
            admitted.Add(node.Value);
        }

        return admitted;
    }

    private void Cancel(Waiter waiter, CancellationToken ct)
    {
        lock (this.sync)
        {
            if (waiter.Queue is null)
            {
                return; // already admitted
            }

            waiter.Queue.Remove(waiter.Node!);
            waiter.Queue = null;
        }

        waiter.Completion.TrySetCanceled(ct);
    }

    private sealed class Waiter
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinkedListNode<Waiter>? Node { get; set; }

        public LinkedList<Waiter>? Queue { get; set; }

        public CancellationTokenRegistration Registration { get; set; }
    }
}
