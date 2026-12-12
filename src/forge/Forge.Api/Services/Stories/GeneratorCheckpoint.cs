// -----------------------------------------------------------------------
// <copyright file="GeneratorCheckpoint.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// A finished generator turn, saved before its evaluator runs, so a restart of
/// Forge.Api in between resumes the iteration at its evaluator instead of
/// paying for the generator turn again.
/// <para>
/// The deliverable loop resumes from the last scored iteration, so a turn that
/// committed and passed its gates but was never scored was run again from the
/// generator (hci:HUB-E2E 8.6a1 iteration 5, 2026-12-11: a $22.56 turn and an
/// 87-minute lane wait were thrown away when the 4:00 PM restart hit its
/// evaluator one minute in).
/// </para>
/// <para>
/// The checkpoint is a transcript row of kind <see cref="Kind"/>. It is used
/// only when it is for the iteration being started, by the same generator, no
/// deliverable row has been written for that iteration or a later one, it is
/// younger than <see cref="MaxAge"/>, and the worktree still holds exactly the
/// content the turn left (<see cref="WorktreeContentTree"/>, outside
/// <c>.forge/</c>). Anything else runs the generator as before.
/// </para>
/// </summary>
public static class GeneratorCheckpoint
{
    /// <summary>The transcript kind of a saved checkpoint.</summary>
    public const string Kind = "task.generator.checkpoint";

    /// <summary>The transcript kind emitted when a checkpoint replaces a generator turn.</summary>
    public const string ReplayedKind = "task.generator.replayed";

    /// <summary>The cap on the saved output and reasoning text, in characters.</summary>
    public const int MaxTextChars = 256 * 1024;

    /// <summary>A checkpoint older than this is not replayed.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(48);

    /// <summary>
    /// Saves a finished generator turn for <paramref name="workItemId"/>.
    /// </summary>
    /// <param name="db">The product database.</param>
    /// <param name="workItemId">The work item the turn belongs to.</param>
    /// <param name="state">The turn and the loop state the evaluator reads.</param>
    /// <param name="at">When the turn finished.</param>
    /// <param name="ct">Cancels the write.</param>
    public static async Task SaveAsync(
        ProductDbContext db, string workItemId, State state, DateTimeOffset at, CancellationToken ct)
    {
        var capped = state with
        {
            Output = state.Output with
            {
                OutputText = Cap(state.Output.OutputText) ?? string.Empty,
                ReasoningText = Cap(state.Output.ReasoningText),
                Replayed = false,
            },
        };
        db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow
        {
            WorkItemId = workItemId,
            Kind = Kind,
            AgentId = state.GeneratorAgentId,
            PayloadJson = JsonSerializer.Serialize(capped),
            At = at,
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The checkpoint to replay for <paramref name="iter"/>, or null when the
    /// generator must run. Checks everything except the worktree content,
    /// which <see cref="WorktreeMatchesAsync"/> checks.
    /// </summary>
    /// <param name="db">The product database.</param>
    /// <param name="workItemId">The work item being resumed.</param>
    /// <param name="iter">The iteration about to start.</param>
    /// <param name="generatorAgentId">The generator of this run.</param>
    /// <param name="now">The current time.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<Saved?> FindAsync(
        ProductDbContext db, string workItemId, int iter, string generatorAgentId, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == workItemId && e.Kind == Kind)
            .OrderByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        if (row is null || now - row.At > MaxAge)
        {
            return null;
        }

        State? state;
        try
        {
            state = JsonSerializer.Deserialize<State>(row.PayloadJson);
        }
        catch (JsonException)
        {
            return null;
        }

        if (state is null
            || state.Iter != iter
            || !string.Equals(state.GeneratorAgentId, generatorAgentId, StringComparison.Ordinal)
            || string.IsNullOrEmpty(state.Tree))
        {
            return null;
        }

        // A row for this iteration or a later one means the turn was graded, or
        // stopped for a plan gap; numbering after a reopen only moves forward.
        var graded = await db.Deliverables.AsNoTracking()
            .AnyAsync(d => d.WorkItemId == workItemId && d.Iter >= iter, ct);
        return graded ? null : new Saved(state, row.At);
    }

    /// <summary>
    /// True when the worktree holds the content the checkpointed turn left,
    /// ignoring <c>.forge/</c>; false when it differs or git fails.
    /// </summary>
    /// <param name="workspace">The worktree root.</param>
    /// <param name="tree">The checkpoint's content tree.</param>
    /// <param name="ct">Cancels the git calls.</param>
    public static async Task<bool> WorktreeMatchesAsync(string workspace, string tree, CancellationToken ct)
    {
        var now = await WorktreeContentTree.TreeAsync(workspace, ct);
        if (now is null)
        {
            return false;
        }

        if (string.Equals(now, tree, StringComparison.Ordinal))
        {
            return true;
        }

        var changed = await WorktreeContentTree.ChangedAsync(workspace, tree, now, ct);
        return changed is { Count: 0 };
    }

    private static string? Cap(string? text) =>
        text is { Length: > MaxTextChars }
            ? string.Concat(text.AsSpan(0, MaxTextChars), "\n…[truncated by Forge's generator checkpoint]")
            : text;

    /// <summary>A finished generator turn and the loop state its evaluator reads.</summary>
    /// <param name="Iter">The iteration the turn ran in.</param>
    /// <param name="GeneratorAgentId">The generator agent.</param>
    /// <param name="Tree">The worktree's content tree after the turn and its gates.</param>
    /// <param name="LastGreenGateSha">The HEAD the turn's green gate chain ran on, if any.</param>
    /// <param name="SteeringReadAt">When the turn read the operator's steering directives.</param>
    /// <param name="Output">The turn's output, cost and usage.</param>
    public sealed record State(
        int Iter,
        string GeneratorAgentId,
        string? Tree,
        string? LastGreenGateSha,
        DateTimeOffset? SteeringReadAt,
        GeneratorRunOutput Output);

    /// <summary>A saved checkpoint and when it was saved.</summary>
    /// <param name="State">The saved turn.</param>
    /// <param name="At">When it was saved.</param>
    public sealed record Saved(State State, DateTimeOffset At);
}