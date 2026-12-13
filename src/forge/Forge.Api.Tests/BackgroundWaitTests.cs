// -----------------------------------------------------------------------
// <copyright file="BackgroundWaitTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// <see cref="BackgroundWait"/> lets an impl generator that is waiting on
/// background work it started (harness:DSH-M2 stage 5.9, 2026-11-26: two
/// harness-gate lanes) declare it, so Forge holds the next iteration instead of
/// counting quick status-check turns toward the zero-change stall.
/// </summary>
public sealed class BackgroundWaitTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 12, 35, 0, TimeSpan.Zero);
    private static readonly string Workspace = Path.Combine(Path.GetTempPath(), "bgwait-ws");

    [Fact]
    public void Parse_ReadsJobsAndDeadline()
    {
        var wait = BackgroundWait.Parse(
            """
            {"reason":"lanes at eff3750","maxMinutes":45,"jobs":[
              {"name":"win","pid":32036},
              {"name":"wsl","log":"lanes/wsl.log","doneWhen":"^exit: \\d+"}]}
            """,
            Workspace, T0, out var error);

        Assert.Null(error);
        Assert.NotNull(wait);
        Assert.Equal("lanes at eff3750", wait!.Reason);
        Assert.Equal(T0.AddMinutes(45), wait.Deadline);
        Assert.Equal(2, wait.Jobs.Count);
        Assert.Equal(32036, wait.Jobs[0].Pid);
        Assert.Equal(Path.GetFullPath(Path.Combine(Workspace, "lanes/wsl.log")), wait.Jobs[1].Log);
        Assert.Matches(wait.Jobs[1].DoneWhen!, "rehearse\nexit: 1\n");
    }

    [Theory]
    [InlineData("""{"holdsMachine":true,"jobs":[{"pid":1}]}""", true)]
    [InlineData("""{"holdsMachine":false,"jobs":[{"pid":1}]}""", false)]
    [InlineData("""{"holdsMachine":"yes","jobs":[{"pid":1}]}""", false)]
    [InlineData("""{"jobs":[{"pid":1}]}""", false)]
    public void Parse_HoldsTheMachineOnlyWhenItSaysSo(string json, bool expected)
    {
        Assert.Equal(expected, BackgroundWait.Parse(json, Workspace, T0, out _)!.HoldsMachine);
    }

    [Fact]
    public void Parse_DefaultsAndCapsTheLimit()
    {
        var byDefault = BackgroundWait.Parse("""{"jobs":[{"pid":1}]}""", Workspace, T0, out _);
        Assert.Equal(T0 + BackgroundWait.DefaultLimit, byDefault!.Deadline);
        Assert.Equal("job 1", byDefault.Jobs[0].Name);

        var capped = BackgroundWait.Parse("""{"maxMinutes":10000,"jobs":[{"pid":1}]}""", Workspace, T0, out _);
        Assert.Equal(T0 + BackgroundWait.MaxLimit, capped!.Deadline);
    }

    [Theory]
    [InlineData("not json", "not JSON")]
    [InlineData("[1]", "JSON object")]
    [InlineData("""{"jobs":[]}""", "non-empty")]
    [InlineData("""{"reason":"x"}""", "non-empty")]
    [InlineData("""{"maxMinutes":0,"jobs":[{"pid":1}]}""", "maxMinutes")]
    [InlineData("""{"jobs":[{"name":"a"}]}""", "give a pid")]
    [InlineData("""{"jobs":[{"name":"a","pid":-4}]}""", "positive integer")]
    [InlineData("""{"jobs":[{"name":"a","log":"x.log"}]}""", "together")]
    [InlineData("""{"jobs":[{"name":"a","doneWhen":"^exit"}]}""", "together")]
    [InlineData("""{"jobs":[{"name":"a","log":"x.log","doneWhen":"(unclosed"}]}""", "not a valid pattern")]
    [InlineData("""{"jobs":["lane"]}""", "must be an object")]
    [InlineData("""{"jobs":[{"name":"a","pid":1,"stepWhen":"^gate"}]}""", "stepWhen needs a log")]
    [InlineData("""{"jobs":[{"name":"a","pid":1,"log":"x.log","stepWhen":"(unclosed"}]}""", "stepWhen is not a valid pattern")]
    public void Parse_RefusesWhatCannotBeWaitedOn(string json, string expected)
    {
        var wait = BackgroundWait.Parse(json, Workspace, T0, out var error);

        Assert.Null(wait);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void IsDone_OnProcessExitOrDoneLine()
    {
        var byPid = new BackgroundJob("win", 7, null, null);
        Assert.False(BackgroundWait.IsDone(byPid, _ => true, _ => null));
        Assert.True(BackgroundWait.IsDone(byPid, _ => false, _ => null));

        var byLog = BackgroundWait.Parse(
            """{"jobs":[{"name":"wsl","log":"C:\\l.log","doneWhen":"^exit: \\d+"}]}""", Workspace, T0, out _)!.Jobs[0];
        Assert.False(BackgroundWait.IsDone(byLog, _ => true, _ => null));
        Assert.False(BackgroundWait.IsDone(byLog, _ => true, _ => "harness-gate: PASS gofmt\n"));
        Assert.True(BackgroundWait.IsDone(byLog, _ => true, _ => "PASS gofmt\nexit: 0\n"));
    }

    [Fact]
    public void Parse_TakesALogAloneBesideAPidForProgress()
    {
        var job = BackgroundWait.Parse(
            """{"jobs":[{"name":"win","pid":7,"log":"C:\\w.log","stepWhen":"^harness-gate: gate \\d+/\\d+"}]}""",
            Workspace, T0, out var error)!.Jobs[0];

        Assert.Null(error);
        Assert.Equal(7, job.Pid);
        Assert.Equal("C:\\w.log", job.Log);
        Assert.Null(job.DoneWhen);
        Assert.NotNull(job.StepWhen);

        // The log reports progress only: the job still ends with its pid, never on a log line.
        Assert.False(BackgroundWait.IsDone(job, _ => true, _ => "exit: 0\n"));
        Assert.True(BackgroundWait.IsDone(job, _ => false, _ => null));
    }

    [Fact]
    public void ProgressOf_NamesTheStepAndTheLastLine()
    {
        var job = BackgroundWait.Parse(
            """{"jobs":[{"name":"win","pid":7,"log":"C:\\w.log","stepWhen":"^harness-gate: gate \\d+/\\d+"}]}""",
            Workspace, T0, out _)!.Jobs[0];
        var log = "harness-gate: gate 4/14 modules -- go mod tidy\r\nharness-gate: PASS modules (1m17s)\r\n"
            + "harness-gate: gate 5/14 test -- go test -race ./...\r\n\u001b[32mok  \u001b[0m\tpkg/a\t1.2s\r\n\r\n";

        var progress = BackgroundWait.ProgressOf(job, _ => log);

        Assert.Equal(new JobProgress("harness-gate: gate 5/14 test -- go test -race ./...", "ok  \tpkg/a\t1.2s"), progress);
        Assert.Null(BackgroundWait.ProgressOf(job, _ => null));
        Assert.Null(BackgroundWait.ProgressOf(job, _ => "\r\n  \n"));
        Assert.Null(BackgroundWait.ProgressOf(new BackgroundJob("p", 7, null, null), _ => log));

        var noStep = BackgroundWait.ProgressOf(job, _ => "building\n" + new string('x', 500));
        Assert.Null(noStep!.Step);
        Assert.Equal(200, noStep.LastLine.Length);
        Assert.EndsWith("…", noStep.LastLine);
    }

    /// <summary>
    /// hci:HUB-E2E stage 8.4, 2026-12-12: a Pester run declared by log alone died with
    /// the agent's turn at 5:46 AM and held its stage and the machine lane until the
    /// 90-minute limit. Its log going quiet now ends it.
    /// </summary>
    [Fact]
    public void IsDone_AJobWithoutAPidEndsWhenItsLogGoesQuiet()
    {
        var declaredAt = T0;
        var job = BackgroundWait.Parse(
            """{"holdsMachine":true,"jobs":[{"name":"Stage65/66 patch Pester","log":"C:\\p.log","doneWhen":"^RESULT "}]}""",
            Workspace, declaredAt, out _)!.Jobs[0];
        var lastWrite = T0.AddMinutes(10);
        bool At(DateTimeOffset now) => BackgroundWait.IsDone(job, _ => true, _ => "[+] a test\n", _ => lastWrite, now);

        Assert.Equal(declaredAt, job.DeclaredAt);
        Assert.False(At(lastWrite + BackgroundWait.QuietLogLimit - TimeSpan.FromSeconds(1)));
        Assert.True(At(lastWrite + BackgroundWait.QuietLogLimit));

        // Without the clock and the write time, the old rule: only the done line ends it.
        Assert.False(BackgroundWait.IsDone(job, _ => true, _ => "[+] a test\n"));
    }

    [Fact]
    public void LogWentQuiet_CountsFromTheDeclarationWhenTheLogIsOlderOrMissing()
    {
        var job = BackgroundWait.Parse(
            """{"jobs":[{"name":"lane","log":"C:\\l.log","doneWhen":"^exit"}]}""", Workspace, T0, out _)!.Jobs[0];
        var quietAt = T0 + BackgroundWait.QuietLogLimit;

        // A log left from an earlier run, or one the job has not created yet.
        Assert.False(BackgroundWait.LogWentQuiet(job, _ => T0.AddHours(-2), quietAt.AddSeconds(-1)));
        Assert.True(BackgroundWait.LogWentQuiet(job, _ => T0.AddHours(-2), quietAt));
        Assert.False(BackgroundWait.LogWentQuiet(job, _ => null, quietAt.AddSeconds(-1)));
        Assert.True(BackgroundWait.LogWentQuiet(job, _ => null, quietAt));
    }

    [Fact]
    public void LogWentQuiet_NeverForAJobWithAPid()
    {
        // The opa-net full E2E runner: a pid, and a log that can sit unchanged through a long nested build.
        var job = BackgroundWait.Parse(
            """{"jobs":[{"name":"e2e-full","pid":55652,"log":"C:\\e.log","doneWhen":"^exit: \\d+"}]}""", Workspace, T0, out _)!.Jobs[0];
        var muchLater = T0.AddHours(2);

        Assert.False(BackgroundWait.LogWentQuiet(job, _ => T0, muchLater));
        Assert.False(BackgroundWait.IsDone(job, _ => true, _ => "runner: attempt 1\n", _ => T0, muchLater));
    }

    [Fact]
    public void EndedQuietly_NamesOnlyTheQuietJobsWithoutTheirDoneLine()
    {
        var wait = BackgroundWait.Parse(
            """
            {"jobs":[
              {"name":"build","pid":60716,"log":"C:\\b.log","doneWhen":"^done"},
              {"name":"pester","log":"C:\\p.log","doneWhen":"^RESULT "},
              {"name":"finished","log":"C:\\f.log","doneWhen":"^RESULT "},
              {"name":"still writing","log":"C:\\w.log","doneWhen":"^RESULT "}]}
            """,
            Workspace, T0, out _)!;
        var now = T0.AddHours(1);
        string? Tail(string log) => log == "C:\\f.log" ? "RESULT passed=38\n" : "[+] a test\n";
        DateTimeOffset? Written(string log) => log == "C:\\w.log" ? now.AddMinutes(-1) : T0.AddMinutes(10);

        Assert.Equal(new[] { "pester" }, BackgroundWait.EndedQuietly(wait, Tail, Written, now));
        Assert.Contains("`pester`", CrewStoryArtifactStrategy.BuildQuietJobsNote(new[] { "pester" }));
        Assert.Contains("Start-Process -PassThru", CrewStoryArtifactStrategy.BuildQuietJobsNote(new[] { "pester" }));
        Assert.Null(CrewStoryArtifactStrategy.BuildQuietJobsNote(Array.Empty<string>()));
    }

    [Fact]
    public void LogWrittenAt_ReadsALogAnotherProcessHoldsOpen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bgwait-{Guid.NewGuid():N}.log");
        try
        {
            using (var writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
            {
                writer.WriteByte(1);
                writer.Flush();
                Assert.NotNull(BackgroundWait.LogWrittenAt(path));
            }

            Assert.Null(BackgroundWait.LogWrittenAt(path + ".missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheBriefTellsTheAgentToDetachAndAboutTheQuietLimit()
    {
        var words = string.Join(' ', CrewStoryArtifactStrategy.BackgroundWaitSection.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Start-Process -PassThru", words);
        Assert.Contains("shell you start with mode \"async\" ends when your turn ends", words);
        Assert.Contains($"has not changed for {(int)BackgroundWait.QuietLogLimit.TotalMinutes} minutes", words);
    }

    [Fact]
    public async Task HoldAsync_AReportedPollCountsAsTheHeartbeat()
    {
        var wait = TwoJobs(limitMinutes: 90);
        var clock = new FakeClock(T0);
        var beats = 0;
        var polls = 0;

        // Progress is reported at every poll through minute 10, then nothing moves.
        var outcome = await wait.HoldAsync(
            _ => clock.Now() >= T0.AddMinutes(21),
            clock.Now,
            (d, _) => { clock.Advance(d); return Task.CompletedTask; },
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(5),
            _ => { beats++; return Task.CompletedTask; },
            CancellationToken.None,
            onPoll: pending =>
            {
                polls++;
                Assert.Equal(2, pending.Count);
                return Task.FromResult(clock.Now() <= T0.AddMinutes(10));
            });

        Assert.False(outcome.TimedOut);
        Assert.Equal(21, polls);                      // minutes 0..20
        Assert.Equal(2, beats);                       // at 15 and 20 minutes: none while progress was reported
    }

    [Fact]
    public void Read_FromTheWorktree()
    {
        var ws = Directory.CreateTempSubdirectory("bgwait-").FullName;
        try
        {
            Assert.Null(BackgroundWait.Read(ws, out var none));
            Assert.Null(none);

            Directory.CreateDirectory(Path.Combine(ws, ".forge"));
            File.WriteAllText(Path.Combine(ws, ".forge", "waiting.json"), "{");
            Assert.Null(BackgroundWait.Read(ws, out var bad));
            Assert.Contains("not JSON", bad);

            File.WriteAllText(Path.Combine(ws, ".forge", "waiting.json"), """{"jobs":[{"pid":1}]}""");
            var wait = BackgroundWait.Read(ws, out var ok);
            Assert.Null(ok);
            Assert.Single(wait!.Jobs);
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }
    }

    [Fact]
    public void ReadLogTail_WhileTheWriterHoldsIt()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("bgwait-").FullName, "lane.log");
        using (var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            writer.Write("exit: 0\n"u8);
            writer.Flush();
            Assert.Equal("exit: 0\n", BackgroundWait.ReadLogTail(path));
        }

        Assert.Null(BackgroundWait.ReadLogTail(path + ".missing"));
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public async Task HoldAsync_EndsWhenEveryJobIsDone()
    {
        var wait = TwoJobs(limitMinutes: 90);
        var clock = new FakeClock(T0);
        var done = new HashSet<string>();
        var beats = new List<IReadOnlyList<string>>();

        // The Windows lane ends at 12 minutes, the WSL lane at 31.
        var outcome = await wait.HoldAsync(
            j => done.Contains(j.Name),
            clock.Now,
            (d, _) =>
            {
                clock.Advance(d);
                if (clock.Now() >= T0.AddMinutes(12)) done.Add("win");
                if (clock.Now() >= T0.AddMinutes(31)) done.Add("wsl");
                return Task.CompletedTask;
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            p => { beats.Add(p); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.False(outcome.TimedOut);
        Assert.Empty(outcome.Pending);
        Assert.Equal(TimeSpan.FromMinutes(31), outcome.Waited);
        Assert.Equal(6, beats.Count);                 // at 5, 10, 15, 20, 25, 30 minutes
        Assert.Equal(new[] { "win", "wsl" }, beats[0]);
        Assert.Equal(new[] { "wsl" }, beats[^1]);
    }

    [Fact]
    public async Task HoldAsync_GivesUpAtTheDeadline()
    {
        var wait = TwoJobs(limitMinutes: 20);
        var clock = new FakeClock(T0);

        var outcome = await wait.HoldAsync(
            _ => false,
            clock.Now,
            (d, _) => { clock.Advance(d); return Task.CompletedTask; },
            TimeSpan.FromSeconds(45),
            TimeSpan.FromMinutes(5),
            _ => Task.CompletedTask,
            CancellationToken.None);

        Assert.True(outcome.TimedOut);
        Assert.Equal(new[] { "win", "wsl" }, outcome.Pending);
        Assert.Equal(TimeSpan.FromMinutes(20), outcome.Waited); // the last delay is cut to the deadline
    }

    [Fact]
    public async Task HoldAsync_StopsWhenCancelled()
    {
        var wait = TwoJobs(limitMinutes: 90);
        var clock = new FakeClock(T0);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.HoldAsync(
            _ => false,
            clock.Now,
            (d, _) => { clock.Advance(d); cts.Cancel(); return Task.CompletedTask; },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(5),
            _ => Task.CompletedTask,
            cts.Token));
    }

    [Fact]
    public void ProcessAlive_SeesThisProcessAndNotAnUnusedId()
    {
        Assert.True(BackgroundWait.ProcessAlive(Environment.ProcessId));
        Assert.False(BackgroundWait.ProcessAlive(int.MaxValue));
    }

    private static BackgroundWait TwoJobs(int limitMinutes) => BackgroundWait.Parse(
        "{\"maxMinutes\":" + limitMinutes + ",\"jobs\":[{\"name\":\"win\",\"pid\":11},{\"name\":\"wsl\",\"pid\":12}]}",
        Workspace, T0, out _)!;

    private sealed class FakeClock(DateTimeOffset start)
    {
        private DateTimeOffset now = start;

        public DateTimeOffset Now() => this.now;

        public void Advance(TimeSpan by) => this.now += by;
    }
}