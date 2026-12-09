// -----------------------------------------------------------------------
// <copyright file="GateTimeoutReportTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// A timed-out test gate gets its own stall reason naming the projects still
/// running. Regression for harness:IMPLEMENT-E2E-USING Stage 3.3 (2026-12-09):
/// the first timeout was reported as "rejected pass after recovery attempts
/// exhausted … Evaluator scored at pass repeatedly", none of which had happened.
/// </summary>
public sealed class GateTimeoutReportTests
{
    // Trimmed from the real iter-3 gate log. OpaNet.Acceptance.MsTest selects no
    // test under its own category filter, so it finishes with a "No test matches"
    // line instead of a result line; OpaNet.E2E.Tests was still running.
    private const string Log =
        "Test run for e:\\w\\tests\\OpaNet.Compiler.Tests\\bin\\Debug\\net10.0\\OpaNet.Compiler.Tests.dll (.NETCoreApp,Version=v10.0)\r\n"
        + "Passed!  - Failed:     0, Passed:   293, Skipped:     0, Total:   293, Duration: 2 s - OpaNet.Compiler.Tests.dll (net10.0)\r\n"
        + "Test run for e:\\w\\tests\\bdd\\bindings\\dotnet\\OpaNet.Acceptance.MsTest\\bin\\Debug\\net10.0\\OpaNet.Acceptance.MsTest.dll (.NETCoreApp,Version=v10.0)\r\n"
        + "Test run for e:\\w\\tests\\OpaNet.Conformance\\bin\\Debug\\net10.0\\OpaNet.Conformance.dll (.NETCoreApp,Version=v10.0)\r\n"
        + "No test matches the given testcase filter `(FullyQualifiedName!~CloudVsrDiscovery)&TestCategory=active&TestCategory=gate` in e:\\w\\tests\\bdd\\bindings\\dotnet\\OpaNet.Acceptance.MsTest\\bin\\Debug\\net10.0\\OpaNet.Acceptance.MsTest.dll\r\n"
        + "  Skipped withkeyword/test-with-builtin-mock.yaml#withkeyword/builtin: nested scope handling [3 ms]\r\n"
        + "Passed!  - Failed:     0, Passed:  1495, Skipped:  1138, Total:  2633, Duration: 23 s - OpaNet.Conformance.dll (net10.0)\r\n"
        + "Test run for e:\\w\\tests\\OpaNet.E2E.Tests\\bin\\Debug\\net10.0\\OpaNet.E2E.Tests.dll (.NETCoreApp,Version=v10.0)\r\n"
        + "Test run for e:\\w\\tests\\OpaNet.Failing.Tests\\bin\\Debug\\net10.0\\OpaNet.Failing.Tests.dll (.NETCoreApp,Version=v10.0)\r\n"
        + "Failed!  - Failed:     1, Passed:    10, Skipped:     0, Total:    11, Duration: 1 s - OpaNet.Failing.Tests.dll (net10.0)\r\n"
        + "Test run for e:\\w\\tests\\OpaNet.Slow.Tests\\bin\\Debug\\net10.0\\OpaNet.Slow.Tests.dll (.NETCoreApp,Version=v10.0)\r\n";

    [Fact]
    public void UnfinishedAssemblies_Lists_Started_Without_A_Result_In_Start_Order()
    {
        Assert.Equal(new[] { "OpaNet.E2E.Tests", "OpaNet.Slow.Tests" }, GateTimeoutReport.UnfinishedAssemblies(Log));
    }

    [Fact]
    public void UnfinishedAssemblies_Counts_A_Project_With_No_Matching_Test_As_Finished()
    {
        Assert.DoesNotContain("OpaNet.Acceptance.MsTest", GateTimeoutReport.UnfinishedAssemblies(Log));
    }

    [Fact]
    public void UnfinishedAssemblies_Empty_When_Every_Project_Reported()
    {
        var log = "Test run for e:\\w\\A.Tests.dll (.NETCoreApp,Version=v10.0)\n"
            + "Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 s - A.Tests.dll (net10.0)\n";
        Assert.Empty(GateTimeoutReport.UnfinishedAssemblies(log));
    }

    [Fact]
    public void UnfinishedAssembliesFromFile_Empty_When_Log_Missing()
    {
        Assert.Empty(GateTimeoutReport.UnfinishedAssembliesFromFile(null));
        Assert.Empty(GateTimeoutReport.UnfinishedAssembliesFromFile(@"Z:\no\such\gate.log"));
    }

    [Fact]
    public void StallReason_Says_Timed_Out_And_Names_The_Running_Projects()
    {
        var reason = GateTimeoutReport.StallReason(
            " running `dotnet test OpaNet.sln`",
            TimeSpan.FromSeconds(1201),
            3,
            new[] { "OpaNet.Acceptance.MsTest", "OpaNet.E2E.Tests" });

        Assert.StartsWith("Test gate timed out running `dotnet test OpaNet.sln`: stopped after 20.0 min in iter 3.", reason);
        Assert.Contains("Still running when it was stopped: OpaNet.Acceptance.MsTest, OpaNet.E2E.Tests;", reason);
        Assert.DoesNotContain("recovery attempts", reason);
        Assert.DoesNotContain("scored at pass", reason);
    }

    [Fact]
    public void StallReason_Says_So_When_The_Log_Names_No_Project()
    {
        var reason = GateTimeoutReport.StallReason(string.Empty, TimeSpan.FromMinutes(15), 1, Array.Empty<string>());
        Assert.Contains("The log does not show which tests were still running.", reason);
    }
}