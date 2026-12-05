// -----------------------------------------------------------------------
// <copyright file="ControlDbQueueSafetyTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using Forge.Api.Persistence;
using Forge.Api.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

/// <summary>
/// Covers two fixes from harness:DSH-M4 stage 8.8 (2026-12-05): the boot
/// self-heal no longer cancels live queue rows of a product that uses the
/// control DB, and a queue-worker PR takes its stalled story workstream to
/// review.
/// </summary>
public sealed class ControlDbQueueSafetyTests : IDisposable
{
    private readonly string folder;
    private readonly ForgeDbPaths paths;

    public ControlDbQueueSafetyTests()
    {
        this.folder = Path.Combine(Path.GetTempPath(), "forge-cdqs-" + Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Forge:Db:Folder"] = this.folder })
            .Build();
        this.paths = new ForgeDbPaths(config);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Split_product_without_its_own_db_shares_the_control_db()
    {
        File.WriteAllText(this.paths.ProductDbPath("raft"), string.Empty);

        var sharing = ControlDbProductSharing.ProductsUsingControlDb(this.paths, new[] { "raft", "harness" }, splitApplied: true);

        Assert.Equal(new[] { "harness" }, sharing);
    }

    [Fact]
    public void Every_product_has_its_own_db_so_nothing_shares()
    {
        File.WriteAllText(this.paths.ProductDbPath("raft"), string.Empty);
        File.WriteAllText(this.paths.ProductDbPath("harness"), string.Empty);

        var sharing = ControlDbProductSharing.ProductsUsingControlDb(this.paths, new[] { "raft", "harness" }, splitApplied: true);

        Assert.Empty(sharing);
    }

    [Fact]
    public void Before_the_split_every_product_shares_even_with_a_file()
    {
        File.WriteAllText(this.paths.ProductDbPath("raft"), string.Empty);

        var sharing = ControlDbProductSharing.ProductsUsingControlDb(this.paths, new[] { "raft", "harness" }, splitApplied: false);

        Assert.Equal(new[] { "harness", "raft" }, sharing);
    }

    [Fact]
    public void Blank_slugs_are_ignored_and_case_is_folded()
    {
        var sharing = ControlDbProductSharing.ProductsUsingControlDb(this.paths, new[] { "Harness", "harness", " ", null }, splitApplied: true);

        Assert.Equal(new[] { "harness" }, sharing);
    }

    [Theory]
    [InlineData("stalled")]
    [InlineData("active")]
    public void Queue_pr_moves_an_open_story_workstream_to_review(string status)
    {
        var now = DateTimeOffset.Parse("2026-12-05T11:30:46Z");
        var ws = new WorkstreamRow
        {
            Id = "ws-8-8",
            StorySpawnId = "spawn-harness-DSH-M4",
            Status = status,
            StallReason = "No progress: agent produced zero file changes in 3 consecutive iterations",
            PrsJson = "[]",
        };

        CrewQueueWorker.RecordShippedPr(ws, "PR smartpcr/agent-plugin#534", now);

        Assert.Equal("review", ws.Status);
        Assert.Null(ws.StallReason);
        Assert.Equal(now.ToUnixTimeSeconds(), ws.LastActive);
        Assert.Equal("[\"PR smartpcr/agent-plugin#534\"]", ws.PrsJson);
    }

    [Theory]
    [InlineData("review")]
    [InlineData("merging")]
    [InlineData("complete")]
    [InlineData("cancelled")]
    public void Queue_pr_keeps_other_statuses(string status)
    {
        var ws = new WorkstreamRow { Id = "ws-x", StorySpawnId = "spawn-x", Status = status, StallReason = "kept", PrsJson = "[]" };

        CrewQueueWorker.RecordShippedPr(ws, "PR o/r#1", DateTimeOffset.UtcNow);

        Assert.Equal(status, ws.Status);
        Assert.Equal("kept", ws.StallReason);
        Assert.Equal("[\"PR o/r#1\"]", ws.PrsJson);
    }

    [Fact]
    public void Queue_pr_keeps_the_status_of_a_workstream_outside_a_story()
    {
        var ws = new WorkstreamRow { Id = "ws-x", StorySpawnId = null, Status = "stalled", StallReason = "kept", PrsJson = "[]" };

        CrewQueueWorker.RecordShippedPr(ws, "PR o/r#1", DateTimeOffset.UtcNow);

        Assert.Equal("stalled", ws.Status);
        Assert.Equal("kept", ws.StallReason);
    }

    [Fact]
    public void Queue_pr_is_listed_once_and_repairs_malformed_json()
    {
        var listed = new WorkstreamRow { Id = "ws-a", Status = "review", PrsJson = "[\"PR o/r#1\"]" };
        var malformed = new WorkstreamRow { Id = "ws-b", Status = "review", PrsJson = "not json" };

        CrewQueueWorker.RecordShippedPr(listed, "PR o/r#1", DateTimeOffset.UtcNow);
        CrewQueueWorker.RecordShippedPr(malformed, "PR o/r#2", DateTimeOffset.UtcNow);

        Assert.Equal("[\"PR o/r#1\"]", listed.PrsJson);
        Assert.Equal("[\"PR o/r#2\"]", malformed.PrsJson);
    }
}