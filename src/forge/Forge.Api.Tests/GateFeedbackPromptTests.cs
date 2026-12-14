// -----------------------------------------------------------------------
// <copyright file="GateFeedbackPromptTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.IO;
using System.Linq;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// What the gen/eval loop tells its agents about Forge's gates. Regression for
/// hci:HUB-E2E-PORT stage 7.4-e2e (2026-12-14): the evaluator passed a suite it had
/// timed at 37 minutes against an 8-minute test gate, which then stopped it twice.
/// The generator was told to read "the failing test and the assertion that fired"
/// (no test had failed) and that it was "0 of 3" failed gates after one of its
/// three rejected passes.
/// </summary>
public sealed class GateFeedbackPromptTests
{
    private const string Command = "cargo test --features e2e cpi_black_box_suites_cpi_install_and_he_e10_on_rr0304";

    // The error summary of the real second run, trimmed.
    private const string Summary =
        "(Second run. The first was killed at the 8-minute limit while it shared the machine at below-normal priority; this one ran at normal priority with no other second run beside it, so machine load does not explain it.)\n"
        + "`" + Command + "` timed out after 8.0min in 'E:\\work\\os\\os-context\\.worktree\\stage-7.4'\n"
        + "\n"
        + "Last output before kill:\n"
        + "test cpi_black_box_suites_cpi_install_and_he_e10_on_rr0304::he_e12_pester_set_comparison ... ok\n"
        + "test cpi_black_box_suites_cpi_install_and_he_e10_on_rr0304::he_e10_outcome_from_step_events ... ok\n"
        + "test cpi_black_box_suites_cpi_install_and_he_e10_on_rr0304::compute_series_replays_through_74 has been running for over 60 seconds\n"
        + "test cpi_black_box_suites_cpi_install_and_he_e10_on_rr0304::cpi_run_case_contract_against_the_compute_clone has been running for over 60 seconds\n"
        + "test cpi_black_box_suites_cpi_install_and_he_e10_on_rr0304::offline_he_e12_for_compute has been running for over 60 seconds\n"
        + "test cpi_black_box_suites_cpi_install_and_he_e10_on_rr0304::cpi_run_case_contract_against_the_compute_clone ... ok\n";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(8);

    private static StoryBuildResult TimedOut() =>
        new(Success: false, ExitCode: -1, ErrorCount: 0, WarningCount: 0, ErrorSummary: Summary, Duration: TimeSpan.FromSeconds(960.33), TimedOut: true);

    [Fact]
    public void ReadTimeoutTests_Names_The_Tests_Still_Running_And_Counts_The_Passes()
    {
        var tests = GateFeedbackPrompt.ReadTimeoutTestsFromText(Summary);

        // A test that reported "ok" after "running for over 60 seconds" finished.
        Assert.Equal(new[] { "compute_series_replays_through_74", "offline_he_e12_for_compute" }, tests.StillRunning.OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(3, tests.Passed);
        Assert.Empty(tests.Failed);
    }

    [Fact]
    public void ReadTimeoutTests_Reads_Only_The_Last_Run_Of_The_Log()
    {
        var log = Path.Combine(Path.GetTempPath(), $"gate-{Guid.NewGuid():N}.log");
        try
        {
            File.WriteAllText(
                log,
                "test suite::first_run_only has been running for over 60 seconds\n"
                + GateFeedbackPrompt.SecondRunLogMarker + " 8-minute limit ... ====\n"
                + "test suite::a ... ok\n"
                + "test suite::slow has been running for over 60 seconds\n");

            var tests = GateFeedbackPrompt.ReadTimeoutTests(Summary, log);

            Assert.Equal(new[] { "slow" }, tests.StillRunning);
            Assert.Equal(1, tests.Passed);
        }
        finally
        {
            File.Delete(log);
        }
    }

    [Fact]
    public void ReadTimeoutTests_Falls_Back_To_The_Summary_Without_A_Log()
    {
        var tests = GateFeedbackPrompt.ReadTimeoutTests(Summary, Path.Combine(Path.GetTempPath(), "no-such-gate.log"));
        Assert.Equal(2, tests.StillRunning.Count);
    }

    [Fact]
    public void Timeout_Hints_Do_Not_Send_The_Agent_Looking_For_A_Failing_Assertion()
    {
        var hints = string.Join("\n", GateFeedbackPrompt.TimeoutFixHints(Command, Limit));

        Assert.Contains("There is no failing assertion to read", hints);
        Assert.Contains("does not finish within 8 minutes", hints);
        Assert.Contains("lab opt-in", hints);
        Assert.Contains("Do NOT delete a scenario", hints);
        Assert.DoesNotContain("assertion that fired", hints);
    }

    [Fact]
    public void Timeout_Facts_Say_No_Test_Failed_And_Name_The_Running_Tests()
    {
        var facts = string.Join("\n", GateFeedbackPrompt.TimeoutFacts(Limit, ranTwice: true, GateFeedbackPrompt.ReadTimeoutTestsFromText(Summary)));

        Assert.Contains("time limit of 8 minutes twice", facts);
        Assert.Contains("No test failed: 3 passed before the stop", facts);
        Assert.Contains("compute_series_replays_through_74", facts);
        Assert.Contains("offline_he_e12_for_compute", facts);
    }

    [Fact]
    public void Origin_Names_The_Iteration_The_Gate_Ran_On()
    {
        Assert.Equal(
            "Forge's build gate ran on your iteration 4 code, and it DID NOT COMPILE.",
            GateFeedbackPrompt.Origin("build", "DID NOT COMPILE", failedIter: 4, postPass: false, currentIter: 5));

        var postPass = GateFeedbackPrompt.Origin("test", "FAILED", failedIter: 2, postPass: true, currentIter: 3);
        Assert.StartsWith("The evaluator passed your iteration 2 code; Forge's test gate then ran on it", postPass);
        Assert.DoesNotContain("has not run since", postPass);
    }

    [Fact]
    public void Origin_Says_When_A_Post_Pass_Result_Is_Older_Than_The_Last_Iteration()
    {
        // A qa-e2e stage has no per-iteration gate: iteration 4 sees iteration 2's
        // result, and must not be told it is about its iteration 3 changes.
        var text = GateFeedbackPrompt.Origin("test", "FAILED", failedIter: 2, postPass: true, currentIter: 4);

        Assert.Contains("your iteration 2 code", text);
        Assert.Contains("The gate has not run since iteration 2", text);
        Assert.Contains("not a result for your iteration 3 changes", text);
    }

    [Fact]
    public void AttemptLine_Counts_Rejected_Passes_For_A_Post_Pass_Failure()
    {
        var test = GateFeedbackPrompt.AttemptLine("test", postPass: true, consecutive: 0, threshold: 3, recoveryAttempts: 1, maxRecovery: 3);
        Assert.Contains("Passes rejected by Forge's gates so far: 1 of 3", test);
        Assert.Contains("does not stop the stage", test);
        Assert.DoesNotContain("0 of 3", test);

        var build = GateFeedbackPrompt.AttemptLine("build", postPass: true, consecutive: 0, threshold: 3, recoveryAttempts: 2, maxRecovery: 3);
        Assert.Contains("2 of 3. At 3 the stage stalls", build);
    }

    [Fact]
    public void AttemptLine_Counts_Failed_Iterations_For_A_Per_Iteration_Failure()
    {
        Assert.Contains(
            "Iterations in a row with a red build or quality gate: 2 of 3. At 3 the stage stalls",
            GateFeedbackPrompt.AttemptLine("quality", postPass: false, consecutive: 2, threshold: 3, recoveryAttempts: 0, maxRecovery: 3));
        Assert.Contains(
            "does not stop the stage",
            GateFeedbackPrompt.AttemptLine("test", postPass: false, consecutive: 4, threshold: 3, recoveryAttempts: 0, maxRecovery: 3));
    }

    [Fact]
    public void Evaluator_Note_States_The_Gate_And_Its_Limit_Before_Any_Failure()
    {
        var note = GateFeedbackPrompt.EvaluatorGateNote(Command, Limit, null, null, null, 0, 1, null);

        Assert.NotNull(note);
        Assert.Contains($"Forge runs `{Command}` in this worktree with a time limit of 8 minutes", note);
        Assert.Contains("a suite that passes but takes longer than 8 minutes does not pass this stage", note);
        Assert.DoesNotContain("Last result", note);
    }

    [Fact]
    public void Evaluator_Note_Reports_The_Last_Timeout_And_That_The_Gate_Has_Not_Run_Since()
    {
        var note = GateFeedbackPrompt.EvaluatorGateNote(
            Command, Limit, "test", Command, TimedOut(), failedIter: 2, currentIter: 3, GateFeedbackPrompt.ReadTimeoutTestsFromText(Summary));

        Assert.NotNull(note);
        Assert.Contains("rejected the pass of iteration 2's code", note);
        Assert.Contains("was stopped at its time limit of 8 minutes", note);
        Assert.Contains("No test failed", note);
        Assert.Contains("offline_he_e12_for_compute", note);
        Assert.Contains("The gate has not run since. Score iteration 3 on whether it fixes this", note);
    }

    [Fact]
    public void Evaluator_Note_Quotes_A_Failing_Run()
    {
        var failed = new StoryBuildResult(false, 101, 1, 0, "test suite::a ... FAILED\nassertion failed: left == right", TimeSpan.FromSeconds(40), TimedOut: false);

        var note = GateFeedbackPrompt.EvaluatorGateNote(Command, Limit, "test", Command, failed, 2, 3, null);

        Assert.Contains("exited 101 with 1 error(s)", note);
        Assert.Contains("assertion failed: left == right", note);
    }

    [Fact]
    public void Evaluator_Note_Is_Null_Without_A_Test_Command()
    {
        Assert.Null(GateFeedbackPrompt.EvaluatorGateNote(null, Limit, null, null, null, 0, 1, null));
    }
}