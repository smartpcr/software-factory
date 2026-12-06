// -----------------------------------------------------------------------
// <copyright file="TranscriptTimeline.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Picks the transcript events that a timeline needs. A model answer streams
/// as hundreds of <c>task.reasoning</c> and <c>task.token</c> fragments, which
/// are about nine in ten of a workstream's events, so a page of the newest
/// events covers only the last minutes of a long turn and the trajectory's
/// swimlanes showed the rest of the turn as empty. Only a run's first and last
/// fragment carry its timing (when the model started reasoning, when the reply
/// began, when it ended), so the timeline keeps those two and every other event.
/// </summary>
public static class TranscriptTimeline
{
    /// <summary>
    /// A kept event of a pruned iteration whose payload is longer than this is
    /// compacted (<see cref="CompactPayload"/>).
    /// </summary>
    public const int PrunedPayloadCap = 4096;

    /// <summary>The longest top-level string a compacted payload keeps.</summary>
    public const int PrunedStringCap = 1000;

    private const int IdChunk = 500;

    /// <summary>Raw rows read per query by <see cref="LoadNewestMergedAsync"/>.</summary>
    private const int RawChunk = 1000;

    /// <summary>The most raw rows one page of the step list reads.</summary>
    private const int MaxRawRowsPerPage = 20_000;

    /// <summary>
    /// Reads the work item's timeline after event <paramref name="afterId"/>: the
    /// kept events in id order, and how many events there were before thinning.
    /// </summary>
    public static async Task<(List<TaskTranscriptEventRow> Rows, int TotalCount)> LoadAsync(
        ProductDbContext db,
        string workItemId,
        long afterId,
        CancellationToken ct)
    {
        var heads = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == workItemId && e.Id > afterId)
            .OrderBy(e => e.Id)
            .Select(e => new { e.Id, e.Kind, e.AgentId })
            .ToListAsync(ct);
        var keep = KeepIds(heads.Select(h => (h.Id, h.Kind, h.AgentId)).ToList());
        var rows = new List<TaskTranscriptEventRow>(keep.Count);
        for (var i = 0; i < keep.Count; i += IdChunk)
        {
            // A List, not an array: on .NET 10 array.Contains binds to the span
            // overload, which EF Core cannot translate.
            var ids = keep.GetRange(i, Math.Min(IdChunk, keep.Count - i));
            rows.AddRange(await db.TaskTranscriptEvents.AsNoTracking()
                .Where(e => e.WorkItemId == workItemId && ids.Contains(e.Id))
                .ToListAsync(ct));
        }

        rows.Sort((a, b) => a.Id.CompareTo(b.Id));
        return (rows, heads.Count);
    }

    /// <summary>
    /// The streamed model output kinds, thinned to the edges of each run. The
    /// story crew writes them as <c>story.agent-*</c>, the impl loop as <c>task.*</c>.
    /// </summary>
    public static bool IsFragment(string kind) =>
        kind is "task.reasoning" or "task.token" or "story.agent-reasoning" or "story.agent-token";

    /// <summary>
    /// Returns the ids to keep, in the given order: every event that is not a
    /// fragment, and each fragment that starts or ends a run of the same kind
    /// from the same agent. Runs are taken per agent so two agents streaming at
    /// once (parallel reviewers) do not cut each other's runs short.
    /// </summary>
    /// <param name="rows">The work item's events in id order.</param>
    public static List<long> KeepIds(IReadOnlyList<(long Id, string Kind, string? AgentId)> rows)
    {
        var keep = new bool[rows.Count];
        var lastByAgent = new Dictionary<string, int>();
        for (var i = 0; i < rows.Count; i++)
        {
            var (_, kind, agent) = rows[i];
            var key = agent ?? string.Empty;
            if (!IsFragment(kind))
            {
                keep[i] = true;
            }
            else if (!lastByAgent.TryGetValue(key, out var prev) || rows[prev].Kind != kind)
            {
                keep[i] = true;
            }

            // The agent's previous event ends its run when this one differs in kind.
            if (lastByAgent.TryGetValue(key, out var before) && IsFragment(rows[before].Kind) && rows[before].Kind != kind)
            {
                keep[before] = true;
            }

            lastByAgent[key] = i;
        }

        // Each agent's last event ends whatever run it was in.
        foreach (var last in lastByAgent.Values)
        {
            keep[last] = true;
        }

        var ids = new List<long>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (keep[i])
            {
                ids.Add(rows[i].Id);
            }
        }

        return ids;
    }

    /// <summary>
    /// Reads the newest events of a work item before <paramref name="beforeId"/>
    /// (all of them when null) for the step list, with each run of streamed
    /// fragments merged (<see cref="MergeFragmentRuns"/>), until there are at
    /// least <paramref name="size"/> merged events or the work item's start.
    /// Counting merged events matters because fragments are about nine in ten of
    /// the rows: a page of 500 raw rows covered only the last minutes of a turn
    /// and hid every tool call before them (DSH-M4 Stage 9.2 e2e, 2026-12-05).
    /// <c>WindowStartId</c> is the oldest raw id read, the cursor for the next
    /// older page; null when there are no events.
    /// </summary>
    public static async Task<(List<TaskTranscriptEventRow> Rows, long? WindowStartId)> LoadNewestMergedAsync(
        ProductDbContext db,
        string workItemId,
        long? beforeId,
        int size,
        CancellationToken ct)
    {
        var raw = new List<TaskTranscriptEventRow>();
        var cursor = beforeId;
        var merged = new List<TaskTranscriptEventRow>();
        while (raw.Count < MaxRawRowsPerPage)
        {
            var query = db.TaskTranscriptEvents.AsNoTracking().Where(e => e.WorkItemId == workItemId);
            if (cursor is long c)
            {
                query = query.Where(e => e.Id < c);
            }

            var chunk = await query.OrderByDescending(e => e.Id).Take(RawChunk).ToListAsync(ct);
            if (chunk.Count == 0)
            {
                break;
            }

            raw.AddRange(chunk);
            cursor = chunk[^1].Id;
            merged = MergeFragmentRuns(raw.OrderBy(e => e.Id).ToList());
            if (merged.Count >= size || chunk.Count < RawChunk)
            {
                break;
            }
        }

        return (merged, raw.Count == 0 ? null : raw[^1].Id);
    }

    /// <summary>
    /// Merges each run of streamed fragments (<see cref="IsFragment"/>) of one
    /// agent into two events: the run's first fragment, carrying the text of
    /// every fragment but the last, and its last fragment unchanged. The two keep
    /// the run's start and end times, so the step list times answers as before
    /// and joins the same text. A run is broken the way <see cref="KeepIds"/>
    /// breaks it (another kind, or any other event of the same agent) and also
    /// at a reply fragment that repeats the whole reply so far (the closing
    /// event the step list uses to replace the fragments), which stays on its
    /// own. Other events are returned unchanged, in id order.
    /// </summary>
    /// <param name="rows">Events in id order.</param>
    public static List<TaskTranscriptEventRow> MergeFragmentRuns(IReadOnlyList<TaskTranscriptEventRow> rows)
    {
        // Each row's run: index of the run's first row, or -1 for a row in no run.
        var runOf = new int[rows.Count];
        var openRun = new Dictionary<string, (int First, int Last, string Kind, System.Text.StringBuilder Text)>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var key = row.AgentId ?? string.Empty;
            runOf[i] = -1;
            if (!IsFragment(row.Kind))
            {
                openRun.Remove(key);
                continue;
            }

            var text = FragmentText(row.PayloadJson);
            if (openRun.TryGetValue(key, out var run) && run.Kind == row.Kind)
            {
                var soFar = run.Text.ToString();
                var repeatsWhole = IsReply(row.Kind) && soFar.Length > 0
                    && text.Length >= soFar.Length && text.StartsWith(soFar, StringComparison.Ordinal);
                if (!repeatsWhole)
                {
                    run.Text.Append(text);
                    openRun[key] = (run.First, i, run.Kind, run.Text);
                    runOf[i] = run.First;
                    continue;
                }

                // The closing event is a run of its own; fragments after it start another.
                openRun.Remove(key);
                continue;
            }

            openRun[key] = (i, i, row.Kind, new System.Text.StringBuilder(text));
            runOf[i] = i;
        }

        // The last row of each run, by its first row.
        var lastOf = new Dictionary<int, int>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (runOf[i] >= 0)
            {
                lastOf[runOf[i]] = i;
            }
        }

        var result = new List<TaskTranscriptEventRow>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var first = runOf[i];
            if (first < 0 || (first == i && lastOf[i] == i))
            {
                result.Add(rows[i]);
                continue;
            }

            var last = lastOf[first];
            if (i == last)
            {
                result.Add(rows[i]);
            }
            else if (i == first)
            {
                var text = new System.Text.StringBuilder();
                for (var j = first; j < last; j++)
                {
                    if (runOf[j] == first)
                    {
                        text.Append(FragmentText(rows[j].PayloadJson));
                    }
                }

                result.Add(WithText(rows[i], text.ToString()));
            }

            // A fragment inside the run is carried by the run's first row.
        }

        return result;
    }

    /// <summary>The streamed reply kinds, whose closing event repeats the whole reply.</summary>
    private static bool IsReply(string kind) => kind is "task.token" or "story.agent-token";

    private static string FragmentText(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(payloadJson) ? "{}" : payloadJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "text", "delta" })
                {
                    if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                    {
                        return v.GetString() ?? string.Empty;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return string.Empty;
    }

    private static TaskTranscriptEventRow WithText(TaskTranscriptEventRow row, string text)
    {
        System.Text.Json.Nodes.JsonObject payload;
        try
        {
            payload = System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrEmpty(row.PayloadJson) ? "{}" : row.PayloadJson) as System.Text.Json.Nodes.JsonObject
                ?? new System.Text.Json.Nodes.JsonObject();
        }
        catch (JsonException)
        {
            payload = new System.Text.Json.Nodes.JsonObject();
        }

        payload.Remove("delta");
        payload["text"] = text;
        return new TaskTranscriptEventRow
        {
            Id = row.Id,
            WorkItemId = row.WorkItemId,
            Kind = row.Kind,
            AgentId = row.AgentId,
            CrewId = row.CrewId,
            PayloadJson = payload.ToJsonString(),
            At = row.At,
        };
    }

    /// <summary>
    /// Cuts every top-level string of a JSON object payload longer than
    /// <see cref="PrunedStringCap"/> characters (a tool's full output, a system
    /// prompt, a gate's stderr) and marks the cut. Timing fields are numbers
    /// and short strings, so the timeline is unchanged. Returns
    /// <paramref name="json"/> itself when there is nothing to cut.
    /// </summary>
    public static string CompactPayload(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return json;
            }

            var cut = false;
            using var ms = new System.IO.MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > PrunedStringCap } s)
                    {
                        w.WriteString(prop.Name, $"{s[..PrunedStringCap]}…[cut from {s.Length} chars when this iteration's transcript was pruned]");
                        cut = true;
                        continue;
                    }

                    prop.WriteTo(w);
                }

                w.WriteEndObject();
            }

            return cut ? System.Text.Encoding.UTF8.GetString(ms.ToArray()) : json;
        }
        catch (JsonException)
        {
            return json;
        }
    }
}