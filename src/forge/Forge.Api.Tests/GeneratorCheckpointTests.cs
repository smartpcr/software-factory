// -----------------------------------------------------------------------
// <copyright file="GeneratorCheckpointTests.cs" company="Microsoft Corp.">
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
using Forge.Api.Persistence;
using Forge.Api.Realtime;
using Forge.Api.Services;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// <see cref="GeneratorCheckpoint"/>: a generator turn that finished before a
/// Forge.Api restart is graded on resume instead of run again (hci:HUB-E2E 8.6a1
/// iteration 5, 2026-12-11: the 4:00 PM restart hit the evaluator one minute in,
/// and recovery re-ran a $22.56 generator turn).
/// </summary>
public sealed class GeneratorCheckpointTests
{
    private const string Fence = "```";
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 23, 59, 0, TimeSpan.Zero);

    [Fact]
    public async Task FindAsync_Returns_Only_An_Ungraded_Checkpoint_Of_This_Iteration_And_Generator()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrate */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string wi = "ws-ckpt-find";

        Assert.Null(await GeneratorCheckpoint.FindAsync(db, wi, 5, "YS4", T0, default));

        // An earlier iteration's checkpoint, then this iteration's.
        await GeneratorCheckpoint.SaveAsync(db, wi, State(4, "tree-4"), T0.AddHours(-2), default);
        await GeneratorCheckpoint.SaveAsync(db, wi, State(5, "tree-5"), T0.AddMinutes(-90), default);
        AddRow(db, wi, 4);
        await db.SaveChangesAsync();

        var found = await GeneratorCheckpoint.FindAsync(db, wi, 5, "YS4", T0, default);
        Assert.NotNull(found);
        Assert.Equal(("tree-5", "sha-5", 22.56m), (found!.State.Tree, found.State.LastGreenGateSha, found.State.Output.CostUsd));
        Assert.Equal("the turn's text", found.State.Output.OutputText);
        Assert.Equal(T0.AddMinutes(-91), found.State.SteeringReadAt);
        Assert.False(found.State.Output.Replayed);

        // Another iteration, another generator, or too old: run the generator.
        Assert.Null(await GeneratorCheckpoint.FindAsync(db, wi, 6, "YS4", T0, default));
        Assert.Null(await GeneratorCheckpoint.FindAsync(db, wi, 5, "BH", T0, default));
        Assert.Null(await GeneratorCheckpoint.FindAsync(db, wi, 5, "YS4", T0.AddMinutes(-90) + GeneratorCheckpoint.MaxAge + TimeSpan.FromSeconds(1), default));

        // Once the iteration has a row (scored, or stopped for a plan gap), the turn is spent.
        AddRow(db, wi, 5);
        await db.SaveChangesAsync();
        Assert.Null(await GeneratorCheckpoint.FindAsync(db, wi, 5, "YS4", T0, default));
    }

    [Fact]
    public async Task SaveAsync_Caps_Long_Text()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrate */ }
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string wi = "ws-ckpt-cap";

        var big = new string('x', GeneratorCheckpoint.MaxTextChars + 10);
        var state = State(1, "tree-1") with { Output = new GeneratorRunOutput(big, 1m, ReasoningText: big) };
        await GeneratorCheckpoint.SaveAsync(db, wi, state, T0, default);

        var found = await GeneratorCheckpoint.FindAsync(db, wi, 1, "YS4", T0, default);
        Assert.NotNull(found);
        Assert.StartsWith(new string('x', GeneratorCheckpoint.MaxTextChars), found!.State.Output.OutputText);
        Assert.EndsWith("[truncated by Forge's generator checkpoint]", found.State.Output.OutputText);
        Assert.EndsWith("[truncated by Forge's generator checkpoint]", found.State.Output.ReasoningText);
    }

    [Fact]
    public async Task WorktreeMatchesAsync_Ignores_Forge_Scratch_And_Rejects_Any_Other_Change()
    {
        var repo = Directory.CreateTempSubdirectory("gen-ckpt-").FullName;
        try
        {
            Git(repo, "init", "-q");
            Write(repo, "src/a.rs", "fn a() {}\n");
            Write(repo, ".forge/waiting.json", "{}");
            Git(repo, "add", "-A");
            Git(repo, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "iter 5");
            var tree = await WorktreeContentTree.TreeAsync(repo, CancellationToken.None);
            Assert.NotNull(tree);

            Assert.True(await GeneratorCheckpoint.WorktreeMatchesAsync(repo, tree!, CancellationToken.None));

            // The agent's scratch notes change between the turn and the resume.
            Write(repo, ".forge/iter-notes.md", "notes");
            Assert.True(await GeneratorCheckpoint.WorktreeMatchesAsync(repo, tree!, CancellationToken.None));

            // Any real change, committed or not: the checkpoint no longer describes the worktree.
            Write(repo, "src/b.rs", "fn b() {}\n");
            Assert.False(await GeneratorCheckpoint.WorktreeMatchesAsync(repo, tree!, CancellationToken.None));

            // An unknown tree id (git fails): run the generator.
            File.Delete(Path.Combine(repo, "src/b.rs"));
            Assert.False(await GeneratorCheckpoint.WorktreeMatchesAsync(repo, "0000000000000000000000000000000000000000", CancellationToken.None));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(repo, recursive: true);
        }
    }

    [Fact]
    public async Task A_Replayed_Turn_Is_Graded_Without_Writing_Its_Usage_Again()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient()) { /* boot + migrate */ }
        using var scope = f.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string wi = "wi-ckpt-replay";
        db.WorkItems.Add(new WorkItemRow
        {
            RepoId = ForgeSeed.DefaultRepoId,
            Id = wi, Type = "step", Track = "design", State = "active",
            Title = "T", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var loop = new DeliverableLoop(control, db, scope.ServiceProvider.GetService<TaskChannel>());
        var generatorRuns = 0;
        var req = new DeliverableLoopRequest(
            wi, "crew-x", "G1", "E1",
            Generator: (_, _, _) =>
            {
                generatorRuns++;
                return Task.FromResult(new GeneratorRunOutput("replayed turn", 22.56m, 1000, 200, Replayed: true));
            },
            Evaluator: (_, _, _) => Task.FromResult(new EvaluatorRunOutput(Fence + "json\n{ \"score\": 95 }\n" + Fence, 0.05m, 500, 100)));

        var result = await loop.RunAsync(req, CancellationToken.None);

        Assert.Equal("pass", result.FinalVerdict);
        Assert.Equal(1, generatorRuns);
        var usage = await control.AgentUsage.AsNoTracking().Where(u => u.TaskId == wi).ToListAsync();
        Assert.Equal(new[] { "evaluator" }, usage.Select(u => u.CostCategory));
        var row = await db.Deliverables.AsNoTracking().SingleAsync(d => d.WorkItemId == wi);
        Assert.Equal(22.56m, row.GenCostUsd);
    }

    private static GeneratorCheckpoint.State State(int iter, string tree) =>
        new(iter, "YS4", tree, $"sha-{iter}", T0.AddMinutes(-91), new GeneratorRunOutput("the turn's text", 22.56m, 7_569_324, 49_099, ReasoningText: "why", ToolCallCount: 71));

    private static void AddRow(ProductDbContext db, string workItemId, int iter) =>
        db.Deliverables.Add(new DeliverableRow
        {
            WorkItemId = workItemId,
            CrewId = "crew-eng",
            GeneratorAgentId = "YS4",
            EvaluatorAgentId = "BH",
            Iter = iter,
            Score = 89,
            DimsJson = "{}",
            Verdict = "iterate",
            Notes = string.Empty,
            CreatedAt = T0,
        });

    private static void Write(string repo, string path, string text)
    {
        var full = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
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