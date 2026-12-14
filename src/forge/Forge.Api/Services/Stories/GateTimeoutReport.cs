// -----------------------------------------------------------------------
// <copyright file="GateTimeoutReport.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// What a timed-out test gate tells the operator. A timeout stalls the stage at
/// once, so the stall reason must say what actually happened (stopped at the time
/// limit) and where to look (the test projects still running), not the generic
/// "rejected pass after recovery attempts" text meant for repeated gate failures.
/// </summary>
public static class GateTimeoutReport
{
    // "Test run for e:\...\bin\Debug\net10.0\OpaNet.E2E.Tests.dll (.NETCoreApp,Version=v10.0)"
    private static readonly Regex StartLine = new(
        @"^\s*Test run for (?<path>.+?\.dll)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // "Passed!  - Failed:     0, Passed:   242, ... - OpaNet.Acceptance.UnitTest.dll (net10.0)"
    private static readonly Regex ResultLine = new(
        @"^\s*(Passed|Failed|Skipped)!\s+-.*-\s+(?<dll>[^\s\\/]+\.dll)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // A project whose own filter selects nothing finishes without a result line:
    // "No test matches the given testcase filter `...` in e:\...\OpaNet.Acceptance.MsTest.dll"
    // (or "No test is available in ...dll").
    private static readonly Regex NoTestsLine = new(
        @"^\s*No test (matches the given testcase filter .* in|is available in) (?<path>.+?\.dll)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Test assemblies (without the <c>.dll</c> suffix) that the <c>dotnet test</c>
    /// log shows starting but never reporting a result, in start order.
    /// </summary>
    public static IReadOnlyList<string> UnfinishedAssemblies(string log)
    {
        var started = new List<string>();
        var finished = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in log.Split('\n'))
        {
            var start = StartLine.Match(line);
            if (start.Success)
            {
                var name = Path.GetFileName(start.Groups["path"].Value.Trim());
                if (!started.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    started.Add(name);
                }

                continue;
            }

            var result = ResultLine.Match(line);
            if (result.Success)
            {
                finished.Add(result.Groups["dll"].Value);
                continue;
            }

            var noTests = NoTestsLine.Match(line);
            if (noTests.Success)
            {
                finished.Add(Path.GetFileName(noTests.Groups["path"].Value.Trim()));
            }
        }

        return started
            .Where(n => !finished.Contains(n))
            .Select(n => n[..^".dll".Length])
            .ToList();
    }

    /// <summary>Reads the gate log and lists its unfinished assemblies; empty when the log cannot be read.</summary>
    public static IReadOnlyList<string> UnfinishedAssembliesFromFile(string? logPath)
    {
        if (string.IsNullOrEmpty(logPath))
        {
            return [];
        }

        try
        {
            return UnfinishedAssemblies(File.ReadAllText(logPath));
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The workstream's <c>StallReason</c> for a test gate stopped at its time limit.</summary>
    public static string StallReason(string commandSuffix, TimeSpan duration, int iteration, IReadOnlyList<string> unfinished, int timedOutIterations = 1)
    {
        var where = unfinished.Count switch
        {
            0 => "The log does not show which tests were still running.",
            1 => $"Still running when it was stopped: {unfinished[0]}; every other test project finished.",
            _ => $"Still running when it was stopped: {string.Join(", ", unfinished)}; every other test project finished.",
        };
        if (timedOutIterations > 1)
        {
            return $"Test gate timed out{commandSuffix} in {timedOutIterations} iterations in a row: the last was stopped after "
                + $"{duration.TotalMinutes:F1} min in iter {iteration}. {where} The engineer was sent each timeout and the run "
                + "still did not finish within the limit, so the stage stalled. Check the gate log for those tests, then fix "
                + "or exclude a hanging test, raise TestTimeoutSec, or Retry if the machine was busy with other gates.";
        }

        return $"Test gate timed out{commandSuffix}: stopped after {duration.TotalMinutes:F1} min in iter {iteration}. "
            + $"{where} A hung or too-slow test fails the same way on every retry, so the stage stalled at once. "
            + "Check the gate log for those tests, then fix or exclude a hanging test, raise TestTimeoutSec, "
            + "or Restart if the machine was busy with other gates.";
    }
}