// -----------------------------------------------------------------------
// <copyright file="MergeSyncKeepsLocalWorkTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Diagnostics;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// After every PR merge Forge syncs the local base branch, and the checkout
/// it finds for that branch is often the repository's own main checkout,
/// where people and other sessions work. The sync ran
/// <c>git reset --hard origin/{base}</c> there, so each merge discarded their
/// uncommitted edits and local-only commits (os-context, 2026-12-14 17:24:
/// the sync after plan PR #209 dropped 5 local commits and every uncommitted
/// change in E:\work\os\os-context). These tests run the real
/// <see cref="RealStoryGitOps"/> against real temp repos: a checkout with
/// local work keeps it, a clean one still catches up with origin, and the
/// base-branch rebase refuses rather than reset over local work.
/// </summary>
public class MergeSyncKeepsLocalWorkTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"forge-mergesync-{Guid.NewGuid():N}");
    private RealStoryGitOps git = null!;
    private RepoRow repo = null!;
    private string clone = string.Empty;
    private string other = string.Empty;

    public async Task InitializeAsync()
    {
        if (!GitAvailable()) return;

        Directory.CreateDirectory(this.root);
        var origin = Path.Combine(this.root, "origin.git");
        this.clone = Path.Combine(this.root, "clone");
        this.other = Path.Combine(this.root, "other");

        await RunAsync(this.root, "git", "init", "--bare", "-b", "main", origin);
        await RunAsync(this.root, "git", "clone", origin, this.clone);
        await ConfigureGitIdentityAsync(this.clone);
        await File.WriteAllTextAsync(Path.Combine(this.clone, "README.md"), "# readme\n");
        await RunAsync(this.clone, "git", "add", ".");
        await RunAsync(this.clone, "git", "commit", "-m", "Initial");
        await RunAsync(this.clone, "git", "push", "-u", "origin", "main");

        // A second clone stands in for the upstream merge: it pushes the
        // commit the merged PR brought, so origin/main moves ahead of the
        // checkout under test, as it does after a real merge.
        await RunAsync(this.root, "git", "clone", origin, this.other);
        await ConfigureGitIdentityAsync(this.other);

        this.git = new RealStoryGitOps();
        this.repo = new RepoRow { Id = "repo-1", CloneRoot = this.clone };
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(this.root, recursive: true); }
        catch { /* best effort */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task MergeSync_KeepsUncommittedEditsAndUntrackedFiles_InTheMainCheckout()
    {
        if (!GitAvailable()) return;

        // The merged PR adds suite.ps1; the checkout has an untracked file of
        // the same name, which reset --hard deletes, and an uncommitted edit
        // to a tracked file, which reset --hard discards.
        var mergedHead = await this.PushFromOtherAsync("suite.ps1", "from the merged PR\n");
        await File.WriteAllTextAsync(Path.Combine(this.clone, "suite.ps1"), "operator's untracked copy\n");
        await File.WriteAllTextAsync(Path.Combine(this.clone, "README.md"), "# readme\noperator's edit\n");
        var headBefore = await this.RevParseAsync("HEAD");

        await this.git.MergeAsync(this.repo, "main", "main", CancellationToken.None);

        Assert.Equal("operator's untracked copy\n", await File.ReadAllTextAsync(Path.Combine(this.clone, "suite.ps1")));
        Assert.Equal("# readme\noperator's edit\n", await File.ReadAllTextAsync(Path.Combine(this.clone, "README.md")));
        Assert.Equal(headBefore, await this.RevParseAsync("HEAD"));
        Assert.Equal(mergedHead, await this.RevParseAsync("origin/main"));
    }

    [Fact]
    public async Task MergeSync_KeepsLocalOnlyCommits_InTheMainCheckout()
    {
        if (!GitAvailable()) return;

        var mergedHead = await this.PushFromOtherAsync("merged.txt", "merged\n");
        await File.WriteAllTextAsync(Path.Combine(this.clone, "local.txt"), "not pushed yet\n");
        await RunAsync(this.clone, "git", "add", "local.txt");
        await RunAsync(this.clone, "git", "commit", "-m", "Local only");
        var localCommit = await this.RevParseAsync("HEAD");

        await this.git.MergeAsync(this.repo, "main", "main", CancellationToken.None);

        Assert.Equal(localCommit, await this.RevParseAsync("HEAD"));
        Assert.True(File.Exists(Path.Combine(this.clone, "local.txt")), "the local-only commit's file was removed");
        Assert.Equal(mergedHead, await this.RevParseAsync("origin/main"));
    }

    [Fact]
    public async Task MergeSync_FastForwardsACleanCheckout()
    {
        if (!GitAvailable()) return;

        var mergedHead = await this.PushFromOtherAsync("merged.txt", "merged\n");

        await this.git.MergeAsync(this.repo, "main", "main", CancellationToken.None);

        Assert.Equal(mergedHead, await this.RevParseAsync("HEAD"));
        Assert.Equal("merged\n", await File.ReadAllTextAsync(Path.Combine(this.clone, "merged.txt")));
    }

    [Fact]
    public async Task LocalWork_IgnoresForgesOwnWorktreeFolder()
    {
        if (!GitAvailable()) return;

        // No .gitignore entry: Forge's stage worktrees under .worktree must
        // not count as somebody's work, or a clean checkout would never sync.
        Directory.CreateDirectory(Path.Combine(this.clone, ".worktree", "stage-1"));
        await File.WriteAllTextAsync(Path.Combine(this.clone, ".worktree", "stage-1", "file.txt"), "stage work\n");

        Assert.Null(await this.git.DescribeLocalWorkAsync(this.clone, "main", CancellationToken.None));

        await File.WriteAllTextAsync(Path.Combine(this.clone, "scratch.txt"), "operator\n");
        var work = await this.git.DescribeLocalWorkAsync(this.clone, "main", CancellationToken.None);
        Assert.NotNull(work);
        Assert.Contains("1 uncommitted or untracked path", work);
    }

    [Fact]
    public async Task RebaseBaseBranch_RefusesToResetOverLocalWork()
    {
        if (!GitAvailable()) return;

        // A spawn based on `feature` rebases it onto main; the checkout on
        // `feature` holds an uncommitted edit that a reset would discard.
        await RunAsync(this.clone, "git", "checkout", "-b", "feature");
        await RunAsync(this.clone, "git", "push", "-u", "origin", "feature");
        await this.PushFromOtherAsync("upstream.txt", "upstream\n");
        await File.WriteAllTextAsync(Path.Combine(this.clone, "README.md"), "# readme\noperator's edit\n");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => this.git.RebaseBaseBranchAsync(this.repo, "feature", "main", CancellationToken.None));

        Assert.Contains("not resetting", ex.Message);
        Assert.Equal("# readme\noperator's edit\n", await File.ReadAllTextAsync(Path.Combine(this.clone, "README.md")));
    }

    private async Task<string> PushFromOtherAsync(string file, string content)
    {
        await RunAsync(this.other, "git", "pull", "--ff-only", "origin", "main");
        await File.WriteAllTextAsync(Path.Combine(this.other, file), content);
        await RunAsync(this.other, "git", "add", file);
        await RunAsync(this.other, "git", "commit", "-m", $"Merged PR adds {file}");
        await RunAsync(this.other, "git", "push", "origin", "main");
        var (_, head, _) = await CaptureAsync(this.other, "git", "rev-parse", "HEAD");
        return head.Trim();
    }

    private async Task<string> RevParseAsync(string rev)
    {
        var (code, stdout, stderr) = await CaptureAsync(this.clone, "git", "rev-parse", rev);
        Assert.True(code == 0, $"git rev-parse {rev} failed: {stderr}");
        return stdout.Trim();
    }

    private static async Task ConfigureGitIdentityAsync(string cwd)
    {
        await RunAsync(cwd, "git", "config", "user.email", "test@forge.local");
        await RunAsync(cwd, "git", "config", "user.name", "Forge Test");
        await RunAsync(cwd, "git", "config", "core.autocrlf", "false");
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
        foreach (var a in args) psi.ArgumentList.Add(a);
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
        catch { return false; }
    }
}