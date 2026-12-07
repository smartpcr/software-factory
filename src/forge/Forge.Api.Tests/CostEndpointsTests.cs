// -----------------------------------------------------------------------
// <copyright file="CostEndpointsTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Forge.Api.Persistence;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Phase 11 — <c>GET /api/cost/summary</c> aggregates the agent_usage ledger
/// by day × epic × agent. Covers the three contracts the UI relies on:
/// <list type="bullet">
///   <item>Today / week / cap totals match the underlying rows.</item>
///   <item>Daily series spans the requested window and bucket-by-epic
///         resolves <c>TaskId</c> through the cards table.</item>
///   <item>Per-agent burn separates 24h from 7d and reports tokens.</item>
/// </list>
/// </summary>
public class CostEndpointsTests
{
    [Fact]
    public async Task Returns_Default_7Day_Window_With_Aggregated_Totals()
    {
        using var factory = new ForgeWebApplicationFactory();
        var now = DateTimeOffset.UtcNow;
        var startOfToday = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);

        // The test factory boots an empty DB (only crews + agents are
        // seeded), so insert a card explicitly to exercise the TaskId →
        // epic resolution.
        const string sampleCardId = "card-cost-test-1";
        const string sampleCardEpic = "EPIC-024";
        using (var scope = factory.Services.CreateScope())
        {
            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            db.Cards.Add(new CardRow
            {
                Id = sampleCardId,
                Sort = 1,
                Epic = sampleCardEpic,
                Col = "build",
                Type = "task",
                Title = "cost test",
                Pts = 1,
                Priority = "P2",
            });

            // Three rows in the 7d window: two for today (one bound to
            // the card so it lands in that epic, one unassigned), one
            // four days ago.
            control.AgentUsage.AddRange(
                Row("E4", "crew-eng", 1.20m, sampleCardId, startOfToday.AddHours(2), input: 1000, output: 500),
                Row("E4", "crew-eng", 0.30m, taskId: string.Empty, startedAt: startOfToday.AddHours(3), input: 200, output: 100),
                Row("R3", "crew-rev", 0.40m, sampleCardId, startOfToday.AddDays(-4), input: 400, output: 100));
            await control.SaveChangesAsync(); await db.SaveChangesAsync();
        }

        using var client = await SignedInClientAsync(factory);
        var resp = await client.GetAsync("/api/cost/summary");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert.Equal(7, root.GetProperty("days").GetArrayLength());
        Assert.Equal(6, root.GetProperty("todayIndex").GetInt32());

        var todayUsd = root.GetProperty("todayUsd").GetDecimal();
        Assert.True(todayUsd >= 1.50m, $"todayUsd={todayUsd} expected >= 1.50 (1.20 + 0.30 from new rows; seed may add more)");

        var week = root.GetProperty("week7dUsd").GetDecimal();
        Assert.True(week >= 1.90m, $"week7dUsd={week} expected >= 1.90 (sum of new rows; seed may add more)");

        // Epic bucket: the card-bound row should land in the card's epic.
        var todayBucket = root.GetProperty("days")[6];
        var byEpic = todayBucket.GetProperty("byEpic");
        Assert.True(byEpic.TryGetProperty(sampleCardEpic, out var epicSlice),
            $"today's byEpic missing '{sampleCardEpic}'; got {byEpic}");
        Assert.True(epicSlice.GetDecimal() >= 1.20m);
        Assert.True(byEpic.TryGetProperty("unassigned", out var unassigned)
            && unassigned.GetDecimal() >= 0.30m, "unassigned bucket must include rows with empty TaskId");
    }

    [Fact]
    public async Task Reports_Per_Agent_Burn_With_Tokens_And_Spark()
    {
        using var factory = new ForgeWebApplicationFactory();
        var now = DateTimeOffset.UtcNow;
        var startOfToday = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);

        using (var scope = factory.Services.CreateScope())
        {
            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            control.AgentUsage.AddRange(
                Row("E4", "crew-eng", 0.50m, taskId: string.Empty, startedAt: startOfToday.AddHours(1), input: 1000, output: 500),
                Row("E4", "crew-eng", 0.20m, taskId: string.Empty, startedAt: startOfToday.AddDays(-3), input: 400, output: 100));
            await control.SaveChangesAsync(); await db.SaveChangesAsync();
        }

        using var client = await SignedInClientAsync(factory);
        var resp = await client.GetAsync("/api/cost/summary");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var agents = doc.RootElement.GetProperty("agents");
        var e4 = agents.EnumerateArray().FirstOrDefault(a => a.GetProperty("id").GetString() == "E4");
        Assert.NotEqual(JsonValueKind.Undefined, e4.ValueKind);

        Assert.True(e4.GetProperty("cost7dUsd").GetDecimal() >= 0.70m);
        Assert.True(e4.GetProperty("cost24hUsd").GetDecimal() >= 0.50m);
        Assert.True(e4.GetProperty("tokens").GetInt64() >= 2000); // 1500 + 500
        Assert.Equal(7, e4.GetProperty("spark").GetArrayLength());
    }

    [Fact]
    public async Task Custom_Range_Buckets_By_Month_And_Reports_Prior_Period()
    {
        using var factory = new ForgeWebApplicationFactory();

        // A fully past range (two calendar months) so "today" is outside it
        // and seed rows near now can't leak into the range or prior totals.
        var from = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2025, 6, 30, 0, 0, 0, DateTimeKind.Utc);
        DateTimeOffset At(int year, int month, int day) => new(new DateTime(year, month, day, 12, 0, 0, DateTimeKind.Utc), TimeSpan.Zero);

        using (var scope = factory.Services.CreateScope())
        {
            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            control.AgentUsage.AddRange(
                Row("E4", "crew-eng", 1.00m, taskId: string.Empty, startedAt: At(2025, 1, 15), input: 100, output: 100),
                Row("E4", "crew-eng", 2.00m, taskId: string.Empty, startedAt: At(2025, 3, 1), input: 300, output: 100),
                Row("R3", "crew-rev", 0.50m, taskId: string.Empty, startedAt: At(2025, 6, 30)),

                // Prior period = the 181 days before Jan 1 2025.
                Row("E4", "crew-eng", 4.00m, taskId: string.Empty, startedAt: At(2024, 12, 31)),

                // Outside both range and prior period.
                Row("E4", "crew-eng", 9.00m, taskId: string.Empty, startedAt: At(2025, 7, 1)));
            await control.SaveChangesAsync();
        }

        using var client = await SignedInClientAsync(factory);
        var resp = await client.GetAsync($"/api/cost/summary?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert.Equal("month", root.GetProperty("bucket").GetString());
        Assert.Equal("2025-01-01", root.GetProperty("rangeStart").GetString());
        Assert.Equal("2025-06-30", root.GetProperty("rangeEnd").GetString());
        Assert.Equal(-1, root.GetProperty("todayIndex").GetInt32());
        Assert.Equal(3.50m, root.GetProperty("rangeUsd").GetDecimal());
        Assert.Equal(4.00m, root.GetProperty("priorRangeUsd").GetDecimal());

        var points = root.GetProperty("days");
        Assert.Equal(6, points.GetArrayLength());
        Assert.Equal("2025-01-01", points[0].GetProperty("date").GetString());
        Assert.Equal("2025-01-31", points[0].GetProperty("endDate").GetString());
        Assert.Equal("Jan", points[0].GetProperty("label").GetString());
        Assert.Equal(1.00m, points[0].GetProperty("totalUsd").GetDecimal());
        Assert.Equal(0m, points[1].GetProperty("totalUsd").GetDecimal());
        Assert.Equal(2.00m, points[2].GetProperty("totalUsd").GetDecimal());
        Assert.Equal(0.50m, points[5].GetProperty("totalUsd").GetDecimal());

        var e4 = root.GetProperty("agents").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "E4");
        Assert.Equal(3.00m, e4.GetProperty("costRangeUsd").GetDecimal());
        Assert.Equal(600, e4.GetProperty("tokens").GetInt64());
        Assert.Equal(6, e4.GetProperty("spark").GetArrayLength());
    }

    [Fact]
    public async Task Slices_Break_Spend_Down_By_Model_Provider_And_Product()
    {
        using var factory = new ForgeWebApplicationFactory();
        DateTimeOffset At(int day) => new(new DateTime(2025, 3, day, 12, 0, 0, DateTimeKind.Utc), TimeSpan.Zero);

        // SignedInClientAsync seeds product "p" with repo "repo-p"; a work
        // item in that repo lets usage rows resolve to the product.
        using var client = await SignedInClientAsync(factory);
        using (var scope = factory.Services.CreateScope())
        {
            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            db.WorkItems.Add(new WorkItemRow
            {
                Id = "wi-slice",
                Type = "step",
                Track = "design",
                State = "active",
                Title = "slice",
                RepoId = "repo-p",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            var gen = Row("E4", "crew-eng", 1.00m, "wi-slice", At(3), input: 100, output: 50);
            gen.Model = "claude-opus-5.5";
            gen.Provider = "copilot";
            var gen2 = Row("E4", "crew-eng", 0.50m, "wi-slice", At(4), input: 10, output: 5);
            gen2.Model = "claude-opus-5.5";
            gen2.Provider = "copilot";
            var eval = Row("R3", "crew-rev", 0.25m, "wi-slice", At(4));
            eval.Model = "gpt-6.1-sol";
            eval.Provider = "copilot";
            eval.CostCategory = "evaluator";

            // A pre-Phase-110 row: no model, no provider, no task.
            var legacy = Row("E4", "crew-eng", 2.00m, taskId: string.Empty, startedAt: At(5));
            legacy.Model = string.Empty;
            control.AgentUsage.AddRange(gen, gen2, eval, legacy);
            await control.SaveChangesAsync();
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/cost/summary?from=2025-03-01&to=2025-03-07");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var slices = doc.RootElement.GetProperty("slices").EnumerateArray().ToList();

        decimal Sum(Func<JsonElement, bool> match) =>
            slices.Where(match).Sum(s => s.GetProperty("costRangeUsd").GetDecimal());
        string Str(JsonElement s, string name) => s.GetProperty(name).GetString() ?? string.Empty;

        Assert.Equal(3.75m, Sum(_ => true));

        // Two rows with identical keys collapse into one slice.
        var opus = Assert.Single(slices, s => Str(s, "model") == "claude-opus-5.5");
        Assert.Equal(1.50m, opus.GetProperty("costRangeUsd").GetDecimal());
        Assert.Equal(165, opus.GetProperty("tokens").GetInt64());
        Assert.Equal(7, opus.GetProperty("spark").GetArrayLength());
        Assert.Equal("generator", Str(opus, "category"));
        Assert.Equal("repo-p", Str(opus, "repoId"));
        Assert.Equal("p", Str(opus, "productId"));
        Assert.Equal("p", Str(opus, "productName"));

        Assert.Equal(0.25m, Sum(s => Str(s, "model") == "gpt-6.1-sol" && Str(s, "category") == "evaluator"));
        Assert.Equal(1.75m, Sum(s => Str(s, "provider") == "copilot"));
        Assert.Equal(1.75m, Sum(s => Str(s, "productId") == "p"));

        // Legacy row: model/provider not recorded, no product.
        var old = Assert.Single(slices, s => Str(s, "model") == string.Empty);
        Assert.Equal(2.00m, old.GetProperty("costRangeUsd").GetDecimal());
        Assert.Equal(string.Empty, Str(old, "provider"));
        Assert.Equal(string.Empty, Str(old, "productId"));
        Assert.Equal("unassigned", Str(old, "epicId"));
    }

    [Fact]
    public async Task Week_Buckets_Break_On_Monday_And_Clip_To_Range()
    {
        using var factory = new ForgeWebApplicationFactory();
        using var client = await SignedInClientAsync(factory);

        // 2025-01-01 is a Wednesday; 2025-01-20 is a Monday.
        var resp = await client.GetAsync("/api/cost/summary?from=2025-01-01&to=2025-01-20&bucket=week");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var points = doc.RootElement.GetProperty("days");
        var spans = points.EnumerateArray()
            .Select(p => $"{p.GetProperty("date").GetString()}..{p.GetProperty("endDate").GetString()}")
            .ToList();
        Assert.Equal(
            new[] { "2025-01-01..2025-01-05", "2025-01-06..2025-01-12", "2025-01-13..2025-01-19", "2025-01-20..2025-01-20" },
            spans);
    }

    [Fact]
    public async Task One_Day_Range_Buckets_By_Utc_Hour()
    {
        using var factory = new ForgeWebApplicationFactory();
        DateTimeOffset At(int day, int hour, int minute) => new(new DateTime(2025, 3, day, hour, minute, 0, DateTimeKind.Utc), TimeSpan.Zero);

        using (var scope = factory.Services.CreateScope())
        {
            var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            control.AgentUsage.AddRange(
                Row("E4", "crew-eng", 1.00m, taskId: string.Empty, startedAt: At(4, 2, 15)),
                Row("E4", "crew-eng", 0.50m, taskId: string.Empty, startedAt: At(4, 2, 45)),
                Row("R3", "crew-rev", 0.25m, taskId: string.Empty, startedAt: At(4, 23, 59)),

                // The day before is the prior period, not hour 0.
                Row("E4", "crew-eng", 4.00m, taskId: string.Empty, startedAt: At(3, 23, 0)));
            await control.SaveChangesAsync();
        }

        using var client = await SignedInClientAsync(factory);
        var resp = await client.GetAsync("/api/cost/summary?from=2025-03-04&to=2025-03-04");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("hour", root.GetProperty("bucket").GetString());
        Assert.Equal(-1, root.GetProperty("todayIndex").GetInt32());
        Assert.Equal(1.75m, root.GetProperty("rangeUsd").GetDecimal());
        Assert.Equal(4.00m, root.GetProperty("priorRangeUsd").GetDecimal());

        var points = root.GetProperty("days");
        Assert.Equal(24, points.GetArrayLength());
        Assert.Equal("00:00", points[0].GetProperty("label").GetString());
        Assert.Equal("23:00", points[23].GetProperty("label").GetString());
        Assert.Equal("2025-03-04", points[2].GetProperty("date").GetString());
        Assert.Equal("2025-03-04", points[2].GetProperty("endDate").GetString());
        Assert.Equal(1.50m, points[2].GetProperty("totalUsd").GetDecimal());
        Assert.Equal(0.25m, points[23].GetProperty("totalUsd").GetDecimal());
        Assert.Equal(0m, points[0].GetProperty("totalUsd").GetDecimal());

        var e4 = root.GetProperty("agents").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "E4");
        Assert.Equal(24, e4.GetProperty("spark").GetArrayLength());
        Assert.Equal(1.50m, e4.GetProperty("spark")[2].GetDecimal());
    }

    [Fact]
    public async Task Today_By_Hour_Marks_The_Current_Hour()
    {
        using var factory = new ForgeWebApplicationFactory();
        using var client = await SignedInClientAsync(factory);
        var today = DateTimeOffset.UtcNow.UtcDateTime.Date;

        var resp = await client.GetAsync($"/api/cost/summary?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var index = doc.RootElement.GetProperty("todayIndex").GetInt32();

        // The hour can roll over between the request and this line.
        var hour = DateTimeOffset.UtcNow.UtcDateTime.Hour;
        Assert.True(index == hour || index == (hour + 23) % 24, $"todayIndex={index}, current UTC hour={hour}");
    }

    [Fact]
    public async Task Range_Ending_In_Future_Is_Trimmed_To_Today()
    {
        using var factory = new ForgeWebApplicationFactory();
        using var client = await SignedInClientAsync(factory);
        var today = DateTimeOffset.UtcNow.UtcDateTime.Date;

        var resp = await client.GetAsync($"/api/cost/summary?from={today.AddDays(-2):yyyy-MM-dd}&to={today.AddDays(10):yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal(today.ToString("yyyy-MM-dd"), root.GetProperty("rangeEnd").GetString());
        Assert.Equal(3, root.GetProperty("days").GetArrayLength());
        Assert.Equal(2, root.GetProperty("todayIndex").GetInt32());
    }

    [Theory]
    [InlineData("from=2025-13-01&to=2025-12-31")]
    [InlineData("from=2025-02-01&to=2025-01-01")]
    [InlineData("from=2020-01-01&to=2025-01-01")]
    [InlineData("from=2025-01-01&to=2025-01-31&bucket=hour")]
    [InlineData("from=2025-01-01&to=2025-01-02&bucket=hour")]
    [InlineData("from=2025-01-01&to=2025-01-01&bucket=minute")]
    public async Task Rejects_Invalid_Range(string query)
    {
        using var factory = new ForgeWebApplicationFactory();
        using var client = await SignedInClientAsync(factory);

        var resp = await client.GetAsync($"/api/cost/summary?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    // /api/cost/summary sits behind operator authentication and product
    // scope, so every request comes from a paired admin operator.
    private static async Task<HttpClient> SignedInClientAsync(ForgeWebApplicationFactory factory)
    {
        await factory.SeedProductAsync("p");
        await factory.EnrollAsync("cost-admin", admin: true, productId: "p");
        var client = await factory.PairedClientAsync("cost-admin");
        client.DefaultRequestHeaders.Add(ProductScope.HeaderName, "p");
        return client;
    }

    private static AgentUsageRow Row(
        string agentId,
        string crewId,
        decimal cost,
        string taskId,
        DateTimeOffset startedAt,
        long input = 100,
        long output = 100) => new()
    {
        AgentId = agentId,
        CrewId = crewId,
        TaskId = taskId,
        Model = "local-stub",
        InputTokens = input,
        OutputTokens = output,
        CostUsd = cost,
        StartedAt = startedAt,
        EndedAt = startedAt,
        Status = "finished",
    };
}
