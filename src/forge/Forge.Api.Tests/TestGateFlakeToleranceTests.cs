// -----------------------------------------------------------------------
// <copyright file="TestGateFlakeToleranceTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.IO;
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

    /// <summary>
    /// harness:DSH-M5 stage 7.3, iteration 42 (2026-12-26): three load-sensitive
    /// tests failed after 25 minutes, one with a panic, and the gate got no
    /// second attempt.
    /// </summary>
    [Fact]
    public void A_named_test_that_panics_is_retried_but_not_excused_by_test_name()
    {
        var failures = GateLogPaths.ParseGoTestFailuresFromText(
            "--- FAIL: TestOutputPastTheRingIsSpilled (7.35s)\n"
            + "FAIL\tgithub.com/x/world/shellexec/tools\t202.811s\n"
            + "--- FAIL: TestWorkspaceWriteUnderTheRealBackend (70.78s)\n"
            + "panic: worktree/git-failed: git worktree: sandbox/launch-failed: wait for the stage: context deadline exceeded [recovered, repanicked]\n"
            + "FAIL\tgithub.com/x/x/worktree\t71.583s\n");

        Assert.True(StoryBuildRunner.IsRetryableTestFailure(failures, complete: true));
        Assert.Null(StoryBuildRunner.CompleteFailedTests(failures, complete: true));
    }

    // The two attempts of stage 7.3's pre-merge gate on 2026-12-28 at 4:00 AM.
    private const string PanickedAttempt =
        "--- FAIL: TestComponentGrantsWithDatabaseProvidedAfterLoad (9.85s)\n"
        + "FAIL\nFAIL\tgithub.com/x/world/sandbox/local\t69.893s\n"
        + "--- FAIL: TestRunTellsTheOutcomesApart (16.02s)\n"
        + "    --- FAIL: TestRunTellsTheOutcomesApart/deadline (5.62s)\n"
        + "FAIL\nFAIL\tgithub.com/x/world/subprocess\t142.345s\n"
        + "--- FAIL: TestWorkspaceWriteUnderTheRealBackend (51.72s)\n"
        + "panic: worktree/git-failed: git config: sandbox/launch-failed: wait for the stage: context deadline exceeded [recovered, repanicked]\n"
        + "FAIL\tgithub.com/x/x/worktree\t52.027s\nFAIL\n";

    private const string OtherPackageAttempt =
        "--- FAIL: TestReplaceNeverExposesPartialFile (35.46s)\n"
        + "FAIL\nFAIL\tgithub.com/x/util/fsx\t56.974s\nFAIL\n";

    [Fact]
    public void A_panic_is_tolerated_when_no_package_failed_in_both_attempts()
    {
        var panicked = GoRun(PanickedAttempt);
        var other = GoRun(OtherPackageAttempt);

        Assert.Null(panicked.FailedTests);
        Assert.Equal(3, panicked.FailedPackages!.Count);
        Assert.True(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(panicked, other));
        Assert.True(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(other, panicked));
    }

    [Fact]
    public void A_panicked_package_that_fails_again_blocks_even_on_another_test()
    {
        var panicked = GoRun(PanickedAttempt);
        var again = GoRun("--- FAIL: TestHiddenByThePanic (0.10s)\nFAIL\nFAIL\tgithub.com/x/x/worktree\t3.1s\n");

        Assert.False(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(panicked, again));
        Assert.False(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(panicked, panicked));
    }

    [Theory]
    [InlineData("--- FAIL: TestA (0.01s)\npanic: test timed out after 30m0s\nFAIL\tgithub.com/x/y\t1800.1s\n")]
    [InlineData("--- FAIL: TestA (0.01s)\nFAIL\tgithub.com/x/y\t0.5s\nFAIL\tgithub.com/x/z [build failed]\n")]
    public void A_test_time_out_or_build_failure_is_never_tolerated(string goOutput)
    {
        Assert.False(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(GoRun(goOutput), GoRun(OtherPackageAttempt)));
        Assert.False(CrewStoryArtifactStrategy.IsUnrepeatedTestFailure(GoRun(OtherPackageAttempt), GoRun(goOutput)));
    }

    [Fact]
    public void A_package_is_listed_even_when_its_test_name_repeats_another_packages()
    {
        var packages = GateLogPaths.FailedGoPackages(
            "--- FAIL: TestSame (0.01s)\nFAIL\tgithub.com/x/a\t0.5s\n--- FAIL: TestSame (0.01s)\nFAIL\tgithub.com/x/b\t0.5s\nFAIL\n".Split('\n'));

        Assert.Equal(new[] { "github.com/x/a", "github.com/x/b" }, packages);
    }

    [Theory]
    [InlineData("--- FAIL: TestA (0.01s)\nFAIL\tgithub.com/x/y\t0.5s\n", true, true)]
    [InlineData("--- FAIL: TestA (0.01s)\nFAIL\tgithub.com/x/y\t0.5s\n", false, false)]
    [InlineData("--- FAIL: TestA (0.01s)\npanic: test timed out after 30m0s\n", true, false)]
    [InlineData("--- FAIL: TestA (0.01s)\nFAIL\tgithub.com/x/y [build failed]\n", true, false)]
    [InlineData("panic: runtime error: index out of range\nFAIL\tgithub.com/x/y\t0.5s\n", true, false)]
    [InlineData("", true, false)]
    public void Only_named_test_failures_are_retryable(string goOutput, bool complete, bool expected)
    {
        var failures = GateLogPaths.ParseGoTestFailuresFromText(goOutput);

        Assert.Equal(expected, StoryBuildRunner.IsRetryableTestFailure(failures, complete));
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

    [Fact]
    public void Go_failures_carry_their_package_import_path()
    {
        var failures = GateLogPaths.ParseGoTestFailuresFromText(Attempt1Output);

        Assert.Equal(
            "github.com/smartpcr/agent-plugin/src/harness/internal/world/fs/local",
            failures.Single(f => f.TestName == "TestFenceHoldsThroughASwappedLink").Source);
        Assert.Equal(
            "github.com/smartpcr/agent-plugin/src/harness/internal/ui/preview",
            failures.Single(f => f.TestName == "TestSwitchingPreviewsFollowsOnlyTheShownFile").Source);
    }

    [Fact]
    public void FailedTestDirs_places_go_packages_under_the_module_folder()
    {
        var module = Directory.CreateTempSubdirectory("forge-gomod-");
        try
        {
            File.WriteAllText(Path.Combine(module.FullName, "go.mod"),
                "// harness\nmodule github.com/smartpcr/agent-plugin/src/harness\n\ngo 1.24\n");
            var failures = GateLogPaths.ParseGoTestFailuresFromText(Attempt2Output + Attempt1Output);

            Assert.Equal(
                new[] { "internal/ui/preview", "internal/util/fsx", "internal/world/fs/local", "internal/world/ssh" },
                StoryBuildRunner.FailedTestDirs(failures, module.FullName, isGo: true));
        }
        finally
        {
            module.Delete(recursive: true);
        }
    }

    [Fact]
    public void FailedTestDirs_is_null_when_a_go_package_is_outside_the_module_or_unknown()
    {
        var module = Directory.CreateTempSubdirectory("forge-gomod-");
        try
        {
            File.WriteAllText(Path.Combine(module.FullName, "go.mod"), "module example.com/other\n");
            var failures = GateLogPaths.ParseGoTestFailuresFromText(Attempt2Output);

            Assert.Null(StoryBuildRunner.FailedTestDirs(failures, module.FullName, isGo: true));
            Assert.Null(StoryBuildRunner.FailedTestDirs(
                new[] { new GateLogPaths.TrxFailure("TestA", "Failed", 0d, null, null) }, module.FullName, isGo: true));
        }
        finally
        {
            module.Delete(recursive: true);
        }
    }

    [Fact]
    public void FailedTestDirs_uses_the_test_project_folder_of_a_trx_assembly()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "forge-ws");
        var failures = new[]
        {
            new GateLogPaths.TrxFailure("Foo.Tests.A", "Failed", 0d, null, null,
                Source: Path.Combine(workspace, "src", "Foo.Tests", "bin", "Debug", "net8.0", "Foo.Tests.dll")),
        };

        Assert.Equal(new[] { "src/Foo.Tests" }, StoryBuildRunner.FailedTestDirs(failures, workspace, isGo: false));
    }

    /// <summary>
    /// The 2026-12-08 08:13 pre-merge run of PR #625: every failing package is
    /// in src/harness, and after the revert the PR changes nothing there.
    /// </summary>
    [Fact]
    public void Failures_only_in_packages_the_branch_does_not_change_are_outside_it()
    {
        var failedDirs = new[]
        {
            "src/harness/internal/session/store/sqlite",
            "src/harness/internal/ui/preview",
            "src/harness/internal/world/shellexec/tools",
        };
        var changed = new[]
        {
            "tools/harness-gate/m5entry.go",
            "tools/harness-gate/m5stage_test.go",
            "docs/harness/m5.md",
        };

        Assert.True(CrewStoryArtifactStrategy.FailuresOutsideChange(failedDirs, changed));
    }

    [Fact]
    public void A_failure_in_a_package_the_branch_changes_is_not_outside_it()
    {
        var failedDirs = new[] { "tools/harness-gate", "src/harness/internal/ui/preview" };
        var changed = new[] { "tools/harness-gate/m5entry.go" };

        Assert.False(CrewStoryArtifactStrategy.FailuresOutsideChange(failedDirs, changed));
    }

    [Fact]
    public void Unknown_or_root_locations_and_an_empty_diff_are_never_outside()
    {
        Assert.False(CrewStoryArtifactStrategy.FailuresOutsideChange(null, new[] { "a/b.go" }));
        Assert.False(CrewStoryArtifactStrategy.FailuresOutsideChange(new[] { string.Empty }, new[] { "a/b.go" }));
        Assert.False(CrewStoryArtifactStrategy.FailuresOutsideChange(new[] { "x/y" }, Array.Empty<string>()));
    }

    // A failed result as RunBuildAsync builds it from go test's output.
    private static StoryBuildResult GoRun(string goOutput)
    {
        var rows = GateLogPaths.ParseGoTestFailuresFromText(goOutput);
        var lines = goOutput.Split('\n');
        var retryable = StoryBuildRunner.IsRetryableTestFailure(rows, complete: true);
        return Failed(StoryBuildRunner.CompleteFailedTests(rows, complete: !lines.Any(StoryBuildRunner.IsAbortedRunLine))) with
        {
            RetryableTestFailure = retryable,
            FailedPackages = retryable ? GateLogPaths.FailedGoPackages(lines) : null,
        };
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
