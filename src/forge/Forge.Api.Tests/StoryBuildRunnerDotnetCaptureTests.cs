// -----------------------------------------------------------------------
// <copyright file="StoryBuildRunnerDotnetCaptureTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Collections.Generic;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// The test gate names the failing <c>dotnet test</c> tests. A suite that
/// reports skips writes them after its failures, so the tail of the output
/// held only skips and the gate said "no parsed error lines"; data-driven test
/// names also never matched the failed-line parser (harness:PORT-OPA-TO-.NET
/// stage 5.1, 2026-12-05: 18 failing tests under 1,100 skipped conformance
/// cases, so the generator never learned which tests failed).
/// </summary>
public sealed class StoryBuildRunnerDotnetCaptureTests
{
    // Excerpt of the stage 5.1 gate log (shortened stack frames).
    private const string Output = """
          Skipped objectunionn/test-objectunionn-0001.yaml#objectunionn/merge objects extended [< 1 ms]
          Failed partialiter/test-partialiter-001.yaml#partialiter/objects unique [2 ms]
          Error Message:
           Assert.Fail failed. unexpected query result:
        exp: [{"x":2}]
        got: [{"x":0}]
          Stack Trace:
             at OpaNet.Conformance.ConformanceTests.Case(String id)
           at InvokeStub_ConformanceTests.Case(Object, Span`1)
           at System.Reflection.RuntimeMethodInfo.Invoke(Object obj)

          Passed refheads/test-refs.yaml#refheads/simple [1 ms]
          Skipped jwtverifyrsa/test-jwtverifyrsa-0439.yaml#jwtverifyrsa/failure-wrong key [< 1 ms]
          Failed A5 conformance gate [4 s]
          Error Message:
           Expected failed to be empty because the A5 gate allows zero failing cases
          Skipped later/case.yaml#later/skipped [< 1 ms]
        Failed!  - Failed:    17, Passed:  1469, Skipped:  1138, Total:  2624, Duration: 17 s - OpaNet.Conformance.dll (net10.0)
        """;

    private static List<string> Capture(string output)
    {
        var captured = new List<string>();
        var detailLeft = 0;
        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            if (StoryBuildRunner.ShouldCaptureDotnetFailLine(raw, ref detailLeft))
            {
                captured.Add(raw.TrimEnd());
            }
        }

        return captured;
    }

    [Fact]
    public void Failed_Tests_And_Their_Messages_Are_Captured_And_Passes_And_Skips_Are_Not()
    {
        var captured = Capture(Output);

        Assert.Contains("  Failed partialiter/test-partialiter-001.yaml#partialiter/objects unique [2 ms]", captured);
        Assert.Contains("   Assert.Fail failed. unexpected query result:", captured);
        Assert.Contains("got: [{\"x\":0}]", captured);
        Assert.Contains("  Failed A5 conformance gate [4 s]", captured);
        Assert.Contains("   Expected failed to be empty because the A5 gate allows zero failing cases", captured);
        Assert.DoesNotContain(captured, l => l.Contains("Skipped") || l.Contains("Passed refheads"));
        Assert.DoesNotContain(captured, l => l.StartsWith("Failed!", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Data_Driven_Display_Names_Parse_As_Failed_Tests()
    {
        var failures = GateLogPaths.ParseDotnetTestFailuresFromText(string.Join("\n", Capture(Output)));

        Assert.Equal(
            new[] { "partialiter/test-partialiter-001.yaml#partialiter/objects unique", "A5 conformance gate" },
            failures.Select(f => f.TestName));
        Assert.Equal("Assert.Fail failed. unexpected query result:", failures[0].Message);
    }

    [Theory]
    [InlineData("dotnet test OpaNet.sln --filter \"FullyQualifiedName!~X\"", true)]
    [InlineData("\"C:\\Program Files\\dotnet\\dotnet.exe\" test X.sln", true)]
    [InlineData("dotnet vstest a.dll", true)]
    [InlineData("dotnet build OpaNet.sln", false)]
    [InlineData("go test ./...", false)]
    public void Only_Dotnet_Test_Commands_Get_The_Capture(string command, bool expected)
    {
        Assert.Equal(expected, StoryBuildRunner.IsDotnetTestCommand(command));
    }
}