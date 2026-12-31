// -----------------------------------------------------------------------
// <copyright file="PreMergeGateBaseRefreshTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Diagnostics;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// The gates that run after review fixes, before a PR merges, test the branch
/// with the current base merged in. harness:IMPLEMENT-E2E-USING- stages H2 and
/// H4 (2026-12-10) ran theirs on the base they last saw: main had made the E2E
/// suite opt-in, but each gate still ran it, timed out three times, and the
/// stages stalled. These tests run
/// <see cref="CrewStoryArtifactStrategy.MergeBaseBeforePreMergeGateAsync"/>
/// against a real repo with a bare origin.
/// </summary>
public sealed class PreMergeGateBaseRefreshTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"forge-premerge-base-{Guid.NewGuid():N}");
    private string origin = string.Empty;
    private RealStoryGitOps git = null!;
    private RepoRow repo = null!;

    public async Task InitializeAsync()
    {
        if (!GitAvailable()) return;

        Directory.CreateDirectory(this.root);
        this.origin = Path.Combine(this.root, "origin.git");
        var clone = Path.Combine(this.root, "clone");
        await RunAsync(this.root, "git", "init", "--bare", "-b", "main", this.origin);
        await RunAsync(this.root, "git", "clone", this.origin, clone);
        await IdentityAsync(clone);
        await File.WriteAllTextAsync(Path.Combine(clone, "README.md"), "# repo\n");
        await RunAsync(clone, "git", "add", ".");
        await RunAsync(clone, "git", "commit", "-m", "Initial");
        await RunAsync(clone, "git", "push", "-u", "origin", "main");
        await RunAsync(clone, "git", "checkout", "-b", "parking");

        this.git = new RealStoryGitOps();
        this.repo = new RepoRow { Id = "repo-1", CloneRoot = clone };
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(this.root, recursive: true); }
        catch { /* best effort */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_Branch_Behind_Its_Base_Is_Gated_With_The_Base_Merged_In_And_The_Merge_Pushed()
    {
        if (!GitAvailable()) return;

        var branch = "ws/test/h4";
        var workspace = await this.BranchWithOwnCommitAsync(branch, "stage.txt", "the stage's change\n");

        // Main moves on after the branch's last base merge (the opt-in commit).
        await this.AdvanceMainAsync("opt-in", "tests/E2EOptIn.targets", "<Project />\n");

        var merged = await CrewStoryArtifactStrategy.MergeBaseBeforePreMergeGateAsync(
            this.git, this.repo, "ws-h4", branch, "main", logger: null, CancellationToken.None);

        Assert.True(merged);
        Assert.True(File.Exists(Path.Combine(workspace, "tests", "E2EOptIn.targets")), "the gate's tree holds main's change");
        Assert.True(File.Exists(Path.Combine(workspace, "stage.txt")), "the stage's own change stays");
        await RunAsync(this.repo.CloneRoot!, "git", "fetch", "origin");
        var (code, _, _) = await CaptureAsync(this.repo.CloneRoot!, "git", "merge-base", "--is-ancestor", "origin/main", $"origin/{branch}");
        Assert.True(code == 0, "the merge is pushed, so the PR merges what the gate tested");
    }

    [Fact]
    public async Task A_Branch_Already_On_Its_Base_Is_Left_As_It_Is()
    {
        if (!GitAvailable()) return;

        var branch = "ws/test/current";
        var workspace = await this.BranchWithOwnCommitAsync(branch, "stage.txt", "x\n");
        var (_, before, _) = await CaptureAsync(workspace, "git", "rev-parse", "HEAD");

        var merged = await CrewStoryArtifactStrategy.MergeBaseBeforePreMergeGateAsync(
            this.git, this.repo, "ws-current", branch, "main", logger: null, CancellationToken.None);

        Assert.True(merged);
        var (_, after, _) = await CaptureAsync(workspace, "git", "rev-parse", "HEAD");
        Assert.Equal(before.Trim(), after.Trim());
    }

    [Fact]
    public async Task A_Conflict_With_The_Base_Is_Reported_And_The_Branch_Is_Left_Unmerged()
    {
        if (!GitAvailable()) return;

        var branch = "ws/test/conflict";
        var workspace = await this.BranchWithOwnCommitAsync(branch, "shared.txt", "ws side\n");
        await this.AdvanceMainAsync("conflict", "shared.txt", "base side\n");

        var merged = await CrewStoryArtifactStrategy.MergeBaseBeforePreMergeGateAsync(
            this.git, this.repo, "ws-conflict", branch, "main", logger: null, CancellationToken.None);

        Assert.False(merged);
        var content = await File.ReadAllTextAsync(Path.Combine(workspace, "shared.txt"));
        Assert.Contains("ws side", content);
        Assert.DoesNotContain("<<<<<<<", content);
    }

    // harness:DSH-M5 stage 6.2, 2026-12-23: the branch conflicted with main in
    // two files, so the gate ran without the repair main had merged, and failed
    // in tests the PR does not touch.
    [Fact]
    public async Task A_Conflict_With_The_Base_Is_Resolved_And_The_Merge_Pushed_Before_The_Gates()
    {
        if (!GitAvailable()) return;

        var branch = "ws/test/resolved";
        var workspace = await this.BranchWithOwnCommitAsync(branch, "shared.txt", "ws side\n");
        await this.AdvanceMainAsync("resolved", "shared.txt", "base side\n");
        await this.AdvanceMainAsync("repair", "repair.txt", "what the gate needs\n");
        Assert.False(await CrewStoryArtifactStrategy.MergeBaseBeforePreMergeGateAsync(
            this.git, this.repo, "ws-resolved", branch, "main", logger: null, CancellationToken.None));

        IReadOnlyList<ConflictedFile>? seen = null;
        var outcome = await CrewStoryArtifactStrategy.ResolveBaseConflictBeforePreMergeGateAsync(
            this.git, this.repo, "ws-resolved", branch, "main",
            (files, _) =>
            {
                seen = files;
                return Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["shared.txt"] = "base side\nws side\n" });
            },
            logger: null,
            CancellationToken.None);

        Assert.True(outcome.Merged, outcome.Detail);
        Assert.Equal(new[] { "shared.txt" }, outcome.ConflictedFiles);
        Assert.NotNull(seen);
        Assert.Contains("<<<<<<<", Assert.Single(seen!).Content);
        Assert.Equal("base side\nws side\n", (await File.ReadAllTextAsync(Path.Combine(workspace, "shared.txt"))).Replace("\r\n", "\n"));
        Assert.True(File.Exists(Path.Combine(workspace, "repair.txt")), "the gate's tree holds what main merged since");
        await RunAsync(this.repo.CloneRoot!, "git", "fetch", "origin");
        var (code, _, _) = await CaptureAsync(this.repo.CloneRoot!, "git", "merge-base", "--is-ancestor", "origin/main", $"origin/{branch}");
        Assert.True(code == 0, "the resolved merge is pushed, so the PR merges what the gate tested");
    }

    [Fact]
    public async Task A_Conflict_That_Cannot_Be_Resolved_Names_Its_Files_And_Leaves_The_Branch_As_It_Was()
    {
        if (!GitAvailable()) return;

        var branch = "ws/test/unresolved";
        var workspace = await this.BranchWithOwnCommitAsync(branch, "shared.txt", "ws side\n");
        await this.AdvanceMainAsync("unresolved", "shared.txt", "base side\n");
        var (_, before, _) = await CaptureAsync(workspace, "git", "rev-parse", "HEAD");

        var failed = await CrewStoryArtifactStrategy.ResolveBaseConflictBeforePreMergeGateAsync(
            this.git, this.repo, "ws-unresolved", branch, "main",
            (_, _) => throw new InvalidOperationException("the resolver gave up"),
            logger: null,
            CancellationToken.None);

        Assert.False(failed.Merged);
        Assert.Equal(new[] { "shared.txt" }, failed.ConflictedFiles);
        Assert.Contains("the resolver gave up", failed.Detail);

        // A resolution that still holds conflict markers is refused the same way.
        var markers = await CrewStoryArtifactStrategy.ResolveBaseConflictBeforePreMergeGateAsync(
            this.git, this.repo, "ws-unresolved", branch, "main",
            (files, _) => Task.FromResult<IReadOnlyDictionary<string, string>>(
                files.ToDictionary(f => f.Path, f => f.Content, StringComparer.Ordinal)),
            logger: null,
            CancellationToken.None);

        Assert.False(markers.Merged);
        Assert.Equal(new[] { "shared.txt" }, markers.ConflictedFiles);

        var (_, after, _) = await CaptureAsync(workspace, "git", "rev-parse", "HEAD");
        Assert.Equal(before.Trim(), after.Trim());
        var (_, status, _) = await CaptureAsync(workspace, "git", "status", "--porcelain");
        Assert.True(string.IsNullOrWhiteSpace(status), $"no merge is left in progress: {status}");
        Assert.Equal("ws side\n", (await File.ReadAllTextAsync(Path.Combine(workspace, "shared.txt"))).Replace("\r\n", "\n"));
    }

    // harness:DSH-M5 stage 9.1, 2026-12-31: the merge before the PR kept the
    // branch's side of each conflicted block and dropped what stage 9.4 had
    // merged into the same list.
    [Fact]
    public async Task The_Merge_Before_A_Pr_Keeps_What_A_Sibling_Stage_Added_To_The_Same_List()
    {
        if (!GitAvailable()) return;

        await this.AdvanceMainAsync("list", "list.txt", "first\nlast\n");
        var branch = "ws/test/pr-merge";
        var workspace = await this.BranchWithOwnCommitAsync(branch, "list.txt", "first\ninspector\nlast\n");
        await this.AdvanceMainAsync("recall", "list.txt", "first\nrecall\nlast\n");

        var outcome = await CrewStoryArtifactStrategy.MergeBaseBeforePrAsync(
            this.git, this.repo, "ws-pr-merge", branch, "main",
            (files, _) =>
            {
                Assert.Contains("recall", Assert.Single(files).Content);
                return Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["list.txt"] = "first\ninspector\nrecall\nlast\n" });
            },
            logger: null,
            CancellationToken.None);

        Assert.NotNull(outcome);
        Assert.True(outcome!.Merged, outcome.Detail);
        Assert.Equal(new[] { "list.txt" }, outcome.ConflictedFiles);
        await RunAsync(this.repo.CloneRoot!, "git", "fetch", "origin");
        var (_, pushed, _) = await CaptureAsync(this.repo.CloneRoot!, "git", "show", $"origin/{branch}:list.txt");
        Assert.Equal("first\ninspector\nrecall\nlast\n", pushed.Replace("\r\n", "\n"));

        // Unresolved: the branch stays as it was, for the PR merge to settle.
        await this.AdvanceMainAsync("more", "list.txt", "first\nsearch\nrecall\nlast\n");
        var (_, before, _) = await CaptureAsync(workspace, "git", "rev-parse", "HEAD");
        var unresolved = await CrewStoryArtifactStrategy.MergeBaseBeforePrAsync(
            this.git, this.repo, "ws-pr-merge", branch, "main",
            (_, _) => throw new InvalidOperationException("the resolver gave up"),
            logger: null,
            CancellationToken.None);
        Assert.False(unresolved!.Merged);
        Assert.Equal(new[] { "list.txt" }, unresolved.ConflictedFiles);
        var (_, after, _) = await CaptureAsync(workspace, "git", "rev-parse", "HEAD");
        Assert.Equal(before.Trim(), after.Trim());
    }

    [Fact]
    public async Task Nothing_Is_Merged_Without_A_Repo_Or_A_Branch()
    {
        var git = new InMemoryStoryGitOps();
        Assert.Null(await CrewStoryArtifactStrategy.MergeBaseBeforePreMergeGateAsync(
            git, repo: null, "ws", "ws/b", "main", logger: null, CancellationToken.None));
        Assert.Null(await CrewStoryArtifactStrategy.MergeBaseBeforePreMergeGateAsync(
            git, new RepoRow { Id = "r" }, "ws", branch: "", "main", logger: null, CancellationToken.None));
    }

    private async Task<string> BranchWithOwnCommitAsync(string branch, string file, string content)
    {
        await this.git.EnsureBranchAsync(this.repo, branch, "main");
        var workspace = await this.git.EnsureWorktreeAsync(this.repo, branch, "main", worktreeSlug: branch.Replace('/', '-'));
        await File.WriteAllTextAsync(Path.Combine(workspace, file), content);
        await RunAsync(workspace, "git", "add", ".");
        await RunAsync(workspace, "git", "commit", "-m", $"ws: {file}");
        await RunAsync(workspace, "git", "push", "-u", "origin", branch);
        return workspace;
    }

    private async Task AdvanceMainAsync(string label, string file, string content)
    {
        var sibling = Path.Combine(this.root, $"sibling-{label}");
        await RunAsync(this.root, "git", "clone", this.origin, sibling);
        await IdentityAsync(sibling);
        var full = Path.Combine(sibling, file.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content);
        await RunAsync(sibling, "git", "add", ".");
        await RunAsync(sibling, "git", "commit", "-m", $"main: {label}");
        await RunAsync(sibling, "git", "push", "origin", "main");
    }

    private static async Task IdentityAsync(string cwd)
    {
        await RunAsync(cwd, "git", "config", "user.email", "test@forge.local");
        await RunAsync(cwd, "git", "config", "user.name", "Forge Test");
    }

    private static async Task RunAsync(string cwd, string program, params string[] args)
    {
        var (code, _, stderr) = await CaptureAsync(cwd, program, args);
        if (code != 0)
        {
            throw new InvalidOperationException($"{program} {string.Join(' ', args)} failed (exit {code}) in {cwd}: {stderr}");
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
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await stdout, await stderr);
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