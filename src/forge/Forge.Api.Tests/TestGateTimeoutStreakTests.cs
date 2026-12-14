// -----------------------------------------------------------------------
// <copyright file="TestGateTimeoutStreakTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Linq;
using System.Text.Json;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// A per-iteration test gate stopped at its time limit goes to the engineer and
/// stops the stage only after three iterations in a row. It stopped the stage at
/// once, before the engineer was told; on hci:HUB-E2E-PORT stage 7.4-e2e
/// (2026-12-14) the engineer, told of the same timeout after a pass, brought a
/// 37-minute suite under 5 minutes in one iteration.
/// </summary>
public sealed class TestGateTimeoutStreakTests
{
    private const int Threshold = 3;

    [Fact]
    public void One_Timeout_Does_Not_Stop_The_Stage()
    {
        Assert.Equal(1, After(("test", true)));
        Assert.True(After(("test", true)) < Threshold);
    }

    [Fact]
    public void Three_Timeouts_In_A_Row_Stop_The_Stage()
    {
        Assert.Equal(Threshold, After(("test", true), ("test", true), ("test", true)));
    }

    [Fact]
    public void A_Test_Gate_That_Finished_Ends_The_Run_Of_Timeouts()
    {
        // Red but finished: the engineer made the run fit; its failures are ordinary test failures.
        Assert.Equal(1, After(("test", true), ("test", true), ("test", false), ("test", true)));
    }

    [Fact]
    public void A_Build_Or_Quality_Failure_Ends_The_Run_Of_Timeouts()
    {
        // The test gate did not run in that iteration.
        Assert.Equal(0, After(("test", true), ("test", true), ("build", false)));
        Assert.Equal(0, After(("test", true), ("quality", true)));
    }

    [Fact]
    public void AttemptLine_Counts_Timeouts_For_A_Timed_Out_Per_Iteration_Test_Gate()
    {
        var line = GateFeedbackPrompt.AttemptLine("test", postPass: false, consecutive: 2, Threshold, recoveryAttempts: 0, maxRecovery: 3, testTimeoutsInARow: 2);

        Assert.Contains("stopped at its time limit: 2 of 3. At 3 the stage stalls", line);
        Assert.Contains("A test gate that finishes, even red, does not stop the stage.", line);

        // A test gate that finished, red, keeps the existing line.
        Assert.Contains(
            "does not stop the stage, but no pass is accepted while it is red",
            GateFeedbackPrompt.AttemptLine("test", postPass: false, consecutive: 2, Threshold, 0, 3));
    }

    [Fact]
    public void StallReason_Says_The_Engineer_Had_Each_Timeout()
    {
        var reason = GateTimeoutReport.StallReason(
            " running `cargo test --features e2e`", TimeSpan.FromSeconds(960), 5, Array.Empty<string>(), timedOutIterations: 3);

        Assert.StartsWith("Test gate timed out running `cargo test --features e2e` in 3 iterations in a row: the last was stopped after 16.0 min in iter 5.", reason);
        Assert.Contains("The engineer was sent each timeout", reason);
        Assert.DoesNotContain("stalled at once", reason);
    }

    [Fact]
    public void StallReason_For_One_Timeout_Is_Unchanged()
    {
        var reason = GateTimeoutReport.StallReason(string.Empty, TimeSpan.FromMinutes(15), 1, Array.Empty<string>());
        Assert.Equal(reason, GateTimeoutReport.StallReason(string.Empty, TimeSpan.FromMinutes(15), 1, Array.Empty<string>(), timedOutIterations: 1));
        Assert.Contains("stalled at once", reason);
    }

    [Fact]
    public void The_Timeout_Count_Survives_A_Restart_In_The_Carried_Record()
    {
        var result = new StoryBuildResult(false, -1, 0, 0, "timed out", TimeSpan.FromMinutes(16), TimedOut: true);
        var record = GateFailureRecord.From("test", "cargo test", 4, false, result, 2, 0) with { ConsecutiveTestTimeouts = 2 };

        var parsed = GateFailureRecord.Parse(JsonSerializer.Serialize(record));

        Assert.Equal(2, parsed!.ConsecutiveTestTimeouts);

        // A record written before the count was kept reads as 0.
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(record))!.AsObject();
        Assert.True(node.Remove(nameof(GateFailureRecord.ConsecutiveTestTimeouts)));
        var older = GateFailureRecord.Parse(node.ToJsonString());
        Assert.Equal(0, older!.ConsecutiveTestTimeouts);
        Assert.Equal(4, older.Iter);
    }

    private static int After(params (string Stage, bool TimedOut)[] failures) =>
        failures.Aggregate(0, (n, f) => GateFailureStreak.NextTestTimeouts(n, f.Stage, f.TimedOut));
}