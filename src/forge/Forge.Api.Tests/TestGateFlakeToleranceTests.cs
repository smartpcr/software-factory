// -----------------------------------------------------------------------
// <copyright file="TestGateFlakeToleranceTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// The test gate's flake rule: a failure blocks only when a test fails in both
/// attempts. Regression for harness:DSH-M5 stage 1.1 (2026-12-08), whose
/// pre-merge gate failed six different load-sensitive tests across three runs,
/// none twice, and whose review-fix agent then rewrote unrelated tests and
/// production code to chase them.
/// </summary>
public sealed class TestGateFlakeToleranceTests
{
    // Attempt 1 and attempt 2 of the 2026-12-08 02:41 pre-merge gate, as Go
    // printed them.
    private const string Attempt1Output =
        "--- FAIL: TestSwitchingPreviewsFollowsOnlyTheShownFile (5.69s)\n"
        + "    live_test.go:230: timed out waiting for the README redraw; the stream wrote:\n"
        + "FAIL\n"
        + "FAIL\tgithub.com/smartpcr/agent-plugin/src/harness/internal/ui/preview\t20.861s\n"
        + "--- FAIL: TestFenceHoldsThroughASwappedLink (36.74s)\n"
        + "    local_test.go:139: swap race uses a junction for R/sub -> O\n"
        + "FAIL\n"
        + "FAIL\tgithub.com/smartpcr/agent-plugin/src/harness/internal/world/fs/local\t141.242s\n"
        + "--- FAIL: TestNextConnectionReportsTheLostInstance (4.69s)\n"
        + "    conn_test.go:924: the hold program never counted\n"
        + "FAIL\n"
        + "FAIL\tgithub.com/smartpcr/agent-plugin/src/harness/internal/world/ssh\t64.739s\n";

    private const string Attempt2Output =
        "--- FAIL: TestReplaceNeverExposesPartialFile (27.29s)\n"
        + "    replace_test.go:72: open state.json: The system cannot find the file specified.\n"
        + "FAIL\n"
        + "FAIL\tgithub.com/smartpcr/agent-plugin/src/harness/internal/util/fsx\t43.813s\n";

    [Fact]
    public void Different_tests_failing_in_each_attempt_is_tolerated_as_flaky()
    {
        var a1 = Failed(Names(Attempt1Output));
        var a2 = Failed(Names(Attempt2Output));

        Assert.True(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(a1, a2));
    }

    [Fact]
    public void A_test_failing_in_both_attempts_blocks()
    {
        var a1 = Failed(new[] { "TestA", "TestB" });
        var a2 = Failed(new[] { "TestC", "TestB" });

        Assert.False(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(a1, a2));
    }

    [Fact]
    public void A_failure_not_explained_by_named_tests_blocks()
    {
        var named = Failed(new[] { "TestA" });
        var unexplained = Failed(null);

        Assert.False(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(named, unexplained));
        Assert.False(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(unexplained, named));
    }

    [Fact]
    public void A_timed_out_attempt_blocks()
    {
        var a1 = Failed(new[] { "TestA" });
        var a2 = Failed(new[] { "TestB" }) with { TimedOut = true };

        Assert.False(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(a1, a2));
    }

    [Fact]
    public void Go_panic_and_build_failure_rows_are_not_tests()
    {
        var failures = GateLogPaths.ParseGoTestFailuresFromText(
            "--- FAIL: TestA (0.01s)\n"
            + "panic: test timed out after 30m0s\n"
            + "FAIL\tgithub.com/x/y [build failed]\n");

        Assert.True(failures.Single(f => f.TestName == "TestA").IsTest);
        Assert.False(failures.Single(f => f.TestName == "panic").IsTest);
        Assert.False(failures.Single(f => f.TestName == "github.com/x/y").IsTest);
        Assert.Null(StoryBuildRunner.CompleteFailedTests(failures, complete: true));
    }

    [Fact]
    public void CompleteFailedTests_names_each_test_once_when_the_run_is_fully_explained()
    {
        var failures = GateLogPaths.ParseGoTestFailuresFromText(
            "--- FAIL: TestA (0.01s)\n"
            + "    --- FAIL: TestA/case (0.00s)\n"
            + "FAIL\tgithub.com/x/y\t0.5s\n");

        Assert.Equal(new[] { "TestA", "TestA/case" }, StoryBuildRunner.CompleteFailedTests(failures, complete: true));
    }

    [Fact]
    public void CompleteFailedTests_is_null_when_the_run_may_hide_other_failures()
    {
        var one = new[] { new GateLogPaths.TrxFailure("TestA", "Failed", 0d, null, null) };
        var fifty = Enumerable.Range(0, 50)
            .Select(i => new GateLogPaths.TrxFailure($"Test{i}", "Failed", 0d, null, null))
            .ToList();

        Assert.Null(StoryBuildRunner.CompleteFailedTests(one, complete: false));
        Assert.Null(StoryBuildRunner.CompleteFailedTests(Array.Empty<GateLogPaths.TrxFailure>(), complete: true));
        Assert.Null(StoryBuildRunner.CompleteFailedTests(fifty, complete: true));
    }

    [Theory]
    [InlineData("panic: runtime error: index out of range", true)]
    [InlineData("fatal error: concurrent map writes", true)]
    [InlineData("Test Run Aborted.", true)]
    [InlineData("The active test run was aborted. Reason: Test host process crashed", true)]
    [InlineData("--- FAIL: TestA (0.01s)", false)]
    [InlineData("    t.Log(\"panic: not at column 0\")", false)]
    public void IsAbortedRunLine_spots_runs_that_stopped_early(string line, bool expected)
    {
        Assert.Equal(expected, StoryBuildRunner.IsAbortedRunLine(line));
    }

    private static IReadOnlyList<string>? Names(string goOutput) =>
        StoryBuildRunner.CompleteFailedTests(GateLogPaths.ParseGoTestFailuresFromText(goOutput), complete: true);

    private static StoryBuildResult Failed(IReadOnlyList<string>? failedTests) =>
        new(Success: false, ExitCode: 1, ErrorCount: 0, WarningCount: 0, ErrorSummary: string.Empty,
            Duration: TimeSpan.FromMinutes(15), TimedOut: false)
        {
            FailedTests = failedTests,
        };
}
