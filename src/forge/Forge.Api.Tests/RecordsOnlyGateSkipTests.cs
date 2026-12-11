// -----------------------------------------------------------------------
// <copyright file="RecordsOnlyGateSkipTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// <see cref="RecordsOnlyGateSkip"/>: an iteration that changed only lane records
/// since the last green gate chain keeps that result (harness:DSH-M5 stage 1.4,
/// 2026-12-10: records-only iterations 28 and 29 each re-ran a 15-19 minute test gate).
/// </summary>
public sealed class RecordsOnlyGateSkipTests
{
    private static readonly System.Collections.Generic.IReadOnlyList<System.Text.RegularExpressions.Regex> Globs =
        RecordsOnlyGateSkip.Compile(RecordsOnlyGateSkip.DefaultGlobs);

    [Theory]
    [InlineData("docs/stories/harness-DSH-M1/evidence/runs/win-c8c9245-20261210T2051Z.txt", true)]
    [InlineData("evidence/a.txt", true)]
    [InlineData(".forge/notes/iter-29.md", true)]
    [InlineData("docs\\stories\\x\\evidence\\runs\\wsl.txt", true)]
    [InlineData("src/harness/internal/cli/second_launch_test.go", false)]
    [InlineData("docs/stories/harness-DSH-M5/implementation-plan.md", false)]
    [InlineData("src/evidence.go", false)]
    public void Default_Globs_Cover_Lane_Records_And_Forge_Scratch_Only(string path, bool expected)
    {
        Assert.Equal(expected, RecordsOnlyGateSkip.IsRecord(path, Globs));
    }

    [Fact]
    public void Single_Star_Stays_Within_A_Directory()
    {
        var globs = RecordsOnlyGateSkip.Compile(new[] { "docs/*.md" });
        Assert.True(RecordsOnlyGateSkip.IsRecord("docs/a.md", globs));
        Assert.False(RecordsOnlyGateSkip.IsRecord("docs/x/a.md", globs));
    }

    [Fact]
    public async Task Records_Only_Since_The_Green_Commit_Skips_And_Any_Code_Runs_The_Gates()
    {
        var repo = Directory.CreateTempSubdirectory("records-only-").FullName;
        try
        {
            Git(repo, "init", "-q");
            Write(repo, "src/main.go", "package main\n");
            Commit(repo, "code");
            var green = await RecordsOnlyGateSkip.HeadShaAsync(repo, CancellationToken.None);
            Assert.NotNull(green);

            // Nothing changed since the green commit: run the gates (nothing to vouch for).
            Assert.Null(await RecordsOnlyGateSkip.RecordsOnlySinceAsync(repo, green, Globs, CancellationToken.None));

            Write(repo, "docs/s/evidence/runs/win.txt", "lane-exit: 1\n");
            Commit(repo, "records");
            Write(repo, "docs/s/evidence/runs/wsl.txt", "lane-exit: 0\n"); // uncommitted record
            var records = await RecordsOnlyGateSkip.RecordsOnlySinceAsync(repo, green, Globs, CancellationToken.None);
            Assert.Equal(new[] { "docs/s/evidence/runs/win.txt", "docs/s/evidence/runs/wsl.txt" }, records);

            Write(repo, "src/main.go", "package main\n\nfunc main() {}\n");
            Assert.Null(await RecordsOnlyGateSkip.RecordsOnlySinceAsync(repo, green, Globs, CancellationToken.None));

            // No green chain yet, or git cannot answer: run the gates.
            Assert.Null(await RecordsOnlyGateSkip.RecordsOnlySinceAsync(repo, null, Globs, CancellationToken.None));
            Assert.Null(await RecordsOnlyGateSkip.RecordsOnlySinceAsync(repo, "0000000000000000000000000000000000000000", Globs, CancellationToken.None));
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(repo, recursive: true);
        }
    }

    private static void Write(string repo, string path, string text)
    {
        var full = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static void Commit(string repo, string message)
    {
        Git(repo, "add", "-A");
        Git(repo, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", message);
    }

    private static void Git(string repo, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {err}");
    }
}