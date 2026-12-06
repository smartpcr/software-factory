// -----------------------------------------------------------------------
// <copyright file="MergeUpstreamKeepsUncommittedEditsTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Diagnostics;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// 2026-12-05 — <see cref="IStoryGitOps.MergeUpstreamIntoBranchAsync"/> resets the
/// worktree to origin/{branch} before merging the base. A resume after Forge.Api
/// restarted reached it with the killed iteration's edits still uncommitted, and
/// harness:DSH-M4 stage 8.10 lost four files although its HEAD already equalled
/// origin. These tests run the merge against a real bare origin and clone and pin
/// that uncommitted edits survive it, or stay recoverable in a kept stash when they
/// no longer apply.
/// </summary>
public class MergeUpstreamKeepsUncommittedEditsTests : IAsyncLifetime
{
    private readonly string repoRoot = Path.Combine(Path.GetTempPath(), $"forge-merge-keep-{Guid.NewGuid():N}");
    private string originPath = string.Empty;
    private RealStoryGitOps git = null!;
    private RepoRow repo = null!;

    public async Task InitializeAsync()
    {
        if (!GitAvailable())
        {
            return;
        }

        Directory.CreateDirectory(this.repoRoot);
        this.originPath = Path.Combine(this.repoRoot, "origin.git");
        var clonePath = Path.Combine(this.repoRoot, "clone");

        await RunAsync(this.repoRoot, "git", "init", "--bare", "-b", "main", this.originPath);
        await RunAsync(this.repoRoot, "git", "clone", this.originPath, clonePath);
        await ConfigureGitIdentityAsync(clonePath);
        await File.WriteAllTextAsync(Path.Combine(clonePath, "README.md"), "# repo\n");
        await RunAsync(clonePath, "git", "add", ".");
        await RunAsync(clonePath, "git", "commit", "-m", "Initial");
        await RunAsync(clonePath, "git", "push", "-u", "origin", "main");
        await RunAsync(clonePath, "git", "checkout", "-b", "parking");

        this.git = new RealStoryGitOps();
        this.repo = new RepoRow { Id = "repo-1", CloneRoot = clonePath };
    }

    public Task DisposeAsync()
    {
        try
        {
            Directory.Delete(this.repoRoot, recursive: true);
        }
        catch
        {
            // best effort
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task KeepsTrackedAndUntrackedEdits_WhenMergingAnAdvancedBase()
    {
        if (!GitAvailable())
        {
            return;
        }

        var branch = "ws/keep/edits";
        var workspace = await this.PublishedWorkstreamAsync(branch, "own.go", "package own\n");
        await this.AdvanceBaseAsync("sibling", "sibling.go", "package sibling\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "own.go"), "package own // in progress\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "new.go"), "package own // new\n");

        var merged = await this.git.MergeUpstreamIntoBranchAsync(this.repo, branch, "main");

        Assert.True(merged);
        Assert.True(File.Exists(Path.Combine(workspace, "sibling.go")), "the base's new file must be merged in");
        Assert.Equal("package own // in progress\n", await File.ReadAllTextAsync(Path.Combine(workspace, "own.go")));
        Assert.Equal("package own // new\n", await File.ReadAllTextAsync(Path.Combine(workspace, "new.go")));
        Assert.Equal(0, (await CaptureAsync(workspace, "git", "merge-base", "--is-ancestor", "origin/main", "HEAD")).Code);
        Assert.Equal(await HeadAsync(workspace, "HEAD"), await HeadAsync(workspace, $"origin/{branch}"));

        // The edits stay uncommitted: the pushed merge carries only the base.
        Assert.Equal("package own\n", (await CaptureAsync(workspace, "git", "show", "HEAD:own.go")).Stdout);
        Assert.NotEqual(0, (await CaptureAsync(workspace, "git", "cat-file", "-e", "HEAD:new.go")).Code);
        Assert.Empty((await CaptureAsync(workspace, "git", "stash", "list")).Stdout.Trim());
    }

    [Fact]
    public async Task KeepsTheStash_WhenTheEditsDoNotApplyOnTheMergedBase()
    {
        if (!GitAvailable())
        {
            return;
        }

        var branch = "ws/keep/conflict";
        var workspace = await this.PublishedWorkstreamAsync(branch, "own.go", "package own\n");
        await this.AdvanceBaseAsync("readme", "README.md", "# repo from the base\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "README.md"), "# repo from the engineer\n");

        var merged = await this.git.MergeUpstreamIntoBranchAsync(this.repo, branch, "main");

        Assert.True(merged);
        Assert.Equal("# repo from the base\n", await File.ReadAllTextAsync(Path.Combine(workspace, "README.md")));
        Assert.Empty((await CaptureAsync(workspace, "git", "status", "--porcelain", "--untracked-files=no")).Stdout.Trim());

        var stashed = (await CaptureAsync(workspace, "git", "stash", "show", "-p", "stash@{0}")).Stdout;
        Assert.Contains("# repo from the engineer", stashed);
    }

    [Fact]
    public async Task LeavesNoStash_WhenTheWorktreeIsClean()
    {
        if (!GitAvailable())
        {
            return;
        }

        var branch = "ws/keep/clean";
        var workspace = await this.PublishedWorkstreamAsync(branch, "own.go", "package own\n");
        await this.AdvanceBaseAsync("clean", "sibling.go", "package sibling\n");

        var merged = await this.git.MergeUpstreamIntoBranchAsync(this.repo, branch, "main");

        Assert.True(merged);
        Assert.True(File.Exists(Path.Combine(workspace, "sibling.go")));
        Assert.Empty((await CaptureAsync(workspace, "git", "stash", "list")).Stdout.Trim());
    }

    /// <summary>
    /// harness:DSH-M4 stage 9.2-e2e stalled on 2026-12-05: its repo ignores .forge/,
    /// and stashing with a pathspec naming the ignored path exited 128 after saving
    /// the stash, so the merge threw and the workstream was marked stalled.
    /// </summary>
    [Fact]
    public async Task KeepsEdits_WhenTheRepoIgnoresForgeScratch()
    {
        if (!GitAvailable())
        {
            return;
        }

        var branch = "ws/keep/ignored-forge";
        var workspace = await this.PublishedWorkstreamAsync(branch, ".gitignore", ".forge/\n");
        await this.AdvanceBaseAsync("ignored", "sibling.go", "package sibling\n");
        Directory.CreateDirectory(Path.Combine(workspace, ".forge"));
        await File.WriteAllTextAsync(Path.Combine(workspace, ".forge", "state.json"), "{}\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "new_test.go"), "package e2e // new\n");

        var merged = await this.git.MergeUpstreamIntoBranchAsync(this.repo, branch, "main");

        Assert.True(merged);
        Assert.True(File.Exists(Path.Combine(workspace, "sibling.go")), "the base's new file must be merged in");
        Assert.Equal("package e2e // new\n", await File.ReadAllTextAsync(Path.Combine(workspace, "new_test.go")));
        Assert.Empty((await CaptureAsync(workspace, "git", "stash", "list")).Stdout.Trim());
    }

    private static async Task<string> HeadAsync(string cwd, string rev)
        => (await CaptureAsync(cwd, "git", "rev-parse", rev)).Stdout.Trim();

    private static async Task ConfigureGitIdentityAsync(string cwd)
    {
        await RunAsync(cwd, "git", "config", "user.email", "test@forge.local");
        await RunAsync(cwd, "git", "config", "user.name", "Forge Test");
    }

    private static async Task RunAsync(string cwd, string program, params string[] args)
    {
        var (code, _, stderr) = await CaptureAsync(cwd, program, args);
        if (code != 0)
        {
            throw new InvalidOperationException(
                $"{program} {string.Join(' ', args)} failed (exit {code}) in {cwd}: {stderr}");
        }
    }

    private static async Task<(int Code, string Stdout, string Stderr)> CaptureAsync(string cwd, string program, params string[] args)
    {
        var psi = new ProcessStartInfo(program)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static bool GitAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("git", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            p.WaitForExit(3_000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// A workstream branch off main with one committed and pushed file, as it stands
    /// after an iteration's commit and push.
    /// </summary>
    private async Task<string> PublishedWorkstreamAsync(string branch, string file, string content)
    {
        await this.git.EnsureBranchAsync(this.repo, branch, "main");
        var workspace = await this.git.EnsureWorktreeAsync(this.repo, branch, "main", worktreeSlug: branch.Replace('/', '-'));
        await File.WriteAllTextAsync(Path.Combine(workspace, file), content);
        await RunAsync(workspace, "git", "add", ".");
        await RunAsync(workspace, "git", "commit", "-m", $"ws: {file}");
        await RunAsync(workspace, "git", "push", "-u", "origin", branch);
        return workspace;
    }

    private async Task AdvanceBaseAsync(string label, string file, string content)
    {
        var siblingClone = Path.Combine(this.repoRoot, $"sibling-{label}");
        await RunAsync(this.repoRoot, "git", "clone", this.originPath, siblingClone);
        await ConfigureGitIdentityAsync(siblingClone);
        await RunAsync(siblingClone, "git", "checkout", "main");
        await File.WriteAllTextAsync(Path.Combine(siblingClone, file), content);
        await RunAsync(siblingClone, "git", "add", ".");
        await RunAsync(siblingClone, "git", "commit", "-m", $"Sibling: {label}");
        await RunAsync(siblingClone, "git", "push", "origin", "main");
    }
}