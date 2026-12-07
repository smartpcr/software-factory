// -----------------------------------------------------------------------
// <copyright file="CostEndpoints.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Endpoints;

using System.Globalization;
using Forge.Api.Contracts;
using Forge.Api.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// <c>GET /api/cost/summary</c> — single round-trip rollup that feeds the
/// <c>/cost</c> dashboard. Aggregates <see cref="AgentUsageRow"/> over a
/// date range by bucket × epic × agent so the UI doesn't have to make four
/// separate calls (header stats, spend stack, per-agent burn, today-vs-cap
/// gauge). Most-expensive cards stay sourced from the existing
/// <c>/api/state</c> payload; alerts remain client-side text for now (no
/// signal yet on the server).
/// </summary>
/// <remarks>
/// The range is chosen with either <c>days</c> (the last N days ending
/// today, default 7) or <c>from</c>/<c>to</c> (inclusive UTC dates,
/// <c>yyyy-MM-dd</c>). <c>bucket</c> is <c>hour</c> (UTC hours, one-day
/// ranges only), <c>day</c>, <c>week</c> (weeks start on Monday, clipped to
/// the range) or <c>month</c> (calendar months, clipped); when omitted it is
/// picked from the range length so the chart stays readable: a single day by
/// hour, up to 31 days by day, up to 120 days by week, otherwise by month.
/// </remarks>
public static class CostEndpoints
{
    private const decimal FallbackDailyCapUsd = 7.5m;

    /// <summary>Longest range accepted: three years, enough for any year-over-year view.</summary>
    private const int MaxRangeDays = 1096;

    private const int AutoDayBucketMaxDays = 31;

    private const int AutoWeekBucketMaxDays = 120;

    private static readonly string[] DayLabels =
    {
        "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat",
    };

    public static WebApplication MapCostEndpoints(this WebApplication app)
    {
        app.MapGet("/api/cost/summary", GetSummary)
            .WithTags("Cost")
            .WithName("GetCostSummary");
        return app;
    }

    private static async Task<IResult> GetSummary(
        int? days,
        string? from,
        string? to,
        string? bucket,
        ControlDbContext control,
        ProductDbContext db,
        CancellationToken ct)
    {
        // Day boundaries pinned to UTC midnight so the daily buckets line
        // up across timezones; matches the existing salary endpoint's
        // approach (CrewsEndpoints.GetSalary).
        var nowUtc = DateTimeOffset.UtcNow;
        var today = nowUtc.UtcDateTime.Date;
        var twentyFourAgo = nowUtc.AddDays(-1);
        var weekStart = today.AddDays(-6);

        DateTime rangeStart;
        DateTime rangeEnd;
        if (!string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to))
        {
            if (!TryParseDate(to, today, out rangeEnd))
            {
                return Results.BadRequest(new { error = "to must be a date in yyyy-MM-dd format" });
            }

            // Spend can't exist in the future, so a range ending after today
            // is trimmed to today rather than drawn as empty trailing bars.
            if (rangeEnd > today)
            {
                rangeEnd = today;
            }

            if (!TryParseDate(from, rangeEnd.AddDays(-6), out rangeStart))
            {
                return Results.BadRequest(new { error = "from must be a date in yyyy-MM-dd format" });
            }

            if (rangeStart > rangeEnd)
            {
                return Results.BadRequest(new { error = "from must be on or before to (and not after today)" });
            }
        }
        else
        {
            var window = Math.Clamp(days ?? 7, 1, MaxRangeDays);
            rangeEnd = today;
            rangeStart = today.AddDays(-(window - 1));
        }

        var spanDays = (int)(rangeEnd - rangeStart).TotalDays + 1;
        if (spanDays > MaxRangeDays)
        {
            return Results.BadRequest(new { error = $"range must be at most {MaxRangeDays} days" });
        }

        var bucketKind = string.IsNullOrWhiteSpace(bucket)
            ? spanDays == 1 ? "hour" : spanDays <= AutoDayBucketMaxDays ? "day" : spanDays <= AutoWeekBucketMaxDays ? "week" : "month"
            : bucket.Trim().ToLowerInvariant();
        if (bucketKind is not ("hour" or "day" or "week" or "month"))
        {
            return Results.BadRequest(new { error = "bucket must be hour, day, week or month" });
        }

        // Hour buckets split one day into its 24 UTC hours; a longer range
        // would need hundreds of bars.
        var byHour = bucketKind == "hour";
        if (byHour && spanDays != 1)
        {
            return Results.BadRequest(new { error = "bucket hour needs a one-day range (from equal to to)" });
        }

        var buckets = byHour
            ? Enumerable.Repeat((Start: rangeStart, End: rangeEnd), 24).ToList()
            : BuildBuckets(rangeStart, rangeEnd, bucketKind);
        var dayToBucket = new int[spanDays];
        for (var b = 0; !byHour && b < buckets.Count; b++)
        {
            for (var d = buckets[b].Start; d <= buckets[b].End; d = d.AddDays(1))
            {
                dayToBucket[(int)(d - rangeStart).TotalDays] = b;
            }
        }

        // The prior period has the same length and ends the day before the
        // range starts; it feeds the "vs prior" trend on the range stat.
        var priorStart = rangeStart.AddDays(-spanDays);

        // Pull only what we need from the ledger. SQLite EF can't filter
        // DateTimeOffset at the SQL layer reliably (and CostUsd uses a
        // decimal→double converter that won't push through SUM), so we
        // pull the columns and bucket in memory.
        var earliest = new DateTimeOffset(priorStart < weekStart ? priorStart : weekStart, TimeSpan.Zero);
        var rows = await control.AgentUsage.AsNoTracking()
            .Select(u => new { u.AgentId, u.CrewId, u.TaskId, u.Model, u.Provider, u.CostCategory, u.InputTokens, u.OutputTokens, u.CostUsd, u.StartedAt })
            .ToListAsync(ct);
        rows = rows.Where(r => r.StartedAt >= earliest).ToList();

        // Lookup tables. Cards keyed by id give us the epic; agents keyed
        // by id give us name + role for the burn table.
        var cards = await db.Cards.AsNoTracking()
            .Select(c => new { c.Id, c.Epic })
            .ToListAsync(ct);
        var cardEpic = cards
            .Where(c => !string.IsNullOrEmpty(c.Id))
            .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Epic, StringComparer.OrdinalIgnoreCase);

        var agents = await control.Agents.AsNoTracking()
            .Select(a => new { a.Id, a.Name, a.Role })
            .ToListAsync(ct);
        var agentInfo = agents.ToDictionary(
            a => a.Id,
            a => (a.Name, a.Role),
            StringComparer.OrdinalIgnoreCase);

        // Daily cap = sum of every crew's DailyBudgetUsd cap. If no crew
        // has a cap configured, fall back to a sensible constant so the
        // gauge still renders something defensible.
        var caps = await control.Crews.AsNoTracking()
            .Where(c => c.DailyBudgetUsd != null)
            .Select(c => c.DailyBudgetUsd!.Value)
            .ToListAsync(ct);
        var dailyCap = caps.Count > 0 ? caps.Sum() : FallbackDailyCapUsd;

        // Work item → repo → product lookups for per-agent filtering.
        var workItems = await db.WorkItems.AsNoTracking()
            .Select(w => new { w.Id, w.RepoId })
            .ToListAsync(ct);
        var wiRepo = workItems
            .Where(w => !string.IsNullOrEmpty(w.RepoId))
            .GroupBy(w => w.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().RepoId!, StringComparer.OrdinalIgnoreCase);

        // Phase 80.B — repo→product mapping comes from the control registry
        // (the full repo row now lives per-product; the registry is the
        // cross-product index).
        var repoRows = await control.RepoRegistry.AsNoTracking()
            .Select(r => new { r.Id, r.ProductId })
            .ToListAsync(ct);
        var repoProduct = repoRows
            .Where(r => !string.IsNullOrEmpty(r.ProductId))
            .GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().ProductId!, StringComparer.OrdinalIgnoreCase);
        var productNames = (await control.Products.AsNoTracking()
                .Select(p => new { p.Id, p.Name })
                .ToListAsync(ct))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);
        var crewNames = (await control.Crews.AsNoTracking()
                .Select(c => new { c.Id, c.Name })
                .ToListAsync(ct))
            .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);

        // Bucket accumulators — index 0 is the oldest bucket.
        var bucketTotals = new decimal[buckets.Count];
        var bucketByEpic = new Dictionary<string, decimal>[buckets.Count];
        for (var i = 0; i < buckets.Count; i++)
        {
            bucketByEpic[i] = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        }

        var perAgent = new Dictionary<string, AgentAccumulator>(StringComparer.OrdinalIgnoreCase);
        var recent = new Dictionary<string, (decimal Cost24h, decimal Cost7d)>(StringComparer.OrdinalIgnoreCase);
        var epicTotals = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var slices = new Dictionary<SliceKey, SliceAccumulator>();
        var recentBySlice = new Dictionary<SliceKey, (decimal Cost24h, decimal Cost7d)>();
        decimal todayUsd = 0m, weekUsd = 0m, rangeUsd = 0m, priorUsd = 0m;

        foreach (var r in rows)
        {
            var date = r.StartedAt.UtcDateTime.Date;
            var epic = !string.IsNullOrEmpty(r.TaskId) && cardEpic.TryGetValue(r.TaskId, out var e)
                ? e
                : "unassigned";
            var repo = !string.IsNullOrEmpty(r.TaskId) ? wiRepo.GetValueOrDefault(r.TaskId, string.Empty) : string.Empty;
            var sliceKey = new SliceKey(
                r.AgentId,
                r.Model ?? string.Empty,
                r.Provider ?? string.Empty,
                r.CrewId ?? string.Empty,
                epic,
                string.IsNullOrEmpty(r.CostCategory) ? "generator" : r.CostCategory,
                repo);

            // "Now" figures — independent of the requested range so the
            // header, gauge and 24h/7d columns never change meaning.
            if (date >= weekStart && date <= today)
            {
                weekUsd += r.CostUsd;
                if (date == today)
                {
                    todayUsd += r.CostUsd;
                }

                var rec = recent.GetValueOrDefault(r.AgentId);
                rec.Cost7d += r.CostUsd;
                if (r.StartedAt >= twentyFourAgo)
                {
                    rec.Cost24h += r.CostUsd;
                }

                recent[r.AgentId] = rec;

                var sliceRecent = recentBySlice.GetValueOrDefault(sliceKey);
                sliceRecent.Cost7d += r.CostUsd;
                if (r.StartedAt >= twentyFourAgo)
                {
                    sliceRecent.Cost24h += r.CostUsd;
                }

                recentBySlice[sliceKey] = sliceRecent;
            }

            if (date >= priorStart && date < rangeStart)
            {
                priorUsd += r.CostUsd;
                continue;
            }

            if (date < rangeStart || date > rangeEnd)
            {
                continue;
            }

            var b = byHour ? r.StartedAt.UtcDateTime.Hour : dayToBucket[(int)(date - rangeStart).TotalDays];

            rangeUsd += r.CostUsd;
            bucketTotals[b] += r.CostUsd;
            bucketByEpic[b][epic] = bucketByEpic[b].GetValueOrDefault(epic) + r.CostUsd;
            epicTotals[epic] = epicTotals.GetValueOrDefault(epic) + r.CostUsd;

            if (!perAgent.TryGetValue(r.AgentId, out var acc))
            {
                acc = new AgentAccumulator(buckets.Count);
                perAgent[r.AgentId] = acc;
            }

            acc.CostRange += r.CostUsd;
            acc.Tokens += r.InputTokens + r.OutputTokens;
            acc.Spark[b] += r.CostUsd;
            if (!string.IsNullOrEmpty(r.TaskId))
            {
                acc.TaskIds.Add(r.TaskId);
            }

            if (!slices.TryGetValue(sliceKey, out var slice))
            {
                slice = new SliceAccumulator(buckets.Count);
                slices[sliceKey] = slice;
            }

            slice.CostRange += r.CostUsd;
            slice.Tokens += r.InputTokens + r.OutputTokens;
            slice.Spark[b] += r.CostUsd;
        }

        // Materialise the response. Buckets flow oldest → newest; agents
        // are sorted by range cost descending so the highest-burn agents
        // show first in the UI table.
        var points = new List<CostDailyPoint>(buckets.Count);
        for (var i = 0; i < buckets.Count; i++)
        {
            var (start, end) = buckets[i];
            points.Add(new CostDailyPoint(
                Date: FormatDate(start),
                Label: byHour ? $"{i:00}:00" : BucketLabel(start, bucketKind, spanDays, rangeStart, rangeEnd),
                TotalUsd: Round(bucketTotals[i]),
                ByEpic: bucketByEpic[i].ToDictionary(kv => kv.Key, kv => Round(kv.Value), StringComparer.OrdinalIgnoreCase),
                EndDate: FormatDate(end)));
        }

        var epicList = epicTotals
            .Select(kv => new CostByEpic(kv.Key, Round(kv.Value)))
            .OrderByDescending(e => e.TotalUsd)
            .ToList();

        var agentList = perAgent
            .Select(kv =>
            {
                var (name, role) = agentInfo.TryGetValue(kv.Key, out var info)
                    ? info
                    : (kv.Key, string.Empty);
                var agentRepos = kv.Value.TaskIds
                    .Select(t => wiRepo.GetValueOrDefault(t, string.Empty))
                    .Where(r => !string.IsNullOrEmpty(r))
                    .Distinct()
                    .ToList();
                var agentProducts = agentRepos
                    .Select(r => repoProduct.GetValueOrDefault(r, string.Empty))
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Distinct()
                    .ToList();
                var rec = recent.GetValueOrDefault(kv.Key);
                return new AgentBurn(
                    Id: kv.Key,
                    Name: name,
                    Role: role,
                    Cost24hUsd: Round(rec.Cost24h),
                    Cost7dUsd: Round(rec.Cost7d),
                    Tokens: kv.Value.Tokens,
                    Spark: kv.Value.Spark.Select(Round).ToList(),
                    Repos: agentRepos,
                    Products: agentProducts,
                    CostRangeUsd: Round(kv.Value.CostRange));
            })
            .OrderByDescending(a => a.CostRangeUsd)
            .ToList();

        var sliceList = slices
            .Select(kv =>
            {
                var k = kv.Key;
                var (name, role) = agentInfo.TryGetValue(k.AgentId, out var info) ? info : (k.AgentId, string.Empty);
                var productId = string.IsNullOrEmpty(k.RepoId) ? string.Empty : repoProduct.GetValueOrDefault(k.RepoId, string.Empty);
                var rec = recentBySlice.GetValueOrDefault(k);
                return new CostSlice(
                    AgentId: k.AgentId,
                    AgentName: name,
                    Role: role,
                    Model: k.Model,
                    Provider: k.Provider,
                    CrewId: k.CrewId,
                    CrewName: crewNames.GetValueOrDefault(k.CrewId, k.CrewId),
                    EpicId: k.EpicId,
                    Category: k.Category,
                    RepoId: k.RepoId,
                    ProductId: productId,
                    ProductName: string.IsNullOrEmpty(productId) ? string.Empty : productNames.GetValueOrDefault(productId, productId),
                    Cost24hUsd: Round(rec.Cost24h),
                    Cost7dUsd: Round(rec.Cost7d),
                    CostRangeUsd: Round(kv.Value.CostRange),
                    Tokens: kv.Value.Tokens,
                    Spark: kv.Value.Spark.Select(Round).ToList());
            })
            .OrderByDescending(x => x.CostRangeUsd)
            .ToList();

        var todayIndex = today < rangeStart || today > rangeEnd
            ? -1
            : byHour ? nowUtc.UtcDateTime.Hour : dayToBucket[(int)(today - rangeStart).TotalDays];

        return Results.Ok(new CostSummary(
            TodayUsd: Round(todayUsd),
            Week7dUsd: Round(weekUsd),
            DailyCapUsd: Round(dailyCap),
            TodayIndex: todayIndex,
            Days: points,
            Epics: epicList,
            Agents: agentList,
            RangeStart: FormatDate(rangeStart),
            RangeEnd: FormatDate(rangeEnd),
            Bucket: bucketKind,
            RangeUsd: Round(rangeUsd),
            PriorRangeUsd: Round(priorUsd),
            Slices: sliceList));
    }

    /// <summary>
    /// Splits the inclusive range into consecutive buckets. Week buckets
    /// break on Mondays and month buckets on the 1st, so the first and last
    /// bucket may be partial.
    /// </summary>
    private static List<(DateTime Start, DateTime End)> BuildBuckets(DateTime rangeStart, DateTime rangeEnd, string bucketKind)
    {
        var buckets = new List<(DateTime Start, DateTime End)>();
        var cursor = rangeStart;
        while (cursor <= rangeEnd)
        {
            var next = bucketKind switch
            {
                "week" => cursor.AddDays(7 - (((int)cursor.DayOfWeek + 6) % 7)),
                "month" => new DateTime(cursor.Year, cursor.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1),
                _ => cursor.AddDays(1),
            };
            var end = next.AddDays(-1);
            buckets.Add((cursor, end > rangeEnd ? rangeEnd : end));
            cursor = next;
        }

        return buckets;
    }

    private static string BucketLabel(DateTime start, string bucketKind, int spanDays, DateTime rangeStart, DateTime rangeEnd)
    {
        return bucketKind switch
        {
            "month" => start.ToString(rangeStart.Year == rangeEnd.Year ? "MMM" : "MMM yy", CultureInfo.InvariantCulture),
            "week" => start.ToString("MMM d", CultureInfo.InvariantCulture),
            _ => spanDays <= 7
                ? DayLabels[(int)start.DayOfWeek]
                : start.ToString("MMM d", CultureInfo.InvariantCulture),
        };
    }

    private static bool TryParseDate(string? value, DateTime fallback, out DateTime date)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            date = fallback;
            return true;
        }

        if (DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            date = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Utc);
            return true;
        }

        date = default;
        return false;
    }

    private static string FormatDate(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static decimal Round(decimal v) => Math.Round(v, 6);

    private readonly record struct SliceKey(
        string AgentId,
        string Model,
        string Provider,
        string CrewId,
        string EpicId,
        string Category,
        string RepoId);

    private sealed class SliceAccumulator
    {
        public SliceAccumulator(int buckets)
        {
            this.Spark = new decimal[buckets];
        }

        public decimal CostRange { get; set; }

        public long Tokens { get; set; }

        public decimal[] Spark { get; }
    }

    private sealed class AgentAccumulator
    {
        public AgentAccumulator(int buckets)
        {
            this.Spark = new decimal[buckets];
            this.TaskIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        public decimal CostRange { get; set; }

        public long Tokens { get; set; }

        public decimal[] Spark { get; }

        public HashSet<string> TaskIds { get; }
    }
}
