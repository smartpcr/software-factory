// -----------------------------------------------------------------------
// <copyright file="MachineLaneSlotTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// <see cref="MachineLaneSlot"/>: a stage running its declared lanes holds the
/// machine, and other stages' gates wait behind it (harness:DSH-M5 stage 1.4,
/// 2026-12-09/10: its Windows lane failed on load from 5 to 10 other stages'
/// gates, four times).
/// </summary>
public sealed class MachineLaneSlotTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_Stage_Whose_Declared_Lanes_Run_Holds_The_Slot_And_Others_See_It()
    {
        var slot = new MachineLaneSlot();
        var ws = NewWorkspace("""{"reason":"lanes on 08a65b8f","maxMinutes":180,"holdsMachine":true,"jobs":[{"name":"runner","pid":4242}]}""");
        try
        {
            var running = new HashSet<string> { "runner" };
            bool IsDone(BackgroundJob j) => !running.Contains(j.Name);

            Assert.True(slot.ClaimFromWorkspace("ws-1.4", ws, IsDone, DateTimeOffset.UtcNow));

            var others = slot.OtherHolders("ws-other", IsDone, DateTimeOffset.UtcNow);
            var holder = Assert.Single(others);
            Assert.Equal("ws-1.4", holder.WorkItemId);
            Assert.Equal("lanes on 08a65b8f", holder.Reason);
            Assert.Equal(new[] { "runner" }, holder.Running);

            // The holder does not wait for itself.
            Assert.Empty(slot.OtherHolders("ws-1.4", IsDone, DateTimeOffset.UtcNow));

            // Once its job ends the slot is free again.
            running.Clear();
            Assert.Empty(slot.OtherHolders("ws-other", IsDone, DateTimeOffset.UtcNow));
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("""{"holdsMachine":true,"jobs":[{"name":"runner","pid":4242}]}""")]
    public void A_Stage_Without_Running_Declared_Lanes_Does_Not_Hold_And_Drops_An_Earlier_Hold(string? declaration)
    {
        var slot = new MachineLaneSlot();
        var ws = NewWorkspace(declaration);
        try
        {
            var earlier = BackgroundWait.Parse("""{"holdsMachine":true,"jobs":[{"name":"old","pid":1}]}""", ws, DateTimeOffset.UtcNow, out _)!;
            slot.Claim("ws-1.4", earlier);

            // The declared job (if any) has ended.
            Assert.False(slot.ClaimFromWorkspace("ws-1.4", ws, _ => true, DateTimeOffset.UtcNow));
            Assert.Empty(slot.OtherHolders("ws-other", j => j.Name != "old", DateTimeOffset.UtcNow));
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }
    }

    [Fact]
    public void A_Declaration_Past_Its_Limit_Does_Not_Hold_The_Slot()
    {
        var slot = new MachineLaneSlot();
        var wait = BackgroundWait.Parse("""{"maxMinutes":30,"holdsMachine":true,"jobs":[{"name":"runner","pid":4242}]}""", "C:\\ws", T0, out _)!;
        slot.Claim("ws-1.4", wait);

        Assert.Single(slot.OtherHolders("ws-other", _ => false, T0.AddMinutes(29)));
        Assert.Empty(slot.OtherHolders("ws-other", _ => false, T0.AddMinutes(30)));

        // Released, not merely hidden: it stays gone.
        Assert.Empty(slot.OtherHolders("ws-other", _ => false, T0));
    }

    [Fact]
    public async Task A_Gate_Does_Not_Wait_When_No_Other_Stage_Holds_The_Slot()
    {
        var slot = new MachineLaneSlot();
        var told = 0;
        var outcome = await slot.WaitForOthersAsync(
            "ws-other", _ => false, () => T0, (_, _) => throw new InvalidOperationException("no delay expected"),
            TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(45),
            _ => { told++; return Task.CompletedTask; }, CancellationToken.None);

        Assert.False(outcome.Waited);
        Assert.Equal(0, told);
    }

    [Fact]
    public async Task A_Gate_Waits_Until_The_Holders_Lanes_End()
    {
        var slot = new MachineLaneSlot();
        slot.Claim("ws-1.4", Wait("runner"));
        var clock = T0;
        var polls = 0;
        IReadOnlyList<LaneHolder>? told = null;

        var outcome = await slot.WaitForOthersAsync(
            "ws-other",
            _ => polls >= 3,
            () => clock,
            (d, _) => { clock += d; polls++; return Task.CompletedTask; },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(45),
            h => { told = h; return Task.CompletedTask; },
            CancellationToken.None);

        Assert.True(outcome.Waited);
        Assert.False(outcome.TimedOut);
        Assert.Empty(outcome.StillHolding);
        Assert.Equal(TimeSpan.FromSeconds(90), outcome.Duration);
        Assert.Equal("ws-1.4", Assert.Single(told!).WorkItemId);
    }

    [Fact]
    public async Task A_Gate_Stops_Waiting_At_Its_Limit_So_A_Long_Run_Cannot_Starve_Other_Stages()
    {
        var slot = new MachineLaneSlot();
        slot.Claim("ws-1.4", Wait("runner"));
        var clock = T0;
        var delays = new List<TimeSpan>();

        var outcome = await slot.WaitForOthersAsync(
            "ws-other",
            _ => false,
            () => clock,
            (d, _) => { clock += d; delays.Add(d); return Task.CompletedTask; },
            TimeSpan.FromMinutes(20),
            TimeSpan.FromMinutes(45),
            _ => Task.CompletedTask,
            CancellationToken.None);

        Assert.True(outcome.Waited);
        Assert.True(outcome.TimedOut);
        Assert.Equal(TimeSpan.FromMinutes(45), outcome.Duration);
        Assert.Equal(new[] { 20.0, 20.0, 5.0 }, delays.Select(d => d.TotalMinutes));
        Assert.Equal("ws-1.4", Assert.Single(outcome.StillHolding).WorkItemId);
    }

    [Fact]
    public async Task A_Paused_Stage_Stops_Waiting()
    {
        var slot = new MachineLaneSlot();
        slot.Claim("ws-1.4", Wait("runner"));
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slot.WaitForOthersAsync(
            "ws-other",
            _ => false,
            () => T0,
            (_, token) => { cts.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(45),
            _ => Task.CompletedTask,
            cts.Token));
    }

    [Fact]
    public void A_Declaration_Written_During_A_Turn_Holds_The_Slot_Before_Forge_Holds_The_Stage()
    {
        // 2026-12-10: the stage 1.4 runner started at 12:51 PM, mid-turn; Forge's
        // hold (and so the claim) came only at 12:53 when the turn ended.
        var declarations = new Dictionary<string, BackgroundWait?> { ["C:\\ws-1.4"] = null };
        var slot = new MachineLaneSlot(readDeclaration: ws => declarations[ws]);
        slot.Track("ws-1.4", "C:\\ws-1.4");

        Assert.Empty(slot.OtherHolders("ws-other", _ => false, T0));

        declarations["C:\\ws-1.4"] = Wait("windows lane");
        var holder = Assert.Single(slot.OtherHolders("ws-other", _ => false, T0));
        Assert.Equal("ws-1.4", holder.WorkItemId);
        Assert.Equal(new[] { "windows lane" }, holder.Running);

        // The stage does not wait for its own declaration, and an ended job holds nothing.
        Assert.Empty(slot.OtherHolders("ws-1.4", _ => false, T0));
        Assert.Empty(slot.OtherHolders("ws-other", _ => true, T0));
    }

    [Fact]
    public void Running_Gate_Chains_Are_Published_Until_They_End()
    {
        var dir = Directory.CreateTempSubdirectory("laneslot-status-").FullName;
        var path = Path.Combine(dir, "Forge", "running-gates.json");
        try
        {
            // Silent until the host turns publishing on, so a test process never
            // overwrites the running host's file.
            var slot = new MachineLaneSlot();
            slot.EnterGates("ws-early", "iter-1", T0).Dispose();
            Assert.False(File.Exists(path));
            slot.PublishTo(path);
            Assert.Empty(GatesIn(path));

            var opa = slot.EnterGates("ws-opa-h4", "post-pass", T0);
            var other = slot.EnterGates("ws-1.3", "iter-4", T0.AddMinutes(1));
            Assert.Equal(new[] { "ws-opa-h4", "ws-1.3" }, slot.RunningGateChains().Select(g => g.WorkItemId));
            Assert.Equal(new[] { "ws-opa-h4:post-pass", "ws-1.3:iter-4" }, GatesIn(path));

            opa.Dispose();
            opa.Dispose(); // twice is harmless
            Assert.Equal(new[] { "ws-1.3:iter-4" }, GatesIn(path));

            // A newer chain of the same stage outlives the older chain's handle.
            var again = slot.EnterGates("ws-1.3", "iter-5", T0.AddMinutes(2));
            other.Dispose();
            Assert.Equal(new[] { "ws-1.3:iter-5" }, GatesIn(path));
            again.Dispose();
            Assert.Empty(GatesIn(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_Declaration_That_Does_Not_Hold_The_Machine_Holds_Nothing()
    {
        // 2026-12-10: a remote lab proof chain (hci stage 7.4) held stage 1.4's gates for 45 minutes.
        var lab = BackgroundWait.Parse(
            """{"reason":"D-30 proof chain","maxMinutes":180,"jobs":[{"name":"stage74 d4-chain","pid":4242}]}""", "C:\\hci", T0, out _)!;
        Assert.False(lab.HoldsMachine);

        var slot = new MachineLaneSlot(readDeclaration: _ => lab);
        slot.Claim("ws-hci-7.4", lab);
        Assert.False(slot.ClaimFromWorkspace("ws-hci-7.4", "C:\\hci", _ => false, T0));
        slot.Track("ws-hci-7.4", "C:\\hci");

        Assert.Empty(slot.OtherHolders("ws-1.4", _ => false, T0));
    }

    [Fact]
    public void Lane_Holders_Are_Published_Oldest_Declaration_First_Until_Their_Jobs_End()
    {
        // 2026-12-11: after a restart the opa-net stage 5.7 runner and the harness
        // stage 1.4 runner started their Windows lanes 23 seconds apart, side by side.
        var dir = Directory.CreateTempSubdirectory("laneslot-lanes-").FullName;
        var path = Path.Combine(dir, "running-gates.json");
        var declarations = new Dictionary<string, BackgroundWait?>
        {
            ["C:\\opa"] = BackgroundWait.Parse("""{"reason":"stage 5.7 evidence","holdsMachine":true,"jobs":[{"name":"runner","pid":1}]}""", "C:\\opa", T0, out _),
            ["C:\\dsh"] = BackgroundWait.Parse("""{"reason":"stage 1.4 lanes","holdsMachine":true,"jobs":[{"name":"runner","pid":2}]}""", "C:\\dsh", T0.AddSeconds(23), out _),
            ["C:\\lab"] = BackgroundWait.Parse("""{"reason":"remote lab","jobs":[{"name":"chain","pid":3}]}""", "C:\\lab", T0, out _),
        };
        try
        {
            var slot = new MachineLaneSlot(readDeclaration: ws => declarations[ws]);
            slot.PublishTo(path);
            slot.Track("ws-1.4", "C:\\dsh");
            slot.Track("ws-5.7", "C:\\opa");
            slot.Track("ws-7.4", "C:\\lab");
            var ended = new HashSet<int>();
            bool IsDone(BackgroundJob j) => ended.Contains(j.Pid ?? 0);

            var lanes = slot.Refresh(IsDone, T0.AddMinutes(1));
            Assert.Equal(new[] { "ws-5.7", "ws-1.4" }, lanes.Select(h => h.WorkItemId));
            Assert.Equal(new[] { "ws-5.7|C:\\opa|" + T0.ToString("O"), "ws-1.4|C:\\dsh|" + T0.AddSeconds(23).ToString("O") }, LanesIn(path));

            ended.Add(1);
            Assert.Equal(new[] { "ws-1.4" }, slot.Refresh(IsDone, T0.AddMinutes(2)).Select(h => h.WorkItemId));
            Assert.Equal(new[] { "ws-1.4|C:\\dsh|" + T0.AddSeconds(23).ToString("O") }, LanesIn(path));
            Assert.Empty(GatesIn(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static List<string> LanesIn(string path)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("lanes").EnumerateArray()
            .Select(g => g.GetProperty("workItemId").GetString() + "|" + g.GetProperty("workspace").GetString() + "|" + g.GetProperty("since").GetDateTimeOffset().ToString("O"))
            .ToList();
    }

    private static List<string> GatesIn(string path)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("gates").EnumerateArray()
            .Select(g => g.GetProperty("workItemId").GetString() + ":" + g.GetProperty("stage").GetString())
            .ToList();
    }

    private static BackgroundWait Wait(string job) =>
        BackgroundWait.Parse($$"""{"reason":"lanes","maxMinutes":180,"holdsMachine":true,"jobs":[{"name":"{{job}}","pid":4242}]}""", "C:\\ws", T0, out _)!;

    private static string NewWorkspace(string? declaration)
    {
        var ws = Path.Combine(Path.GetTempPath(), "laneslot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(ws, ".forge"));
        if (declaration is not null) File.WriteAllText(Path.Combine(ws, BackgroundWait.RelativePath), declaration);
        return ws;
    }
}