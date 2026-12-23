// -----------------------------------------------------------------------
// <copyright file="BackgroundWait.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Background work an impl generator declared it is waiting on, read from
/// <c>.forge/waiting.json</c> in its worktree.
/// <para>
/// Observed 2026-11-26 on harness:DSH-M2 stage 5.9: the agent committed, started
/// two 25-35 minute harness-gate lanes detached, then ended each following turn
/// after one quick status check. Every such turn changed no file, so three of
/// them tripped the zero-change stall (NoProgressException) while the lanes were
/// still running, and each one cost a full generator and evaluator round just to
/// poll. The wait-only guard (<see cref="Forge.Api.Agents.WaitOnlyGuard"/>) does
/// not apply: it covers a turn that waits inside itself, not one that ends early.
/// </para>
/// <para>
/// With a declaration naming at least one job that is still running, Forge holds
/// the next iteration (no agent runs) until every job is done or the declared
/// limit passes, and the turn does not count toward the stall. A declaration
/// whose jobs are all done, one that does not parse, and a hold that reaches its
/// limit leave the zero-change rule as it was, so an agent cannot wait forever.
/// </para>
/// </summary>
public sealed class BackgroundWait
{
    /// <summary>The declaration's path relative to the worktree root.</summary>
    public const string RelativePath = ".forge/waiting.json";

    /// <summary>The limit when the declaration names none.</summary>
    public static readonly TimeSpan DefaultLimit = TimeSpan.FromMinutes(90);

    /// <summary>
    /// The longest limit a declaration may ask for.
    /// <para>
    /// Observed 2026-12-22 and 2026-12-23 on harness:DSH-M5: a Windows lane run
    /// took 3 h 10 min (stage 3.11, 3:47 PM to 6:57 PM) and over 3 h 5 min (stage
    /// 17.1, from 11:32 PM), under lane holds of 240 and 400 minutes. At the
    /// 3-hour cap this had before, the hold ended with the run still going, the
    /// next turns changed no file, and the stage was stopped for no progress
    /// (6:52 PM, five minutes before its run ended, and 2:36 AM, with its run in
    /// gate 6 of 14); each needed an operator Retry. Seven hours covers the
    /// lane's own 400-minute hold. A job with a pid still ends the hold when its
    /// process ends, and one without a pid when its log goes quiet
    /// (<see cref="QuietLogLimit"/>), so the cap only bounds a job that is alive.
    /// </para>
    /// </summary>
    public static readonly TimeSpan MaxLimit = TimeSpan.FromHours(7);

    /// <summary>
    /// How long the log of a job without a pid may stay unchanged before the job
    /// counts as ended. Forge cannot see such a job's process, so only its log
    /// tells it the job is alive.
    /// <para>
    /// Observed 2026-12-12 on hci:HUB-E2E stage 8.4: the agent ran a Pester suite
    /// in an async shell of its turn and declared it by log alone. Forge ended the
    /// turn at 5:46:16 AM, the shell died with it (the log's last write was
    /// 5:46:15), and the suite's done line never came. Forge held the stage, and
    /// the machine lane, until the declaration's 90-minute limit at 7:06 AM, while
    /// the opa-net stage 4.7-e2e full E2E run queued behind it from 6:22 AM.
    /// </para>
    /// </summary>
    public static readonly TimeSpan QuietLogLimit = TimeSpan.FromMinutes(20);

    /// <summary>The most of a job's log read when matching its done pattern.</summary>
    private const int MaxLogTailBytes = 1 << 20;

    /// <summary>The longest progress line reported; a longer one is cut.</summary>
    private const int MaxProgressLineLength = 200;

    private static readonly TimeSpan PatternTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex AnsiEscape = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.CultureInvariant);

    private BackgroundWait(string reason, IReadOnlyList<BackgroundJob> jobs, DateTimeOffset deadline, bool holdsMachine, string workspace, DateTimeOffset writtenAt)
    {
        this.Reason = reason;
        this.Jobs = jobs;
        this.Deadline = deadline;
        this.HoldsMachine = holdsMachine;
        this.Workspace = workspace;
        this.WrittenAt = writtenAt;
    }

    /// <summary>Gets the worktree the declaration was read from.</summary>
    public string Workspace { get; }

    /// <summary>
    /// Gets when the declaration was written. Machine-holding lanes queue in this
    /// order: a stage's lane runner waits for the stages that declared before it.
    /// </summary>
    public DateTimeOffset WrittenAt { get; }

    /// <summary>Gets what the agent said it is waiting for.</summary>
    public string Reason { get; }

    /// <summary>
    /// Gets a value indicating whether the jobs run this stage's own gates locally
    /// (a whole-repository harness-gate lane), so the stage's own gate chains wait
    /// for them. Other stages never wait for them. False unless the declaration
    /// says <c>"holdsMachine": true</c>: a remote lab run should not hold even its
    /// own stage's gates.
    /// </summary>
    public bool HoldsMachine { get; }

    /// <summary>Gets the declared jobs.</summary>
    public IReadOnlyList<BackgroundJob> Jobs { get; }

    /// <summary>Gets when the hold gives up: the declaration's write time plus its limit.</summary>
    public DateTimeOffset Deadline { get; }

    /// <summary>
    /// Reads the declaration in <paramref name="workspace"/>. Returns null with a
    /// null <paramref name="error"/> when there is none, and null with the reason
    /// when it does not parse or names no usable job.
    /// </summary>
    public static BackgroundWait? Read(string workspace, out string? error)
    {
        error = null;
        var path = Path.Combine(workspace, ".forge", "waiting.json");
        if (!File.Exists(path)) return null;
        try
        {
            var written = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            return Parse(File.ReadAllText(path), workspace, written, out error);
        }
        catch (IOException ex)
        {
            error = $"cannot read {RelativePath}: {ex.Message}";
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            error = $"cannot read {RelativePath}: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Parses a declaration written at <paramref name="writtenAt"/>. A relative log
    /// path is taken from <paramref name="workspace"/>.
    /// </summary>
    public static BackgroundWait? Parse(string json, string workspace, DateTimeOffset writtenAt, out string? error)
    {
        error = null;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            error = $"{RelativePath} is not JSON: {ex.Message}";
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = $"{RelativePath} must be a JSON object";
                return null;
            }

            var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
            var limit = DefaultLimit;
            if (root.TryGetProperty("maxMinutes", out var m))
            {
                if (m.ValueKind != JsonValueKind.Number || !m.TryGetDouble(out var minutes) || minutes <= 0)
                {
                    error = "maxMinutes must be a positive number";
                    return null;
                }

                limit = TimeSpan.FromMinutes(Math.Min(minutes, MaxLimit.TotalMinutes));
            }

            if (!root.TryGetProperty("jobs", out var jobsEl) || jobsEl.ValueKind != JsonValueKind.Array || jobsEl.GetArrayLength() == 0)
            {
                error = "jobs must be a non-empty array";
                return null;
            }

            var jobs = new List<BackgroundJob>();
            var index = 0;
            foreach (var j in jobsEl.EnumerateArray())
            {
                index++;
                var job = ParseJob(j, index, workspace, writtenAt, out error);
                if (job is null) return null;
                jobs.Add(job);
            }

            var holdsMachine = root.TryGetProperty("holdsMachine", out var hm) && hm.ValueKind == JsonValueKind.True;
            return new BackgroundWait(reason, jobs, writtenAt + limit, holdsMachine, workspace, writtenAt);
        }
    }

    /// <summary>
    /// True when <paramref name="job"/> has finished: its process is gone, its log
    /// has a line matching its done pattern, or, with <paramref name="logWrittenAt"/>
    /// and <paramref name="now"/>, it has no pid and its log went quiet
    /// (<see cref="LogWentQuiet"/>).
    /// </summary>
    public static bool IsDone(
        BackgroundJob job,
        Func<int, bool> processAlive,
        Func<string, string?> readLogTail,
        Func<string, DateTimeOffset?>? logWrittenAt = null,
        DateTimeOffset? now = null)
    {
        if (job.Pid is int pid && !processAlive(pid)) return true;
        if (logWrittenAt is not null && now is { } at && LogWentQuiet(job, logWrittenAt, at)) return true;
        if (job.Log is not null && job.DoneWhen is not null)
        {
            var text = readLogTail(job.Log);
            if (text is not null)
            {
                try
                {
                    if (job.DoneWhen.IsMatch(text)) return true;
                }
                catch (RegexMatchTimeoutException)
                {
                    // A pathological pattern never declares a job done; the
                    // deadline still ends the hold.
                }
            }
        }

        return false;
    }

    /// <summary>
    /// <see cref="IsDone(BackgroundJob, Func{int, bool}, Func{string, string?}, Func{string, DateTimeOffset?}?, DateTimeOffset?)"/>
    /// against this machine's processes and files, now.
    /// </summary>
    public static bool IsDoneNow(BackgroundJob job) => IsDone(job, ProcessAlive, ReadLogTail, LogWrittenAt, DateTimeOffset.UtcNow);

    /// <summary>
    /// True when <paramref name="job"/> has no pid and its log has not changed for
    /// <see cref="QuietLogLimit"/>, counted from its last write or from when it was
    /// declared, whichever is later. A log that does not exist yet counts from the
    /// declaration. A job with a pid never goes quiet: its process says whether it runs.
    /// </summary>
    public static bool LogWentQuiet(BackgroundJob job, Func<string, DateTimeOffset?> logWrittenAt, DateTimeOffset now)
    {
        if (job.Pid is not null || job.Log is null) return false;
        var written = logWrittenAt(job.Log);
        DateTimeOffset? since = job.DeclaredAt == default ? written : written is { } w && w > job.DeclaredAt ? w : job.DeclaredAt;
        return since is { } s && now - s >= QuietLogLimit;
    }

    /// <summary>
    /// When <paramref name="path"/> was last written, read through an open handle so a
    /// log another process still holds open reports its latest write; null when it
    /// does not exist or cannot be opened.
    /// </summary>
    public static DateTimeOffset? LogWrittenAt(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new DateTimeOffset(File.GetLastWriteTimeUtc(handle), TimeSpan.Zero);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The jobs of <paramref name="wait"/> that count as ended only because their log
    /// went quiet: no pid, no done line. Their process most likely died before
    /// finishing, so the agent is told to check them.
    /// </summary>
    public static IReadOnlyList<string> EndedQuietly(
        BackgroundWait wait, Func<string, string?> readLogTail, Func<string, DateTimeOffset?> logWrittenAt, DateTimeOffset now) =>
        wait.Jobs
            .Where(j => LogWentQuiet(j, logWrittenAt, now) && !IsDone(j, _ => true, readLogTail))
            .Select(j => j.Name)
            .ToList();

    /// <summary>
    /// What a running job's log says it is doing: the latest line matching its
    /// <c>stepWhen</c> pattern, and its last non-empty line. Null when the job
    /// names no log or the log cannot be read yet.
    /// <para>
    /// Observed 2026-12-10 on harness:DSH-M5 stage 1.4: an hour-long Windows lane
    /// showed in the trajectory as twelve identical "still running" heartbeats,
    /// while its log said which gate it was in and which package had just passed.
    /// </para>
    /// </summary>
    public static JobProgress? ProgressOf(BackgroundJob job, Func<string, string?> readLogTail)
    {
        if (job.Log is null) return null;
        var text = readLogTail(job.Log);
        if (text is null) return null;

        string? last = null;
        string? step = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = Clean(raw);
            if (line.Length == 0) continue;
            last = line;
            if (job.StepWhen is null) continue;
            try
            {
                if (job.StepWhen.IsMatch(line)) step = line;
            }
            catch (RegexMatchTimeoutException)
            {
                // A pathological pattern reports no step; the last line still shows.
            }
        }

        return last is null ? null : new JobProgress(step, last);
    }

    /// <summary>
    /// Holds until every job is done, the deadline passes, or
    /// <paramref name="ct"/> is cancelled. <paramref name="onPoll"/> runs at every
    /// poll with the jobs still running and returns true when it reported
    /// something (their progress, typically), which counts as a heartbeat.
    /// <paramref name="onHeartbeat"/> runs when nothing was reported for
    /// <paramref name="heartbeat"/>, so the workstream shows activity while
    /// nothing else happens.
    /// </summary>
    public async Task<BackgroundWaitOutcome> HoldAsync(
        Func<BackgroundJob, bool> isDone,
        Func<DateTimeOffset> now,
        Func<TimeSpan, CancellationToken, Task> delay,
        TimeSpan poll,
        TimeSpan heartbeat,
        Func<IReadOnlyList<string>, Task> onHeartbeat,
        CancellationToken ct,
        Func<IReadOnlyList<BackgroundJob>, Task<bool>>? onPoll = null)
    {
        var start = now();
        var lastBeat = start;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var pendingJobs = this.Jobs.Where(j => !isDone(j)).ToList();
            var pending = pendingJobs.Select(j => j.Name).ToList();
            var at = now();
            if (pending.Count == 0) return new BackgroundWaitOutcome(false, pending, at - start);
            if (at >= this.Deadline) return new BackgroundWaitOutcome(true, pending, at - start);
            if (onPoll is not null && await onPoll(pendingJobs))
            {
                lastBeat = at;
            }
            else if (at - lastBeat >= heartbeat)
            {
                await onHeartbeat(pending);
                lastBeat = at;
            }

            var remaining = this.Deadline - at;
            await delay(remaining < poll ? remaining : poll, ct);
        }
    }

    /// <summary>True when a process with <paramref name="pid"/> is running on this machine.</summary>
    public static bool ProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The last megabyte of a log, or null when it cannot be read yet.</summary>
    public static string? ReadLogTail(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > MaxLogTailBytes) fs.Seek(-MaxLogTailBytes, SeekOrigin.End);
            using var reader = new StreamReader(fs);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static BackgroundJob? ParseJob(JsonElement j, int index, string workspace, DateTimeOffset declaredAt, out string? error)
    {
        error = null;
        if (j.ValueKind != JsonValueKind.Object)
        {
            error = $"jobs[{index}] must be an object";
            return null;
        }

        var name = j.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString())
            ? n.GetString()!
            : $"job {index}";
        int? pid = null;
        if (j.TryGetProperty("pid", out var p))
        {
            if (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var v) || v <= 0)
            {
                error = $"{name}: pid must be a positive integer";
                return null;
            }

            pid = v;
        }

        string? log = null;
        Regex? doneWhen = null;
        Regex? stepWhen = null;
        var hasLog = j.TryGetProperty("log", out var l) && l.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(l.GetString());
        var hasPattern = j.TryGetProperty("doneWhen", out var d) && d.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(d.GetString());
        var hasStep = j.TryGetProperty("stepWhen", out var s) && s.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(s.GetString());

        // A log alone is allowed beside a pid: the pid ends the job and the log
        // only reports its progress.
        if ((hasPattern && !hasLog) || (hasLog && !hasPattern && pid is null))
        {
            error = $"{name}: log and doneWhen are given together, or a log alone beside a pid";
            return null;
        }

        if (hasStep && !hasLog)
        {
            error = $"{name}: stepWhen needs a log";
            return null;
        }

        if (hasLog)
        {
            var raw = l.GetString()!;
            log = Path.IsPathFullyQualified(raw) ? raw : Path.GetFullPath(Path.Combine(workspace, raw));
            if (hasPattern)
            {
                doneWhen = Pattern(name, "doneWhen", d.GetString()!, RegexOptions.Multiline, out error);
                if (doneWhen is null) return null;
            }

            if (hasStep)
            {
                stepWhen = Pattern(name, "stepWhen", s.GetString()!, RegexOptions.None, out error);
                if (stepWhen is null) return null;
            }
        }

        if (pid is null && log is null)
        {
            error = $"{name}: give a pid, or a log with a doneWhen pattern";
            return null;
        }

        return new BackgroundJob(name, pid, log, doneWhen, stepWhen, declaredAt);
    }

    private static Regex? Pattern(string name, string field, string pattern, RegexOptions options, out string? error)
    {
        error = null;
        try
        {
            return new Regex(pattern, options | RegexOptions.CultureInvariant, PatternTimeout);
        }
        catch (ArgumentException ex)
        {
            error = $"{name}: {field} is not a valid pattern: {ex.Message}";
            return null;
        }
    }

    /// <summary>A log line without terminal colour codes or surrounding space, cut to a readable length.</summary>
    private static string Clean(string line)
    {
        var plain = AnsiEscape.Replace(line, "").Trim();
        return plain.Length <= MaxProgressLineLength ? plain : plain[..(MaxProgressLineLength - 1)] + "…";
    }
}

/// <summary>One declared background job.</summary>
/// <param name="Name">What the agent calls it.</param>
/// <param name="Pid">A Windows process id that runs until the job ends.</param>
/// <param name="Log">A log the job writes: with <paramref name="DoneWhen"/>, or alone beside a pid to report progress.</param>
/// <param name="DoneWhen">A line pattern in <paramref name="Log"/> that marks the job done.</param>
/// <param name="StepWhen">A line pattern in <paramref name="Log"/> whose latest match names the job's current step.</param>
/// <param name="DeclaredAt">When the declaration naming it was written; a job without a pid goes quiet from here at the earliest.</param>
public sealed record BackgroundJob(string Name, int? Pid, string? Log, Regex? DoneWhen, Regex? StepWhen = null, DateTimeOffset DeclaredAt = default);

/// <summary>What a running job's log says it is doing.</summary>
/// <param name="Step">The latest line matching the job's step pattern, if it has one and a line matched.</param>
/// <param name="LastLine">The log's last non-empty line.</param>
public sealed record JobProgress(string? Step, string LastLine);

/// <summary>How a hold ended.</summary>
/// <param name="TimedOut">True when the deadline passed with jobs still running.</param>
/// <param name="Pending">The jobs still running when it ended.</param>
/// <param name="Waited">How long it held.</param>
public sealed record BackgroundWaitOutcome(bool TimedOut, IReadOnlyList<string> Pending, TimeSpan Waited);