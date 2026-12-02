// -----------------------------------------------------------------------
// <copyright file="IterationBaseMergeTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Diagnostics;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// 2026-12-02 — <see cref="IStoryGitOps.MergeBaseAtIterationStartAsync"/> keeps an impl
/// worktree on the current base between gen/eval iterations. Observed 2026-12-01 on
/// harness:DSH-VET-BASE: four stages sat at score 89 for hours because each evaluator
/// required acceptance on current main, the engineer may not rebase or merge, and Forge
/// merged the base only at worktree creation and after a pass. These tests run the merge
/// against a real bare origin and clone, and pin that it never loses the engineer's work:
/// it merges only a clean, fully pushed branch, pushes the merge so the per-iteration
/// change count stays the engineer's own, and leaves the branch untouched otherwise.
/// </summary>
public class IterationBaseMergeTests : IAsyncLifetime
{
    private readonly string repoRoot = Path.Combine(Path.GetTempPath(), $"forge-iter-base-{Guid.NewGuid():N}");
    private string originPath = string.Empty;
    private RealStoryGitOps git = null!;
    private RepoRow repo = null!;

    public async Task InitializeAsync()
    {
        if (!GitAvailable()) return;

        Directory.CreateDirectory(this.repoRoot);
        this.originPath = Path.Combine(this.repoRoot, "origin.git");
        var clonePath = Path.Combine(this.repoRoot, "clone");

        await RunAsync(this.repoRoot, "git", "init", "--bare", "-b", "main", this.originPath);
        await RunAsync(this.repoRoot, "git", "clone", this.originPath, clonePath);
        await ConfigureGitIdentityAsync(clonePath);
        await File.WriteAllTextAsync(Path.Combine(clonePath, "README.md"), "# repo\n");
        Directory.CreateDirectory(Path.Combine(clonePath, ".forge"));
        await File.WriteAllTextAsync(Path.Combine(clonePath, ".forge", "iter-notes.md"), "notes\n");
        await RunAsync(clonePath, "git", "add", ".");
        await RunAsync(clonePath, "git", "commit", "-m", "Initial");
        await RunAsync(clonePath, "git", "push", "-u", "origin", "main");
        await RunAsync(clonePath, "git", "checkout", "-b", "parking");

        this.git = new RealStoryGitOps();
        this.repo = new RepoRow { Id = "repo-1", CloneRoot = clonePath };
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(this.repoRoot, recursive: true); }
        catch { /* best effort */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task MergesTheAdvancedBase_PushesIt_AndLeavesNoChangesForTheIterationCount()
    {
        if (!GitAvailable()) return;
        var workspace = await this.PublishedWorkstreamAsync("ws/iter/merged", "own.go", "package own\n");
        await this.AdvanceBaseAsync("sibling", "sibling.go", "package sibling\n");

        var result = await this.git.MergeBaseAtIterationStartAsync(workspace, "main");

        Assert.Equal(IterationBaseMergeOutcome.Merged, result.Outcome);
        Assert.True(File.Exists(Path.Combine(workspace, "own.go")), "the engineer's file must survive the merge");
        Assert.True(File.Exists(Path.Combine(workspace, "sibling.go")), "the base's new file must be in the worktree");
        Assert.Equal(await HeadAsync(workspace, "origin/main"), result.BaseSha);
        Assert.Equal(0, (await CaptureAsync(workspace, "git", "merge-base", "--is-ancestor", "origin/main", "HEAD")).Code);
        Assert.Equal(await HeadAsync(workspace, "HEAD"), await HeadAsync(workspace, "origin/ws/iter/merged"));

        // The per-iteration no-progress / off-task count diffs against origin/{branch};
        // the pushed merge must not show up there as the engineer's work.
        var changed = await this.git.GetChangedFilesAsync(repo: null, worktreePath: workspace);
        Assert.Empty(changed);
    }

    [Fact]
    public async Task ReportsUpToDate_WhenTheBaseHasNotMoved()
    {
        if (!GitAvailable()) return;
        var workspace = await this.PublishedWorkstreamAsync("ws/iter/current", "own.go", "package own\n");
        var before = await HeadAsync(workspace, "HEAD");

        var result = await this.git.MergeBaseAtIterationStartAsync(workspace, "main");

        Assert.Equal(IterationBaseMergeOutcome.UpToDate, result.Outcome);
        Assert.Equal(before, await HeadAsync(workspace, "HEAD"));
    }

    [Fact]
    public async Task SkipsAndKeepsTheEdit_WhenATrackedFileHasUncommittedChanges()
    {
        if (!GitAvailable()) return;
        var workspace = await this.PublishedWorkstreamAsync("ws/iter/dirty", "own.go", "package own\n");
        await this.AdvanceBaseAsync("sibling-dirty", "sibling.go", "package sibling\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "own.go"), "package own // in progress\n");
        var before = await HeadAsync(workspace, "HEAD");

        var result = await this.git.MergeBaseAtIterationStartAsync(workspace, "main");

        Assert.Equal(IterationBaseMergeOutcome.SkippedDirty, result.Outcome);
        Assert.Contains("own.go", result.Detail);
        Assert.Equal(before, await HeadAsync(workspace, "HEAD"));
        Assert.Equal("package own // in progress\n", await File.ReadAllTextAsync(Path.Combine(workspace, "own.go")));
        Assert.False(File.Exists(Path.Combine(workspace, "sibling.go")));
    }

    [Fact]
    public async Task MergesAndKeepsTheNotes_WhenOnlyForgeScratchIsEdited()
    {
        if (!GitAvailable()) return;
        var workspace = await this.PublishedWorkstreamAsync("ws/iter/notes", "own.go", "package own\n");
        await this.AdvanceBaseAsync("sibling-notes", "sibling.go", "package sibling\n");
        var notes = Path.Combine(workspace, ".forge", "iter-notes.md");
        await File.WriteAllTextAsync(notes, "this iteration's notes\n");

        var result = await this.git.MergeBaseAtIterationStartAsync(workspace, "main");

        Assert.Equal(IterationBaseMergeOutcome.Merged, result.Outcome);
        Assert.True(File.Exists(Path.Combine(workspace, "sibling.go")));
        Assert.Equal("this iteration's notes\n", await File.ReadAllTextAsync(notes));
    }

    [Fact]
    public async Task SkipsAndKeepsTheCommit_WhenTheBranchHasUnpushedCommits()
    {
        if (!GitAvailable()) return;
        var workspace = await this.PublishedWorkstreamAsync("ws/iter/unpushed", "own.go", "package own\n");
        await this.AdvanceBaseAsync("sibling-unpushed", "sibling.go", "package sibling\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "later.go"), "package own\n");
        await RunAsync(workspace, "git", "add", ".");
        await RunAsync(workspace, "git", "commit", "-m", "not pushed yet");
        var before = await HeadAsync(workspace, "HEAD");

        var result = await this.git.MergeBaseAtIterationStartAsync(workspace, "main");

        Assert.Equal(IterationBaseMergeOutcome.SkippedUnpublished, result.Outcome);
        Assert.Equal(before, await HeadAsync(workspace, "HEAD"));
        Assert.False(File.Exists(Path.Combine(workspace, "sibling.go")));
    }

    [Fact]
    public async Task AbortsWithoutTakingASide_OnARealConflict()
    {
        if (!GitAvailable()) return;
        var workspace = await this.PublishedWorkstreamAsync("ws/iter/conflict", "shared.go", "package m\n\nconst V = \"ws-side\"\n");
        await this.AdvanceBaseAsync("base-conflict", "shared.go", "package m\n\nconst V = \"base-side\"\n");
        var before = await HeadAsync(workspace, "HEAD");

        var result = await this.git.MergeBaseAtIterationStartAsync(workspace, "main");

        Assert.Equal(IterationBaseMergeOutcome.Conflict, result.Outcome);
        Assert.Contains("shared.go", result.Detail);
        Assert.Equal(before, await HeadAsync(workspace, "HEAD"));
        Assert.Equal(before, await HeadAsync(workspace, "origin/ws/iter/conflict"));
        var content = await File.ReadAllTextAsync(Path.Combine(workspace, "shared.go"));
        Assert.Contains("ws-side", content);
        Assert.DoesNotContain("<<<<<<<", content);
        Assert.Empty((await CaptureAsync(workspace, "git", "status", "--porcelain", "--untracked-files=no")).Stdout.Trim());
    }

    [Fact]
    public async Task TellsTheGenerator_WhenTheBaseCameIn_AndStaysSilentWhenCurrent()
    {
        if (!GitAvailable()) return;
        var strategy = this.Strategy();
        var workspace = await this.PublishedWorkstreamAsync("ws/iter/note", "own.go", "package own\n");

        var quiet = await strategy.MergeBaseAtIterationStartAsync("wi-note", workspace, "main", 2, null, null, CancellationToken.None);
        Assert.Null(quiet);

        await this.AdvanceBaseAsync("sibling-note", "sibling.go", "package sibling\n");
        var baseSha = (await CaptureAsync(workspace, "git", "ls-remote", "origin", "refs/heads/main")).Stdout[..8];
        var note = await strategy.MergeBaseAtIterationStartAsync("wi-note", workspace, "main", 3, null, null, CancellationToken.None);

        Assert.NotNull(note);
        Assert.Contains("merged the current origin/main", note);
        Assert.Contains(baseSha, note);
        Assert.True(File.Exists(Path.Combine(workspace, "sibling.go")));
    }

    [Fact]
    public async Task TellsTheGeneratorNotToMergeItself_OnAConflict()
    {
        if (!GitAvailable()) return;
        var strategy = this.Strategy();
        var workspace = await this.PublishedWorkstreamAsync("ws/iter/note-conflict", "shared.go", "package m\n\nconst V = \"ws-side\"\n");
        await this.AdvanceBaseAsync("note-conflict", "shared.go", "package m\n\nconst V = \"base-side\"\n");

        var note = await strategy.MergeBaseAtIterationStartAsync("wi-conflict", workspace, "main", 2, null, null, CancellationToken.None);

        Assert.NotNull(note);
        Assert.Contains("conflicts with this branch", note);
        Assert.Contains("shared.go", note);
        Assert.Contains("Do not merge or rebase yourself", note);
    }

    private CrewStoryArtifactStrategy Strategy()
        => new(
            new NullScopeFactory(), null!,
            new Forge.Api.Realtime.TaskChannel(new NullHubContext(), new NullScopeFactory(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Forge.Api.Realtime.TaskChannel>.Instance),
            null!, null!, this.git, null!, null!);

    /// <summary>
    /// A workstream branch off main with one committed and pushed file, as it stands
    /// after an iteration's CommitAllAndPushAsync.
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