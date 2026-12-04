// -----------------------------------------------------------------------
// <copyright file="CommitFilesBinaryPreservationTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Diagnostics;
using System.Text;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// Regression: <see cref="RealStoryGitOps.CommitFilesAsync"/> must not rewrite a
/// worktree file whose bytes are the source of the string it was handed.
///
/// <para>The workstream producers read every changed file with
/// <c>File.ReadAllText</c> and pass the map back to <c>CommitFilesAsync</c>,
/// which used to <c>File.WriteAllText</c> each one into the same worktree.
/// For a binary that round-trip turns every invalid UTF-8 byte into U+FFFD
/// (EF BF BD). Observed on harness:PORT-OPA-TO-.NET stage 1.2 (2026-12-04): the
/// agent's iteration commit held valid <c>cases.tar.gz</c> and golden archives,
/// the Forge "impl(...)" commit corrupted all four, and every later stage that
/// read the corpus failed its test gate with "unsupported compression
/// method".</para>
/// </summary>
public class CommitFilesBinaryPreservationTests : IAsyncLifetime
{
    private const string Branch = "ws/local-TEST-STORY/stage-binary";
    private const string Slug = "stage-binary";

    private readonly List<string> tempDirs = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        foreach (var d in this.tempDirs)
        {
            try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { /* best-effort */ }
        }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ProducerRoundTrip_BinaryAndBomFiles_CommitOriginalBytes()
    {
        if (!GitAvailable()) return;

        var cloneDir = await this.CreateRepoAsync();
        var git = new RealStoryGitOps();
        var repo = new RepoRow { Id = "repo-bin", Kind = "github", CloneRoot = cloneDir };
        await git.EnsureBranchAsync(repo, Branch, "main");
        var wt = await git.EnsureWorktreeAsync(repo, Branch, "main", worktreeSlug: Slug);

        // gzip magic followed by bytes that are not valid UTF-8.
        var gz = new byte[] { 0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02, 0xff, 0xc3, 0x28, 0x80, 0xfe, 0x00, 0x9d };
        var bom = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("<Project />\r\n")).ToArray();
        const string GzPath = "testdata/cases.tar.gz";
        const string BomPath = "src/App/App.csproj";

        // The agent writes the files in place (as the engineer does in its worktree).
        Directory.CreateDirectory(Path.Combine(wt, "testdata"));
        Directory.CreateDirectory(Path.Combine(wt, "src", "App"));
        await File.WriteAllBytesAsync(Path.Combine(wt, "testdata", "cases.tar.gz"), gz);
        await File.WriteAllBytesAsync(Path.Combine(wt, "src", "App", "App.csproj"), bom);

        // The producer reads them back as text, exactly like ProduceWorkstreamChangesAsync.
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GzPath] = await File.ReadAllTextAsync(Path.Combine(wt, "testdata", "cases.tar.gz")),
            [BomPath] = await File.ReadAllTextAsync(Path.Combine(wt, "src", "App", "App.csproj")),
        };

        await git.CommitFilesAsync(repo, Branch, Slug, files, "impl(ws): binary");

        Assert.Equal(gz, await GitBlobAsync(wt, $"HEAD:{GzPath}"));
        Assert.Equal(bom, await GitBlobAsync(wt, $"HEAD:{BomPath}"));
    }

    [Fact]
    public async Task ChangedContent_IsStillWritten()
    {
        if (!GitAvailable()) return;

        var cloneDir = await this.CreateRepoAsync();
        var git = new RealStoryGitOps();
        var repo = new RepoRow { Id = "repo-txt", Kind = "github", CloneRoot = cloneDir };
        await git.EnsureBranchAsync(repo, Branch, "main");
        var wt = await git.EnsureWorktreeAsync(repo, Branch, "main", worktreeSlug: Slug);

        Directory.CreateDirectory(Path.Combine(wt, "src"));
        await File.WriteAllTextAsync(Path.Combine(wt, "src", "a.txt"), "old\n");

        await git.CommitFilesAsync(
            repo, Branch, Slug,
            new Dictionary<string, string> { ["src/a.txt"] = "new\n", ["src/b.txt"] = "fresh\n" },
            "impl(ws): text");

        Assert.Equal("new\n", Encoding.UTF8.GetString(await GitBlobAsync(wt, "HEAD:src/a.txt")));
        Assert.Equal("fresh\n", Encoding.UTF8.GetString(await GitBlobAsync(wt, "HEAD:src/b.txt")));
    }

    private async Task<string> CreateRepoAsync()
    {
        var id = Guid.NewGuid().ToString("N");
        var remoteDir = Path.Combine(Path.GetTempPath(), $"forge-bin-remote-{id}");
        var seedDir = Path.Combine(Path.GetTempPath(), $"forge-bin-seed-{id}");
        var cloneDir = Path.Combine(Path.GetTempPath(), $"forge-bin-clone-{id}");
        this.tempDirs.Add(remoteDir);
        this.tempDirs.Add(seedDir);
        this.tempDirs.Add(cloneDir);

        Directory.CreateDirectory(remoteDir);
        await Git(remoteDir, "init", "--bare", "-b", "main");

        Directory.CreateDirectory(seedDir);
        await Git(seedDir, "init", "-b", "main");
        await Git(seedDir, "config", "user.email", "test@forge.local");
        await Git(seedDir, "config", "user.name", "Forge Test");
        await File.WriteAllTextAsync(Path.Combine(seedDir, "README.md"), "seed\n");
        await Git(seedDir, "add", "README.md");
        await Git(seedDir, "commit", "-m", "seed");
        await Git(seedDir, "remote", "add", "origin", remoteDir);
        await Git(seedDir, "push", "-u", "origin", "main");

        await Git(Path.GetTempPath(), "clone", remoteDir, cloneDir);
        await Git(cloneDir, "config", "user.email", "test@forge.local");
        await Git(cloneDir, "config", "user.name", "Forge Test");
        await Git(cloneDir, "config", "core.autocrlf", "false");
        return cloneDir;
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
            p.WaitForExit(2_000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<byte[]> GitBlobAsync(string cwd, string spec)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("cat-file");
        psi.ArgumentList.Add("blob");
        psi.ArgumentList.Add(spec);
        using var p = Process.Start(psi)!;
        var stderrTask = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms);
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"git cat-file blob {spec} failed in '{cwd}': {await stderrTask}");
        }
        return ms.ToArray();
    }

    private static async Task Git(string cwd, params string[] args)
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
        var stderrTask = p.StandardError.ReadToEndAsync();
        await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed in '{cwd}': {await stderrTask}");
        }
    }
}