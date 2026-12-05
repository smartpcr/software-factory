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