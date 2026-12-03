// -----------------------------------------------------------------------
// <copyright file="RuleStoryChoiceTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services.Rules;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// Phase 111 — in the Story policies dialog the operator picks single rules of
/// a policy for a whole story, not only whole policies. A rule picked for the
/// story reaches every workstream of it on its own; a rule left out of the
/// story stays out even where a policy that contains it applies; a choice on
/// one workstream still wins over both.
/// </summary>
public sealed class RuleStoryChoiceTests
{
    private const string Story = "story harness:DSH-M4";

    private static readonly RuleSpec LongChecks = new("r-long", "Long-running checks", "Never run the full gate in an iteration.", true);
    private static readonly RuleSpec ScopedVet = new("r-vet", "Scoped vet and test", "Vet and test only the packages you changed.", true);
    private static readonly RuleSpec FakeSpawner = new("r-fake", "Use the fake spawner", "Prefer the fake spawner in unit tests.", true);
    private static readonly PolicySpec HarnessGate = new("p-gate", "Harness gate", new[] { "r-long", "r-vet" }, Array.Empty<string>(), true);
    private static readonly PolicySpec Fakes = new("p-fakes", "Test doubles", new[] { "r-fake" }, Array.Empty<string>(), true);

    private static WorkItemRules Resolve(Dictionary<string, bool>? storyChoices, Dictionary<string, bool>? ruleOverrides = null) =>
        RuleCatalogResolver.Resolve(
            new RuleSubject("ws-6-6", "agent-plugin", "impl", "Telemetry exporter", "spawn-m4"),
            "harness",
            Array.Empty<RuleTagSpec>(),
            new[] { HarnessGate, Fakes },
            new[] { LongChecks, ScopedVet, FakeSpawner },
            ruleOverrides: ruleOverrides,
            reach: new[] { new PolicyReach("p-gate", PolicyScopes.Story, Story) },
            storyRuleChoices: storyChoices,
            storyLabel: Story);

    [Fact]
    public void ARulePickedForTheStory_AppliesOnItsOwn_AndThePromptSaysSo()
    {
        var r = Resolve(new() { ["r-fake"] = true });

        Assert.Equal(new[] { "r-long", "r-vet", "r-fake" }, r.Rules.Select(x => x.Id));
        var fake = r.Choices.Single(c => c.Id == "r-fake");
        Assert.True(fake.Applied);
        Assert.Equal("story", fake.Source);
        Assert.Equal(Story, fake.Story);
        Assert.Contains("3. Use the fake spawner  [picked by the operator for story harness:DSH-M4]", RuleCatalogResolver.RenderPromptBlock(r));
        Assert.False(r.Policies.Single(p => p.Id == "p-fakes").Applied);
    }

    [Fact]
    public void ARuleLeftOutOfTheStory_StaysOut_EvenThoughItsPolicyApplies()
    {
        var r = Resolve(new() { ["r-vet"] = false });

        Assert.Equal(new[] { "r-long" }, r.Rules.Select(x => x.Id));
        var vet = r.Choices.Single(c => c.Id == "r-vet");
        Assert.False(vet.Applied);
        Assert.Equal("story-detached", vet.Source);
        Assert.Equal(new[] { "Harness gate" }, vet.Via);
        Assert.True(r.Policies.Single(p => p.Id == "p-gate").Applied);
    }

    [Fact]
    public void TheWorkstreamsOwnChoice_WinsOverTheStoryChoice()
    {
        var r = Resolve(new() { ["r-vet"] = false, ["r-fake"] = true }, new() { ["r-vet"] = true, ["r-fake"] = false });

        Assert.Equal("attached", r.Choices.Single(c => c.Id == "r-vet").Source);
        Assert.Equal("detached", r.Choices.Single(c => c.Id == "r-fake").Source);
        Assert.Equal(new[] { "r-long", "r-vet" }, r.Rules.Select(x => x.Id));
    }

    [Fact]
    public void ADisabledRule_ReachesNothing_EvenWhenPickedForTheStory()
    {
        var r = RuleCatalogResolver.Resolve(
            new RuleSubject("ws-6-6", "agent-plugin", "impl", "x", "spawn-m4"), "harness", Array.Empty<RuleTagSpec>(),
            new[] { Fakes }, new[] { FakeSpawner with { Enabled = false } },
            storyRuleChoices: new Dictionary<string, bool> { ["r-fake"] = true }, storyLabel: Story);

        Assert.Equal("disabled", r.Choices.Single().Source);
        Assert.Empty(r.Rules);
    }

    [Fact]
    public async Task Migration111_IsIdempotent_AndAllowsOneChoicePerRuleAndStory()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var control = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(conn).Options);
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);

        await Phase111Migration.ApplyAsync(control, db);
        await Phase111Migration.ApplyAsync(control, db);

        db.RuleStoryChoices.Add(new RuleStoryChoiceRow { ProductId = "harness", RuleId = "r", SpawnId = "spawn-m4", On = true });
        db.RuleStoryChoices.Add(new RuleStoryChoiceRow { ProductId = "harness", RuleId = "r", SpawnId = "spawn-m3", On = false });
        await db.SaveChangesAsync();
        Assert.True((await db.RuleStoryChoices.SingleAsync(c => c.SpawnId == "spawn-m4")).On);
        Assert.False((await db.RuleStoryChoices.SingleAsync(c => c.SpawnId == "spawn-m3")).On);

        db.RuleStoryChoices.Add(new RuleStoryChoiceRow { ProductId = "harness", RuleId = "r", SpawnId = "spawn-m4", On = false });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task ResolveAsync_AppliesTheStoryChoice_OnlyToThatStorysWorkstreams()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();

        db.Repos.Add(new RepoRow { Id = "agent-plugin", ProductId = "harness" });
        db.StorySpawns.Add(new StorySpawnRow { Id = "spawn-m4", StoryId = "harness:DSH-M4", StoryTitle = "dsh M4", RepoId = "agent-plugin" });
        db.StorySpawns.Add(new StorySpawnRow { Id = "spawn-m3", StoryId = "harness:DSH-M3", StoryTitle = "dsh M3", RepoId = "agent-plugin" });
        db.Workstreams.Add(new WorkstreamRow { Id = "ws-m4", RepoId = "agent-plugin", Name = "Telemetry", Category = "impl", StorySpawnId = "spawn-m4" });
        db.Workstreams.Add(new WorkstreamRow { Id = "ws-m3", RepoId = "agent-plugin", Name = "Other", Category = "impl", StorySpawnId = "spawn-m3" });
        var rule = new CatalogRuleRow { ProductId = "harness", Title = "Use the fake spawner", Text = "Prefer the fake spawner." };
        db.CatalogRules.Add(rule);
        db.RulePolicies.Add(new RulePolicyRow { ProductId = "harness", Name = "Test doubles", RuleIdsJson = $"[\"{rule.Id}\"]" });
        db.RuleStoryChoices.Add(new RuleStoryChoiceRow { ProductId = "harness", RuleId = rule.Id, SpawnId = "spawn-m4", On = true });
        await db.SaveChangesAsync();

        var m4 = await RuleCatalogResolver.ResolveAsync(db, "ws-m4", default);
        var picked = Assert.Single(m4!.Rules);
        Assert.Equal("story harness:DSH-M4", picked.Story);

        var m3 = await RuleCatalogResolver.ResolveAsync(db, "ws-m3", default);
        Assert.Empty(m3!.Rules);
    }
}