// -----------------------------------------------------------------------
// <copyright file="StoryBuildRunnerSecondRunTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// A gate command killed at its time limit runs once more at normal priority, and
/// that second result is the gate's result. Gates run at below-normal priority, so
/// under load the limit measures the machine and not the command (harness:DSH-M5,
/// 2026-12-13 21:24 to 2026-12-14 01:35: 26 gate runs killed at their limits and
/// nine stages stalled, while the same command at normal priority took 8 to 11
/// minutes of its 20).
/// </summary>
public sealed class StoryBuildRunnerSecondRunTests
{
    private const string SecondRunMarker = "Forge: this command was killed at its";

    [Fact]
    public async Task A_Command_Killed_At_Its_Limit_Runs_Again_At_Normal_Priority_And_That_Result_Counts()
    {
        if (!OperatingSystem.IsWindows()) return;

        var ws = Directory.CreateTempSubdirectory("forge-gate-second-").FullName;
        try
        {
            // The first run leaves a marker and then outlasts the limit; the second reports its priority.
            await File.WriteAllLinesAsync(Path.Combine(ws, "gate.cmd"), new[]
            {
                "@echo off",
                "if exist ran-once.txt goto second",
                "echo first> ran-once.txt",
                "ping -n 120 127.0.0.1 >nul",
                "exit /b 0",
                ":second",
                "powershell.exe -NoProfile -Command \"(Get-Process -Id $PID).PriorityClass\"",
                "exit /b 0",
            });
            var log = Path.Combine(ws, "gate.log");
            var limit = TimeSpan.FromSeconds(15);

            var result = await StoryBuildRunner.RunBuildAsync(
                ws,
                CancellationToken.None,
                timeout: limit,
                buildCommand: "cmd.exe /c gate.cmd",
                logFilePath: log,
                logRelPath: "gate.log");

            Assert.True(result.Success, result.ErrorSummary);
            Assert.False(result.TimedOut);
            Assert.True(result.NotCounted >= limit - TimeSpan.FromSeconds(1), $"not counted: {result.NotCounted}");
            Assert.True(result.Duration >= result.NotCounted);

            var lines = await File.ReadAllLinesAsync(log);
            var marker = Array.FindIndex(lines, l => l.Contains(SecondRunMarker, StringComparison.Ordinal));
            Assert.True(marker >= 0, string.Join('\n', lines));

            // No job limit on the second run: it has the priority any child of this process gets.
            var own = Process.GetCurrentProcess().PriorityClass;
            var expected = own is ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal ? own : ProcessPriorityClass.Normal;
            Assert.Contains(lines.Skip(marker + 1), l => l.Trim() == expected.ToString());
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }
    }

    [Fact]
    public async Task A_Command_Killed_Twice_Is_Reported_As_Timed_Out_And_Says_It_Ran_Twice()
    {
        if (!OperatingSystem.IsWindows()) return;

        var ws = Directory.CreateTempSubdirectory("forge-gate-hang-").FullName;
        try
        {
            await File.WriteAllLinesAsync(Path.Combine(ws, "gate.cmd"), new[]
            {
                "@echo off",
                "echo run>> runs.txt",
                "ping -n 120 127.0.0.1 >nul",
            });
            var limit = TimeSpan.FromSeconds(2);

            var result = await StoryBuildRunner.RunBuildAsync(
                ws, CancellationToken.None, timeout: limit, buildCommand: "cmd.exe /c gate.cmd");

            Assert.False(result.Success);
            Assert.True(result.TimedOut);
            Assert.StartsWith(StoryBuildRunner.SecondRunNote(limit), result.ErrorSummary, StringComparison.Ordinal);
            Assert.Contains("2-second limit", result.ErrorSummary, StringComparison.Ordinal);
            Assert.Equal(2, (await File.ReadAllLinesAsync(Path.Combine(ws, "runs.txt"))).Length);
            Assert.True(result.Duration >= limit + limit, $"duration: {result.Duration}");
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }
    }

    [Fact]
    public async Task A_Command_That_Fails_Within_Its_Limit_Is_Not_Run_Again()
    {
        if (!OperatingSystem.IsWindows()) return;

        var ws = Directory.CreateTempSubdirectory("forge-gate-fail-").FullName;
        try
        {
            await File.WriteAllLinesAsync(Path.Combine(ws, "gate.cmd"), new[]
            {
                "@echo off",
                "echo run>> runs.txt",
                "exit /b 3",
            });
            var log = Path.Combine(ws, "gate.log");

            var result = await StoryBuildRunner.RunBuildAsync(
                ws,
                CancellationToken.None,
                timeout: TimeSpan.FromMinutes(1),
                buildCommand: "cmd.exe /c gate.cmd",
                logFilePath: log,
                logRelPath: "gate.log");

            Assert.False(result.Success);
            Assert.False(result.TimedOut);
            Assert.Equal(3, result.ExitCode);
            Assert.Single(await File.ReadAllLinesAsync(Path.Combine(ws, "runs.txt")));
            Assert.DoesNotContain(SecondRunMarker, await File.ReadAllTextAsync(log), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }
    }

    [Fact]
    public async Task A_Killed_First_Run_Does_Not_Use_Up_The_Limit_The_Modules_Share()
    {
        if (!OperatingSystem.IsWindows()) return;

        var ws = Directory.CreateTempSubdirectory("forge-gate-modules-").FullName;
        try
        {
            var a = Directory.CreateDirectory(Path.Combine(ws, "a")).FullName;
            var b = Directory.CreateDirectory(Path.Combine(ws, "b")).FullName;
            await File.WriteAllLinesAsync(Path.Combine(a, "gate.cmd"), new[]
            {
                "@echo off",
                "if exist ran-once.txt exit /b 0",
                "echo first> ran-once.txt",
                "ping -n 120 127.0.0.1 >nul",
            });
            await File.WriteAllLinesAsync(Path.Combine(b, "gate.cmd"), new[]
            {
                "@echo off",
                "echo ran> b-ran.txt",
                "exit /b 0",
            });
            var limit = TimeSpan.FromSeconds(10);

            // Module a's first run takes the whole limit; without the allowance module b would be skipped.
            var result = await StoryBuildRunner.RunGoWorkspaceAsync(
                ws, new[] { "a", "b" }, "cmd.exe /c gate.cmd", CancellationToken.None, timeout: limit);

            Assert.True(result.Success, result.ErrorSummary);
            Assert.False(result.TimedOut);
            Assert.True(File.Exists(Path.Combine(b, "b-ran.txt")));
            Assert.True(result.NotCounted >= limit - TimeSpan.FromSeconds(1), $"not counted: {result.NotCounted}");
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }
    }
}