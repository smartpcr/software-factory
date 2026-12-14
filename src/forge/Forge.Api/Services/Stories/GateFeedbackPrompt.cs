// -----------------------------------------------------------------------
// <copyright file="GateFeedbackPrompt.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Forge.Api.Services.Stories.E2e;

/// <summary>
/// The text a gen/eval loop gives its agents about Forge's gates: where a gate
/// failure came from, how many more the stage may take, what a test gate stopped
/// at its time limit was running, and, for an E2E stage, the gate a pass must
/// still clear.
///
/// <para>harness of hci:HUB-E2E-PORT stage 7.4-e2e, 2026-12-14: the evaluator gave
/// a pass to a suite it had itself timed at 37 minutes; the test gate, limited to
/// 8, stopped it twice. The generator was then told the test suite failed, to
/// read "the failing test and the assertion that fired" (no test had failed), and
/// that it was "0 of 3" failed gates while the stage had used one of its three
/// rejected passes.</para>
/// </summary>
public static class GateFeedbackPrompt
{
    /// <summary>The start of the line the gate log gets before a command's second run (StoryBuildRunner.SecondRunLogLine).</summary>
    public const string SecondRunLogMarker = "==== Forge: this command was killed at its";

    /// <summary>The most of a gate log read for a timed-out run's tests.</summary>
    private const int MaxLogChars = 4 * 1024 * 1024;

    /// <summary>The most still-running tests named.</summary>
    private const int MaxNamed = 12;

    /// <summary>What a test gate's output shows of its tests when the gate stopped it at its time limit.</summary>
    /// <param name="StillRunning">Tests that started and had not finished: libtest's "has been running for over N seconds", or dotnet test projects with no result line.</param>
    /// <param name="Passed">Tests reported passed before the stop.</param>
    /// <param name="Failed">Tests reported failed before the stop.</param>
    public sealed record TimeoutTests(IReadOnlyList<string> StillRunning, int Passed, IReadOnlyList<string> Failed);

    /// <summary>A time limit in words: "8 minutes", "90 seconds".</summary>
    public static string LimitText(TimeSpan limit) =>
        limit >= TimeSpan.FromMinutes(1)
            ? $"{limit.TotalMinutes:0.#} minute{(limit.TotalMinutes == 1 ? string.Empty : "s")}"
            : $"{limit.TotalSeconds:0.#} seconds";

    /// <summary>
    /// The tests a timed-out gate run was on. Reads the gate log when there is one
    /// (only its last run, after <see cref="SecondRunLogMarker"/>), else the error
    /// summary's tail.
    /// </summary>
    public static TimeoutTests ReadTimeoutTests(string? errorSummary, string? logPath)
    {
        var log = ReadLogTail(logPath);
        var fromLog = log is null ? null : ReadTimeoutTestsFromText(LastRun(log));
        if (fromLog is not null && (fromLog.StillRunning.Count > 0 || fromLog.Passed > 0 || fromLog.Failed.Count > 0))
        {
            return fromLog;
        }

        return ReadTimeoutTestsFromText(errorSummary);
    }

    /// <summary>The tests one run's output shows as still running, passed and failed.</summary>
    public static TimeoutTests ReadTimeoutTestsFromText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new TimeoutTests([], 0, []);
        }

        var run = TestRunOutput.Parse(text);
        var tests = run?.Tests ?? [];
        var running = tests
            .Where(t => t.Status == TestRunOutput.Statuses.Running)
            .Select(t => TestRunOutput.LeafName(t.Name))
            .Concat(GateTimeoutReport.UnfinishedAssemblies(text))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var failed = tests
            .Where(t => t.Status == TestRunOutput.Statuses.Failed)
            .Select(t => TestRunOutput.LeafName(t.Name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return new TimeoutTests(running, tests.Count(t => t.Status == TestRunOutput.Statuses.Passed), failed);
    }

    /// <summary>
    /// The sentence that opens the generator's gate-failure block: which iteration's
    /// code the gate ran on, and when. <paramref name="failedIter"/> 0 means unknown.
    /// </summary>
    public static string Origin(string stage, string gateNoun, int failedIter, bool postPass, int currentIter)
    {
        var code = failedIter > 0 ? $"your iteration {failedIter} code" : "your last code";
        if (!postPass)
        {
            return $"Forge's {stage} gate ran on {code}, and it {gateNoun}.";
        }

        var sb = new StringBuilder();
        sb.Append($"The evaluator passed {code}; Forge's {stage} gate then ran on it, and it {gateNoun}, so the pass was rejected.");
        if (failedIter > 0 && failedIter < currentIter - 1)
        {
            sb.Append($" The gate has not run since iteration {failedIter}: Forge runs it only after the evaluator passes, so this is still the latest gate result, not a result for your iteration {currentIter - 1} changes.");
        }

        return sb.ToString();
    }

    /// <summary>
    /// How many more failures of this kind the stage takes. A post-pass failure counts
    /// rejected passes; a per-iteration one counts failed iterations in a row: for a
    /// build or quality failure, the build and quality failures in a row, which is
    /// the count that stops the stage (<see cref="GateFailureStreak"/>).
    /// </summary>
    public static string AttemptLine(string stage, bool postPass, int consecutive, int threshold, int recoveryAttempts, int maxRecovery, int testTimeoutsInARow = 0)
    {
        if (!postPass && stage == "test" && testTimeoutsInARow > 0)
        {
            return $"Iterations in a row whose test gate was stopped at its time limit: {testTimeoutsInARow} of {threshold}. At {threshold} the stage stalls for the operator. A test gate that finishes, even red, does not stop the stage.";
        }

        if (postPass)
        {
            return stage == "test"
                ? $"Passes rejected by Forge's gates so far: {recoveryAttempts} of {maxRecovery}. A red test gate does not stop the stage, but no pass is accepted, and no PR opens, until it is green."
                : $"Passes rejected by Forge's gates so far: {recoveryAttempts} of {maxRecovery}. At {maxRecovery} the stage stalls for the operator.";
        }

        return stage == "test"
            ? $"Iterations in a row with a red gate: {consecutive}. A red test gate does not stop the stage, but no pass is accepted while it is red."
            : $"Iterations in a row with a red build or quality gate: {consecutive} of {threshold}. At {threshold} the stage stalls for the operator. A red test gate is not counted.";
    }

    /// <summary>The facts of a test gate stopped at its limit, for the generator's gate-failure block.</summary>
    public static IReadOnlyList<string> TimeoutFacts(TimeSpan limit, bool ranTwice, TimeoutTests tests)
    {
        var lines = new List<string>
        {
            ranTwice
                ? $"The gate stopped the command at its time limit of {LimitText(limit)} twice: once beside other work at below-normal priority, then again alone at normal priority. Machine load does not explain it."
                : $"The gate stopped the command at its time limit of {LimitText(limit)}.",
            tests.Failed.Count == 0
                ? $"No test failed: {tests.Passed} passed before the stop. The run as a whole takes longer than {LimitText(limit)}."
                : $"{tests.Passed} passed and {tests.Failed.Count} failed before the stop: {string.Join(", ", tests.Failed.Take(MaxNamed))}.",
        };
        if (tests.StillRunning.Count > 0)
        {
            var named = string.Join(", ", tests.StillRunning.Take(MaxNamed));
            var more = tests.StillRunning.Count > MaxNamed ? $" and {tests.StillRunning.Count - MaxNamed} more" : string.Empty;
            lines.Add($"Still running when it was stopped: {named}{more}.");
        }
        else
        {
            lines.Add("The output does not show which tests were still running when it was stopped.");
        }

        return lines;
    }

    /// <summary>How to fix a test gate stopped at its limit. Not an assertion to fix: the run must fit.</summary>
    public static IReadOnlyList<string> TimeoutFixHints(string command, TimeSpan limit)
    {
        var limitText = LimitText(limit);
        return
        [
            $"  1. There is no failing assertion to read: the run as a whole does not finish within {limitText}. Time `{command}` yourself and find where the time goes; start with the tests still running when it was stopped.",
            "  2. Make the run fit: share expensive setup between tests, run independent slow work in parallel, and remove repeated work. If a scenario needs a real lab by design, put it behind the lab opt-in the plan defines for lab-only scenarios, and give the reason in your Iteration Summary.",
            "  3. Do NOT delete a scenario, `#[ignore]` it outside that opt-in, or weaken what it checks to make it fit.",
            $"  4. Run `{command}` yourself and confirm it exits 0 well inside {limitText}: the gate runs it at below-normal priority beside other work, so leave headroom.",
        ];
    }

    /// <summary>
    /// The note an E2E stage's evaluator gets about the gate its pass must still
    /// clear: the command, its time limit, and the last time that gate rejected a
    /// pass. Null when the stage has no test command.
    /// </summary>
    /// <param name="testCommand">The stage's test gate command.</param>
    /// <param name="testLimit">The test gate's time limit.</param>
    /// <param name="failedStage">The stage of the last gate failure, or null when no gate has failed in this run.</param>
    /// <param name="failedCommand">The command of the last gate failure.</param>
    /// <param name="failed">The last gate failure's result.</param>
    /// <param name="failedIter">The iteration whose code it ran on; 0 when unknown.</param>
    /// <param name="currentIter">The iteration being scored.</param>
    /// <param name="timeoutTests">What the failure's output shows of its tests, when it timed out.</param>
    public static string? EvaluatorGateNote(
        string? testCommand,
        TimeSpan testLimit,
        string? failedStage,
        string? failedCommand,
        StoryBuildResult? failed,
        int failedIter,
        int currentIter,
        TimeoutTests? timeoutTests)
    {
        if (string.IsNullOrWhiteSpace(testCommand))
        {
            return null;
        }

        var limitText = LimitText(testLimit);
        var sb = new StringBuilder();
        sb.AppendLine("## Forge's test gate for this stage (ground truth, read before you score)");
        sb.AppendLine();
        sb.AppendLine($"When you score a pass, Forge runs `{testCommand}` in this worktree with a time limit of {limitText}. A run stopped at the limit is run once more, alone at normal priority, with the same limit. The pass is accepted only if the command exits 0 within the limit; otherwise the pass is rejected and the stage iterates.");
        sb.AppendLine();
        sb.AppendLine($"So a suite that passes but takes longer than {limitText} does not pass this stage. Do not score a pass unless a run of `{testCommand}` on this code, yours or one the generator recorded with its output, exited 0 well inside {limitText}; quote its time.");

        if (failed is not null && !string.IsNullOrEmpty(failedStage))
        {
            var code = failedIter > 0 ? $"iteration {failedIter}'s code" : "the last passed code";
            sb.AppendLine();
            if (failed.TimedOut)
            {
                sb.AppendLine($"**Last result: the {failedStage} gate rejected the pass of {code}: `{failedCommand}` was stopped at its time limit of {limitText}.**");
                if (timeoutTests is not null)
                {
                    foreach (var line in TimeoutFacts(testLimit, failed.ErrorSummary?.StartsWith("(Second run.", StringComparison.Ordinal) == true, timeoutTests))
                    {
                        sb.AppendLine(line);
                    }
                }
            }
            else
            {
                sb.AppendLine($"**Last result: the {failedStage} gate rejected the pass of {code}: `{failedCommand}` exited {failed.ExitCode} with {failed.ErrorCount} error(s).**");
                if (!string.IsNullOrWhiteSpace(failed.ErrorSummary))
                {
                    var summary = failed.ErrorSummary.Length > 4096 ? failed.ErrorSummary[..4096] + "\n…(truncated)" : failed.ErrorSummary;
                    sb.AppendLine("```");
                    sb.AppendLine(summary);
                    sb.AppendLine("```");
                }
            }

            if (failedIter > 0 && failedIter < currentIter)
            {
                sb.AppendLine($"The gate has not run since. Score iteration {currentIter} on whether it fixes this, with a run you can quote, not on the earlier pass.");
            }
        }

        sb.AppendLine();
        return sb.ToString();
    }

    private static string LastRun(string log)
    {
        var at = log.LastIndexOf(SecondRunLogMarker, StringComparison.Ordinal);
        if (at < 0)
        {
            return log;
        }

        var next = log.IndexOf('\n', at);
        return next < 0 ? string.Empty : log[(next + 1)..];
    }

    private static string? ReadLogTail(string? logPath)
    {
        if (string.IsNullOrEmpty(logPath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxLogChars)
            {
                stream.Seek(-MaxLogChars, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}