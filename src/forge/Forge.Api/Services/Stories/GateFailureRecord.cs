// -----------------------------------------------------------------------
// <copyright file="GateFailureRecord.cs" company="Microsoft Corp.">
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
/// The gate failure a gen/eval loop carries into its next iteration, kept on the
/// stage's transcript so a new run of the loop starts with it.
///
/// <para>The loop held it only in memory. hci:HUB-E2E-PORT stage 7.4-e2e,
/// 2026-12-14: the test gate rejected iteration 2's pass at 1:28 PM after
/// stopping the suite at its 8-minute limit twice; Forge.Api restarted at 2:27 PM
/// during iteration 3, and the new run's generator and evaluator were told of no
/// failure at all, and its count of rejected passes was back at 0.</para>
///
/// <para>A run of the loop records <see cref="CarriedKind"/> each time it takes a
/// gate failure into the next iteration and <see cref="ClearedKind"/> when that
/// failure no longer stands (a gate chain passed). A new run takes the failure
/// back when the newer of the two is <see cref="CarriedKind"/>, and its counts
/// too unless the operator clicked Retry since, which gives the stage a new set
/// of attempts. Restart deletes the stage's transcript, so it starts clean.</para>
/// </summary>
/// <param name="Stage">One of <c>build</c>, <c>quality</c>, <c>test</c>.</param>
/// <param name="Command">The command that failed.</param>
/// <param name="Iter">The iteration whose code it ran on.</param>
/// <param name="PostPass">True when it ran after the evaluator passed, not per iteration.</param>
/// <param name="ExitCode">The command's exit code.</param>
/// <param name="ErrorCount">Error lines Forge counted.</param>
/// <param name="WarningCount">Warning lines Forge counted.</param>
/// <param name="ErrorSummary">The error summary given to the agents.</param>
/// <param name="DurationSec">How long the gate took.</param>
/// <param name="TimedOut">True when the gate stopped the command at its time limit.</param>
/// <param name="LogPath">The gate log on disk, when there is one.</param>
/// <param name="LogRelPath">The gate log's worktree-relative path.</param>
/// <param name="ConsecutiveGateFailure">Iterations in a row with a red per-iteration gate, when it was recorded.</param>
/// <param name="PostPassRecoveryAttempts">Passes rejected by the post-pass gate, when it was recorded.</param>
public sealed record GateFailureRecord(
    string Stage,
    string Command,
    int Iter,
    bool PostPass,
    int ExitCode,
    int ErrorCount,
    int WarningCount,
    string? ErrorSummary,
    double DurationSec,
    bool TimedOut,
    string? LogPath,
    string? LogRelPath,
    int ConsecutiveGateFailure,
    int PostPassRecoveryAttempts)
{
    /// <summary>The transcript event that records a failure carried into the next iteration.</summary>
    public const string CarriedKind = "task.gate.failure-carried";

    /// <summary>The transcript event that records the carried failure no longer stands.</summary>
    public const string ClearedKind = "task.gate.failure-cleared";

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Of <see cref="ConsecutiveGateFailure"/>, the build and quality failures in a
    /// row when it was recorded: the count that stops the stage
    /// (<see cref="GateFailureStreak"/>). 0 in a record written before the loop kept it.
    /// </summary>
    public int ConsecutiveHardGateFailure { get; init; }

    /// <summary>
    /// The iterations in a row whose per-iteration test gate was stopped at its time
    /// limit when it was recorded (<see cref="GateFailureStreak.NextTestTimeouts"/>).
    /// 0 in a record written before the loop kept it.
    /// </summary>
    public int ConsecutiveTestTimeouts { get; init; }

    /// <summary>The record of <paramref name="result"/> with the loop's counts at the time.</summary>
    public static GateFailureRecord From(
        string stage, string command, int iter, bool postPass, StoryBuildResult result, int consecutiveGateFailure, int postPassRecoveryAttempts) =>
        new(
            stage,
            command,
            iter,
            postPass,
            result.ExitCode,
            result.ErrorCount,
            result.WarningCount,
            result.ErrorSummary,
            result.Duration.TotalSeconds,
            result.TimedOut,
            result.LogPath,
            result.LogRelPath,
            consecutiveGateFailure,
            postPassRecoveryAttempts);

    /// <summary>The gate result this record holds, as the loop's prompts read it.</summary>
    public StoryBuildResult ToResult() =>
        new(
            Success: false,
            ExitCode: this.ExitCode,
            ErrorCount: this.ErrorCount,
            WarningCount: this.WarningCount,
            ErrorSummary: this.ErrorSummary ?? string.Empty,
            Duration: TimeSpan.FromSeconds(Math.Max(0, this.DurationSec)),
            TimedOut: this.TimedOut,
            LogPath: this.LogPath,
            LogRelPath: this.LogRelPath);

    /// <summary>Reads a <see cref="CarriedKind"/> payload; null when it names no stage or command.</summary>
    public static GateFailureRecord? Parse(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            var record = JsonSerializer.Deserialize<GateFailureRecord>(payloadJson, ReadOptions);
            return record is null || string.IsNullOrWhiteSpace(record.Stage) || string.IsNullOrWhiteSpace(record.Command)
                ? null
                : record;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The failure a new run of <paramref name="workItemId"/> takes back: the newest
    /// <see cref="CarriedKind"/> when no <see cref="ClearedKind"/> is newer. Null when
    /// none stands. <see cref="Outstanding.RetriedSince"/> is true when the operator
    /// clicked Retry after it was recorded.
    /// </summary>
    public static async Task<Outstanding?> FindOutstandingAsync(ProductDbContext db, string workItemId, CancellationToken ct)
    {
        var row = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == workItemId && (e.Kind == CarriedKind || e.Kind == ClearedKind))
            .OrderByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        if (row is null || !string.Equals(row.Kind, CarriedKind, StringComparison.Ordinal) || Parse(row.PayloadJson) is not { } record)
        {
            return null;
        }

        var retried = await db.TaskTranscriptEvents.AsNoTracking()
            .AnyAsync(e => e.WorkItemId == workItemId && e.Kind == StorySpawnOrchestrator.OperatorRetryKind && e.Id > row.Id, ct);
        return new Outstanding(record, retried);
    }

    /// <summary>A failure that still stands for a new run of the loop.</summary>
    /// <param name="Failure">The recorded failure.</param>
    /// <param name="RetriedSince">True when the operator clicked Retry after it was recorded.</param>
    public sealed record Outstanding(GateFailureRecord Failure, bool RetriedSince);
}