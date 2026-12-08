// -----------------------------------------------------------------------
// <copyright file="ChangedFilesStaleBaseTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// The gate's changed files must be the workstream's own, even when the
/// worktree's local base branch lags the remote one the branch has merged.
/// Regression for harness:DSH-M5 stage 1.1 (2026-12-08): local <c>main</c> was
/// 3 commits behind <c>origin/main</c>, main's <c>src/harness/go.mod</c> bump
/// counted as a change of the PR, and the gate tested the whole src/harness
/// module for a PR that changes nothing in it.
/// </summary>
public sealed class ChangedFilesStaleBaseTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("forge-stalebase-");

    public void Dispose()
    {
        foreach (var f in this.root.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            f.Attributes = FileAttributes.Normal;
        }

        this.root.Delete(recursive: true);
    }

    [Fact]
    public async Task A_stale_local_base_does_not_count_merged_base_commits_as_changes()
    {
        var ws = Path.Combine(this.root.FullName, "ws");
        var origin = Path.Combine(this.root.FullName, "origin.git");
        var other = Path.Combine(this.root.FullName, "other");

        Directory.CreateDirectory(ws);
        Git(ws, "init", "-q", "-b", "main");
        Commit(ws, "README.md", "seed");
        Git(this.root.FullName, "clone", "-q", "--bare", ws, origin);
        Git(ws, "remote", "add", "origin", origin);
        Git(ws, "fetch", "-q", "origin");

        // Someone else advances origin/main; the worktree's local main stays behind.
        Git(this.root.FullName, "clone", "-q", origin, other);
        Commit(other, "src/harness/go.mod", "module x // bumped");
        Git(other, "push", "-q", "origin", "main");

        // The workstream branch merges the newer origin/main, then makes its own change.
        Git(ws, "fetch", "-q", "origin");
        Git(ws, "checkout", "-q", "-b", "feature");
        Git(ws, "merge", "-q", "origin/main");
        Commit(ws, "tools/gate/entry.go", "package gate");

        var changed = await ImpactedTestResolver.DiscoverChangedFilesAsync(ws, "main");

        Assert.Equal(new[] { "tools/gate/entry.go" }, changed);
    }

    [Fact]
    public async Task Without_a_remote_the_local_base_is_used()
    {
        var ws = Path.Combine(this.root.FullName, "solo");
        Directory.CreateDirectory(ws);
        Git(ws, "init", "-q", "-b", "main");
        Commit(ws, "README.md", "seed");
        Git(ws, "checkout", "-q", "-b", "feature");
        Commit(ws, "src/a.go", "package a");

        var changed = await ImpactedTestResolver.DiscoverChangedFilesAsync(ws, "main");

        Assert.Equal(new[] { "src/a.go" }, changed);
    }

    private static void Commit(string repo, string relPath, string content)
    {
        var path = Path.Combine(repo, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        Git(repo, "add", "-A");
        Git(repo, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "add " + relPath);
    }

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
    }
}
