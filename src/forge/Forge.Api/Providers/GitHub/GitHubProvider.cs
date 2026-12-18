// -----------------------------------------------------------------------
// <copyright file="GitHubProvider.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Providers.GitHub;

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Forge.Api.Auth;
using Forge.Api.Contracts;
using Forge.Api.Providers.Ado;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Phase 5.3 — REST-based GitHub provider. Uses a named HttpClient
/// (named "github") so tests can swap the message handler.
/// </summary>
public class GitHubProvider : IForgeProvider
{
    public const string ClientName = "github";
    private const string DefaultUserAgent = "forge-api/0.0";

    private readonly IHttpClientFactory clientFactory;
    private readonly GitHubOptions options;
    private readonly IAuthService? ghAuth;
    private readonly ILogger<GitHubProvider> logger;
    private readonly ProviderHealthState health = new("github");

    public GitHubProvider(
        IHttpClientFactory clientFactory,
        IOptions<GitHubOptions> options,
        IEnumerable<IAuthService> authServices,
        ILogger<GitHubProvider> logger)
    {
        this.clientFactory = clientFactory;
        this.options = options.Value;
        this.ghAuth = authServices.FirstOrDefault(s => s.Kind == "github");
        this.logger = logger;
    }

    public string Kind => "github";

    /// <summary>
    /// Repo-scoped operations require both a configured repo and an
    /// authenticated client. With the gh-CLI auth path the PAT is resolved
    /// dynamically per-call, so callers should generally rely on
    /// <see cref="HasAuthAsync"/> for the "do we have a token" question
    /// and only check this flag when a specific <c>options.Repo</c> matters.
    /// </summary>
    /// <summary>
    /// Configured = has a token. The global <c>options.Repo</c> is no longer
    /// required because per-repo sync paths supply <c>{owner}/{repo}</c> via
    /// <see cref="WorkItemSyncFilters.GitHubRepo"/>; legacy single-repo
    /// callers still see a true value when both global pieces are set.
    /// </summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(this.options.Pat)
        || this.ghAuth is not null;

    /// <summary>True when we can produce a bearer token (PAT or gh CLI).</summary>
    private async Task<bool> HasAuthAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(this.options.Pat)) return true;
        if (this.ghAuth is null) return false;
        var token = await this.ghAuth.GetAccessTokenAsync(ct);
        return !string.IsNullOrEmpty(token);
    }

    /// <summary>Resolves the bearer token: PAT first, gh CLI fallback.</summary>
    private async Task<string?> ResolveTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(this.options.Pat)) return this.options.Pat;
        if (this.ghAuth is null) return null;
        return await this.ghAuth.GetAccessTokenAsync(ct);
    }

    public async Task<IReadOnlyList<Card>> ListWorkItemsAsync(CancellationToken ct = default)
    {
        if (!this.IsConfigured) return Array.Empty<Card>();
        try
        {
            var client = this.NewClient();
            var resp = await client.GetAsync($"repos/{this.options.Repo}/issues?state=all&per_page=100", ct);
            this.health.RecordResponse(resp);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var cards = new List<Card>();
            foreach (var issue in doc.RootElement.EnumerateArray())
            {
                // The /issues endpoint includes PRs with a `pull_request` key — skip those here.
                if (issue.TryGetProperty("pull_request", out _)) continue;
                cards.Add(GitHubMapper.IssueToCard(issue, this.options.Repo));
            }
            this.health.MarkSync();
            return cards;
        }
        catch (Exception ex)
        {
            this.health.RecordError(ex);
            this.logger.LogWarning(ex, "GitHub ListWorkItemsAsync failed");
            return Array.Empty<Card>();
        }
    }

    public async Task<Card?> GetWorkItemAsync(string id, CancellationToken ct = default)
    {
        if (!this.IsConfigured) return null;
        var num = id.TrimStart('#');
        try
        {
            var client = this.NewClient();
            var resp = await client.GetAsync($"repos/{this.options.Repo}/issues/{num}", ct);
            this.health.RecordResponse(resp);
            if (resp.StatusCode == HttpStatusCode.NotFound) return null;
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return GitHubMapper.IssueToCard(doc.RootElement, this.options.Repo);
        }
        catch (Exception ex)
        {
            this.health.RecordError(ex);
            this.logger.LogWarning(ex, "GitHub GetWorkItemAsync({Id}) failed", id);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<WorkItem?> GetWorkItemForSyncAsync(string providerRef, CancellationToken ct = default)
    {
        if (!this.IsConfigured) return null;
        var num = providerRef.TrimStart('#');
        try
        {
            var client = this.NewClient();
            var resp = await client.GetAsync($"repos/{this.options.Repo}/issues/{num}", ct);
            this.health.RecordResponse(resp);
            if (resp.StatusCode == HttpStatusCode.NotFound) return null;
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return GitHubMapper.IssueToWorkItem(doc.RootElement, this.options.Repo, this.options.Repo);
        }
        catch (Exception ex)
        {
            this.health.RecordError(ex);
            this.logger.LogWarning(ex, "GitHub GetWorkItemForSyncAsync({Id}) failed", providerRef);
            return null;
        }
    }

    public async Task<IReadOnlyList<Pr>> ListPullRequestsAsync(CancellationToken ct = default)
    {
        if (!this.IsConfigured) return Array.Empty<Pr>();
        try
        {
            var client = this.NewClient();
            var resp = await client.GetAsync($"repos/{this.options.Repo}/pulls?state=open&per_page=100", ct);
            this.health.RecordResponse(resp);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var prs = new List<Pr>();
            foreach (var pr in doc.RootElement.EnumerateArray())
            {
                prs.Add(WithScopedId(GitHubMapper.PrToPr(pr, this.options.Repo), this.options.Repo));
            }
            this.health.MarkSync();
            return prs;
        }
        catch (Exception ex)
        {
            this.health.RecordError(ex);
            this.logger.LogWarning(ex, "GitHub ListPullRequestsAsync failed");
            return Array.Empty<Pr>();
        }
    }

    public async Task<Pr?> GetPullRequestAsync(string id, CancellationToken ct = default)
    {
        if (!this.IsConfigured) return null;
        var (repo, num) = this.ResolvePrCoords(id);
        if (string.IsNullOrEmpty(repo)) return null;
        try
        {
            var client = this.NewClient();
            var resp = await client.GetAsync($"repos/{repo}/pulls/{num}", ct);
            this.health.RecordResponse(resp);
            if (resp.StatusCode == HttpStatusCode.NotFound) return null;
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return WithScopedId(GitHubMapper.PrToPr(doc.RootElement, repo), repo);
        }
        catch (Exception ex)
        {
            this.health.RecordError(ex);
            this.logger.LogWarning(ex, "GitHub GetPullRequestAsync({Id}) failed", id);
            return null;
        }
    }

    public async Task<BuildStatus?> GetLatestBuildAsync(string branch, CancellationToken ct = default)
    {
        if (!this.IsConfigured) return null;
        try
        {
            var client = this.NewClient();
            var resp = await client.GetAsync(
                $"repos/{this.options.Repo}/commits/{Uri.EscapeDataString(branch)}/check-runs", ct);
            this.health.RecordResponse(resp);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("check_runs", out var arr) || arr.GetArrayLength() == 0) return null;

            // Aggregate: any failing → failing; any in-progress → running; else passing.
            var anyFailing = false;
            var anyRunning = false;
            var lastStep = "ci";
            foreach (var run in arr.EnumerateArray())
            {
                var status = run.TryGetProperty("status", out var s) ? s.GetString() : null;
                var conclusion = run.TryGetProperty("conclusion", out var c) ? c.GetString() : null;
                lastStep = run.TryGetProperty("name", out var n) ? n.GetString() ?? lastStep : lastStep;
                if (status == "in_progress" || status == "queued") anyRunning = true;
                if (conclusion is "failure" or "timed_out" or "cancelled") anyFailing = true;
            }
            var statusName = anyFailing ? "failing" : anyRunning ? "running" : "passing";
            var pct = statusName == "passing" ? 100 : statusName == "running" ? 50 : 100;
            return new BuildStatus(statusName, lastStep, pct, null);
        }
        catch (Exception ex)
        {
            this.health.RecordError(ex);
            this.logger.LogWarning(ex, "GitHub GetLatestBuildAsync({Branch}) failed", branch);
            return null;
        }
    }

    /// <summary>
    /// Phase 8.5 — list repositories the configured PAT can see.
    /// Walks <c>GET /user/repos</c> (which covers personal + org repos visible
    /// to the token) up to 100 entries. Falls back to the configured single
    /// repo when the call fails so the picker still has at least one entry.
    /// </summary>
    public async Task<IReadOnlyList<DiscoverableRepo>> ListRepositoriesAsync(CancellationToken ct = default)
    {
        // Repo discovery works with just a token — no need for a configured
        // default repo. This is the path the UI's "Discover" button uses.
        var client = await this.NewClientAsync(ct);
        if (client is null) return Array.Empty<DiscoverableRepo>();
        try
        {
            var resp = await client.GetAsync("user/repos?per_page=100&sort=pushed", ct);
            this.health.RecordResponse(resp);
            if (!resp.IsSuccessStatusCode) return Array.Empty<DiscoverableRepo>();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var list = new List<DiscoverableRepo>();
            foreach (var r in doc.RootElement.EnumerateArray())
            {
                var fullName = r.GetProperty("full_name").GetString() ?? string.Empty;
                if (string.IsNullOrEmpty(fullName)) continue;
                var slash = fullName.IndexOf('/');
                if (slash <= 0) continue;
                var owner = fullName[..slash];
                var name = fullName[(slash + 1)..];
                var clone = r.TryGetProperty("clone_url", out var c) ? c.GetString() ?? string.Empty : string.Empty;
                var defaultBranch = r.TryGetProperty("default_branch", out var db) ? db.GetString() ?? "main" : "main";
                if (string.IsNullOrEmpty(clone)) continue;
                list.Add(new DiscoverableRepo(
                    Kind: "github",
                    DisplayName: fullName,
                    RemoteUrl: clone,
                    DefaultBranch: defaultBranch,
                    GhOwner: owner,
                    GhRepo: name));
            }
            return list;
        }
        catch (Exception ex)
        {
            this.health.RecordError(ex);
            this.logger.LogWarning(ex, "GitHub ListRepositoriesAsync failed");
            return Array.Empty<DiscoverableRepo>();
        }
    }

    /// <summary>
    /// Phase 12.4 — pull rich <see cref="WorkItem"/>s for the WIT sync
    /// service. Differences from <see cref="ListWorkItemsAsync"/>:
    ///   * Builds the issues query string from <see cref="WorkItemSyncFilters"/>
    ///     (assignee, labels, since=updated-from).
    ///   * Returns the canonical Forge work-item shape including parent
    ///     extracted from the issue body or sub-issues field.
    /// </summary>
    public async Task<IReadOnlyList<WorkItem>> ListWorkItemsForSyncAsync(
        WorkItemSyncFilters filters, CancellationToken ct = default)
    {
        // Flatten the streaming batches for legacy callers.
        var all = new List<WorkItem>();
        try
        {
            await foreach (var batch in this.StreamWorkItemBatchesAsync(filters, ct))
            {
                all.AddRange(batch.Items);
            }
            return all;
        }
        catch (Exception ex)
        {
            this.health.RecordError(ex);
            this.logger.LogWarning(ex, "GitHub ListWorkItemsForSyncAsync failed");
            return all;
        }
    }

    /// <summary>
    /// Phase 23.5 — paginated streaming. Walks the GitHub
    /// <c>Link: rel="next"</c> chain one page at a time and yields each
    /// page as a separate batch. <see cref="WorkItemBatch.OpaqueCursor"/>
    /// stores the next-page URL so a mid-walk failure persists the resume
    /// token; a subsequent run starts with a single GET against that URL.
    /// Honours the <c>X-RateLimit-Remaining</c> floor: drops below
    /// <see cref="Services.SyncConstants.GithubRateLimitFloor"/> trigger a
    /// sleep until <c>X-RateLimit-Reset</c>.
    /// </summary>
    public async IAsyncEnumerable<WorkItemBatch> StreamWorkItemBatchesAsync(
        WorkItemSyncFilters filters,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        // Per-repo scope overrides the global Forge:GitHub:Repo. Required
        // when more than one GitHub repo is attached to the same Forge.
        var scopedRepo = !string.IsNullOrWhiteSpace(filters.GitHubRepo)
            ? filters.GitHubRepo!
            : this.options.Repo;
        if (string.IsNullOrWhiteSpace(scopedRepo)) yield break;
        // Auth must still come from somewhere global today (PAT or auth
        // service); if neither's around there's nothing to send.
        if (string.IsNullOrWhiteSpace(this.options.Pat) && this.ghAuth is null) yield break;

        var client = await this.NewClientAsync(ct);
        if (client is null) yield break;

        // Resume from a stored next-page URL when the prior run left a
        // cursor; otherwise build the first request from filters.
        var nextUrl = !string.IsNullOrEmpty(filters.StartCursor)
            ? filters.StartCursor!
            : $"repos/{scopedRepo}/issues{BuildSyncQueryString(filters)}";
        var pageIndex = 0;

        while (!string.IsNullOrEmpty(nextUrl))
        {
            ct.ThrowIfCancellationRequested();
            var resp = await client.GetAsync(nextUrl, ct);
            this.health.RecordResponse(resp);
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct);
                this.logger.LogWarning(
                    "GitHub issues {Status} for repo '{Repo}'. URL: {Url} | Response: {Body}",
                    (int)resp.StatusCode, scopedRepo, nextUrl, Trunc(errBody, 800));
                resp.Dispose();
                throw new HttpRequestException(
                    $"GitHub issues {(int)resp.StatusCode} for '{scopedRepo}': {Trunc(errBody, 400)}",
                    inner: null,
                    statusCode: resp.StatusCode);
            }

            // Honour the GitHub rate-limit floor before parsing the page so
            // a single tight loop never burns the bucket. A drop below
            // GithubRateLimitFloor sleeps until X-RateLimit-Reset.
            await this.HonourRateLimitAsync(resp, ct);

            using (resp)
            {
                var raw = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(raw);
                var items = new List<WorkItem>();
                foreach (var issue in doc.RootElement.EnumerateArray())
                {
                    if (issue.TryGetProperty("pull_request", out _)) continue; // skip PRs
                    var wi = GitHubMapper.IssueToWorkItem(issue, scopedRepo, scopedRepo);
                    if (filters.Types is { Count: > 0 } && !filters.Types.Contains(wi.Type)) continue;
                    items.Add(wi);
                }
                this.health.MarkSync();

                var advance = ParseNextLink(resp.Headers);
                yield return new WorkItemBatch(
                    Index: pageIndex,
                    Items: items,
                    OpaqueCursor: advance);
                nextUrl = advance ?? string.Empty;
                pageIndex++;
            }
        }
    }

    private static string Trunc(string s, int max) =>
        s is null ? string.Empty : (s.Length <= max ? s : s[..max] + "…");

    /// <summary>
    /// Phase 23.5 — extract the <c>Link: …; rel="next"</c> URL, if any,
    /// from a GitHub response. Returns null when no next page exists.
    /// </summary>
    private static string? ParseNextLink(System.Net.Http.Headers.HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Link", out var values)) return null;
        foreach (var raw in values)
        {
            // Link: <https://api.github.com/...?page=2>; rel="next", <https://...?page=10>; rel="last"
            foreach (var part in raw.Split(','))
            {
                var trimmed = part.Trim();
                if (!trimmed.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase)) continue;
                var lt = trimmed.IndexOf('<');
                var gt = trimmed.IndexOf('>');
                if (lt >= 0 && gt > lt) return trimmed.Substring(lt + 1, gt - lt - 1);
            }
        }
        return null;
    }

    /// <summary>
    /// Phase 23.5 — when <c>X-RateLimit-Remaining</c> falls below the
    /// configured floor, sleep until the reset epoch advertised by
    /// <c>X-RateLimit-Reset</c>. Tests inject deterministic values; in
    /// production this prevents the runner from burning the bucket.
    /// </summary>
    private async Task HonourRateLimitAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (!resp.Headers.TryGetValues("X-RateLimit-Remaining", out var remValues)) return;
        if (!int.TryParse(remValues.FirstOrDefault(), out var remaining)) return;
        if (remaining >= Services.SyncConstants.GithubRateLimitFloor) return;
        if (!resp.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues)) return;
        if (!long.TryParse(resetValues.FirstOrDefault(), out var resetEpoch)) return;

        var resetUtc = DateTimeOffset.FromUnixTimeSeconds(resetEpoch);
        var sleep = resetUtc - DateTimeOffset.UtcNow;
        if (sleep <= TimeSpan.Zero) return;
        // Cap at 60s so a misconfigured upstream can't pin the runner.
        var capped = TimeSpan.FromSeconds(Math.Min(sleep.TotalSeconds, Services.SyncConstants.MaxRetryAfterSeconds));
        try { await Task.Delay(capped, ct); }
        catch (TaskCanceledException) { throw; }
    }

    /// <summary>
    /// Public for the Batch B unit test. Builds the GitHub /issues query
    /// string from sync filters; missing filters drop their key.
    /// </summary>
    public static string BuildSyncQueryString(WorkItemSyncFilters filters)
    {
        var parts = new List<string> { "state=all", $"per_page={Services.SyncConstants.GithubPerPage}" };
        if (!string.IsNullOrWhiteSpace(filters.AssignedTo))
        {
            parts.Add($"assignee={Uri.EscapeDataString(filters.AssignedTo!)}");
        }
        if (filters.Types is { Count: > 0 })
        {
            // We also OR-match on labels so the API trims the working set;
            // the post-hoc filter in the caller still honours type strictly.
            var labels = filters.Types
                .Select(t => Uri.EscapeDataString(t))
                .ToArray();
            if (labels.Length > 0) parts.Add($"labels={string.Join(",", labels)}");
        }
        if (filters.UpdatedFrom is DateTimeOffset from)
        {
            parts.Add($"since={Uri.EscapeDataString(from.UtcDateTime.ToString("o"))}");
        }
        return "?" + string.Join("&", parts);
    }

    public async Task<ProviderHealth> TestConnectionAsync(CancellationToken ct = default)
    {
        // Three-state probe:
        //   1) repo + token  → probe /repos/{owner/repo} (most informative)
        //   2) token only    → probe /user (verifies the token works)
        //   3) no token      → "not connected — sign in via gh or set Forge:GitHub:Pat"
        var client = await this.NewClientAsync(ct);
        if (client is null)
        {
            return new ProviderHealth(this.Kind, false,
                "no token — sign in via gh CLI or set Forge:GitHub:Pat", null, 0, null, null);
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(this.options.Repo))
            {
                var resp = await client.GetAsync($"repos/{this.options.Repo}", ct);
                this.health.RecordResponse(resp);
                return resp.IsSuccessStatusCode
                    ? this.health.Snapshot(true, $"connected to {this.options.Repo}")
                    : this.health.Snapshot(false, $"HTTP {(int)resp.StatusCode}");
            }

            // Token-only: probe /user. Surfaces the resolved login back to the
            // health card so the operator sees which account the token belongs to.
            var userResp = await client.GetAsync("user", ct);
            this.health.RecordResponse(userResp);
            if (!userResp.IsSuccessStatusCode)
            {
                return this.health.Snapshot(false, $"HTTP {(int)userResp.StatusCode}");
            }
            using var doc = JsonDocument.Parse(await userResp.Content.ReadAsStringAsync(ct));
            var login = doc.RootElement.TryGetProperty("login", out var l) ? l.GetString() : null;
            return this.health.Snapshot(true,
                login is null
                    ? "connected (no default repo set)"
                    : $"connected as {login} (set a default repo to enable sync)");
        }
        catch (Exception ex)
        {
            this.health.RecordError(ex);
            return this.health.Snapshot(false, ex.Message);
        }
    }

    // -- Phase 6 write surface ----------------------------------------------

    public async Task<Card> CreateWorkItemAsync(NewWorkItemRequest req, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();
        var client = this.NewClient(ctx);
        var labels = req.Tags ?? Array.Empty<string>();
        // Map our `type` to a label so the round-trip via IssueToCard preserves it.
        var typeLabel = req.Type.ToLowerInvariant() switch
        {
            "bug" => "bug",
            "task" => "task",
            _ => "story",
        };
        var allLabels = labels.Append(typeLabel).Distinct().ToArray();
        var payload = JsonSerializer.Serialize(new
        {
            title = req.Title,
            body = req.Description,
            labels = allLabels,
        });
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"repos/{this.options.Repo}/issues")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return GitHubMapper.IssueToCard(doc.RootElement, this.options.Repo);
    }

    public async Task<Card> UpdateWorkItemAsync(string id, UpdateWorkItemRequest req, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();
        var client = this.NewClient(ctx);
        var num = id.TrimStart('#');
        var fields = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(req.Title))   fields["title"] = req.Title;
        if (!string.IsNullOrEmpty(req.State))   fields["state"] = req.State.ToLowerInvariant() == "done" ? "closed" : "open";
        if (req.Tags is not null)               fields["labels"] = req.Tags;
        if (!string.IsNullOrEmpty(req.AssigneeUniqueName)) fields["assignees"] = new[] { req.AssigneeUniqueName };
        if (fields.Count == 0)
        {
            var fresh = await this.GetWorkItemAsync(id, ct);
            return fresh ?? throw new InvalidOperationException($"Issue {id} not found");
        }
        var payload = JsonSerializer.Serialize(fields);
        using var msg = new HttpRequestMessage(new HttpMethod("PATCH"), $"repos/{this.options.Repo}/issues/{num}")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return GitHubMapper.IssueToCard(doc.RootElement, this.options.Repo);
    }

    public async Task CommentOnWorkItemAsync(string id, string body, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();
        var client = this.NewClient(ctx);
        var num = id.TrimStart('#');
        var payload = JsonSerializer.Serialize(new { body });
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"repos/{this.options.Repo}/issues/{num}/comments")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<Pr> CreatePullRequestAsync(NewPullRequestRequest req, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();
        var client = await this.NewClientAsync(ctx, ct);
        var scopedRepo = this.ScopedRepo(req.ProjectName, req.RepositoryName);
        if (string.IsNullOrEmpty(scopedRepo))
        {
            throw new InvalidOperationException(
                "GitHub PR create needs a repo. Pass GhOwner/GhRepo via NewPullRequestRequest.ProjectName/RepositoryName or set Forge:GitHub:Repo.");
        }
        var payload = JsonSerializer.Serialize(new
        {
            title = req.Title,
            body = req.Body,
            head = req.Branch,
            @base = req.BaseBranch,
            draft = req.Draft,
        });
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"repos/{scopedRepo}/pulls")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);

        // 422 from GitHub typically means "A pull request already exists for
        // this head branch." Search for the existing open PR and return it.
        if (resp.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            // GitHub `head` filter requires `owner:branch` format
            var owner = scopedRepo.Split('/')[0];
            var headFilter = $"{owner}:{req.Branch}";
            var searchResp = await client.GetAsync(
                $"repos/{scopedRepo}/pulls?state=open&head={Uri.EscapeDataString(headFilter)}&per_page=5", ct);
            if (searchResp.IsSuccessStatusCode)
            {
                using var searchDoc = JsonDocument.Parse(await searchResp.Content.ReadAsStringAsync(ct));
                var prs = searchDoc.RootElement;
                if (prs.ValueKind == JsonValueKind.Array && prs.GetArrayLength() > 0)
                {
                    return WithScopedId(GitHubMapper.PrToPr(prs[0], scopedRepo), scopedRepo);
                }
            }
            throw new HttpRequestException(
                $"GitHub POST pulls → 422. Body: {errBody}", null,
                System.Net.HttpStatusCode.UnprocessableEntity);
        }

        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return WithScopedId(GitHubMapper.PrToPr(doc.RootElement, scopedRepo), scopedRepo);
    }

    public Task ApprovePullRequestAsync(string id, ProviderCallContext ctx, CancellationToken ct = default) =>
        this.PostReviewAsync(id, "APPROVE", body: null, ctx, ct);

    public async Task ClosePullRequestAsync(string id, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();
        var client = await this.NewClientAsync(ctx, ct);
        var (repo, num) = this.ResolvePrCoords(id);
        var payload = JsonSerializer.Serialize(new { state = "closed" });
        using var msg = new HttpRequestMessage(HttpMethod.Patch, $"repos/{repo}/pulls/{num}")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        resp.EnsureSuccessStatusCode();
    }

    public Task RequestChangesOnPullRequestAsync(string id, string body, ProviderCallContext ctx, CancellationToken ct = default) =>
        this.PostReviewAsync(id, "REQUEST_CHANGES", body, ctx, ct);

    public async Task CommentOnPullRequestAsync(string id, string body, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();
        var client = await this.NewClientAsync(ctx, ct);
        var (repo, num) = this.ResolvePrCoords(id);
        var payload = JsonSerializer.Serialize(new { body });
        // GitHub treats comments on issue threads of PRs the same as issue comments.
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"repos/{repo}/issues/{num}/comments")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Phase 49 follow-up — post a threaded reply to a review comment.
    /// Uses GitHub's <c>POST /repos/{owner}/{repo}/pulls/{n}/comments/{id}/replies</c>
    /// endpoint when <paramref name="parentProviderCommentId"/> is a real
    /// numeric review-comment id; otherwise falls back to a top-level
    /// issue comment (same as <see cref="CommentOnPullRequestAsync"/>).
    /// Today's call sites mint <c>"pending:{guid}"</c> placeholder ids
    /// because <see cref="CommentOnPullRequestAsync"/> doesn't echo back
    /// the upstream id, so the fallback path is the default. When
    /// reviewer comments switch to the per-line review endpoint
    /// (<c>POST /pulls/{n}/comments</c> with a <c>commit_id</c>) and
    /// capture the response id, threaded replies will start working
    /// without further code changes.
    /// </summary>
    public async Task ReplyToReviewCommentAsync(string prId, string parentProviderCommentId, string body, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();

        // Real GitHub review-comment ids are numeric. Anything else
        // (empty, "pending:...", "local-...", etc.) means we don't have
        // an upstream id to reply against — fall back to a top-level
        // issue comment so the response is still visible.
        if (!long.TryParse(parentProviderCommentId, out var parentId))
        {
            await this.CommentOnPullRequestAsync(prId, body, ctx, ct);
            return;
        }

        var client = await this.NewClientAsync(ctx, ct);
        var (repo, num) = this.ResolvePrCoords(prId);
        var payload = JsonSerializer.Serialize(new { body });
        using var msg = new HttpRequestMessage(HttpMethod.Post,
            $"repos/{repo}/pulls/{num}/comments/{parentId}/replies")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        if (!resp.IsSuccessStatusCode)
        {
            // 404 = parent comment not found (e.g. it was an issue
            // comment, not a review comment, so the replies endpoint
            // doesn't apply). 422 = body invalid. Either way, fall back
            // so the response still lands somewhere visible.
            await this.CommentOnPullRequestAsync(prId, body, ctx, ct);
            return;
        }
    }

    public async Task<Pr> MergePullRequestAsync(string id, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();
        var client = await this.NewClientAsync(ctx, ct);
        var (repo, num) = this.ResolvePrCoords(id);

        // Skip the upfront state probe. With AutoMerge fanout across many
        // workstream PRs, the watcher fires every 15s and an extra GET per
        // PR per tick burns the GitHub 5000/hr rate limit. The PUT below
        // already 405s with "Pull Request is already merged" or
        // "...merge conflicts" body — that's enough signal without a probe.

        var (resp, body) = await this.PutMergeAsync(client, repo, num, ct);

        // A draft cannot be merged. When the caller's merge is the decision
        // itself (ProviderCallContext.MarkDraftReady), mark the PR ready and
        // try once more; any other refusal is left to the handling below.
        if (ctx.MarkDraftReady && IsDraftRefusal(resp, body))
        {
            await this.MarkReadyForReviewAsync(client, repo, num, resp, body, ct);
            (resp, body) = await this.PutMergeAsync(client, repo, num, ct);
        }

        // The body is kept for the throw — GitHub's 405 / 409 bodies carry the
        // actual reason (conflicts, failing required checks, branch
        // protection, draft state, disallowed merge_method, or
        // already-merged). Discarding them via bare EnsureSuccessStatusCode()
        // collapses every failure to a generic status-code line in the log.
        if (!resp.IsSuccessStatusCode)
        {
            // 405 + "already merged" wording → treat as success without
            // burning another GET probe (which is what blew the rate limit).
            if ((int)resp.StatusCode == 405
                && body.Contains("already merged", StringComparison.OrdinalIgnoreCase))
            {
                return new Pr(
                    Id: id, Col: "merged", Epic: repo, EpicColor: repo,
                    Workstream: string.Empty, Base: string.Empty, Branch: string.Empty,
                    Title: string.Empty, Author: new Agent("XX", "human", "unknown"),
                    Additions: 0, Deletions: 0, Files: 0, Commits: 0, Age: "—",
                    Build: null, Review: null, Conflicts: false, HumanGate: false);
            }
            throw new HttpRequestException(
                $"GitHub PUT pulls/{num}/merge → {(int)resp.StatusCode} {resp.ReasonPhrase}. Body: {body}",
                inner: null,
                statusCode: resp.StatusCode);
        }
        // Merge PUT succeeded. Return a stub with Col=merged without an
        // extra GET — PrSyncJob hydrates remaining fields on its next tick.
        return new Pr(
            Id: id, Col: "merged", Epic: repo, EpicColor: repo,
            Workstream: string.Empty, Base: string.Empty, Branch: string.Empty,
            Title: string.Empty, Author: new Agent("XX", "human", "unknown"),
            Additions: 0, Deletions: 0, Files: 0, Commits: 0, Age: "—",
            Build: null, Review: null, Conflicts: false, HumanGate: false);
    }

    /// <summary>
    /// Sends the squash-merge request and reads the answer's body, which on a
    /// refusal carries GitHub's reason.
    /// </summary>
    private async Task<(HttpResponseMessage Resp, string Body)> PutMergeAsync(
        HttpClient client, string repo, string num, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new { merge_method = "squash" });
        using var msg = new HttpRequestMessage(HttpMethod.Put, $"repos/{repo}/pulls/{num}/merge")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        var body = string.Empty;
        if (!resp.IsSuccessStatusCode)
        {
            try { body = await resp.Content.ReadAsStringAsync(ct); } catch { /* best-effort */ }
        }

        return (resp, body);
    }

    /// <summary>True for GitHub's refusal to merge a draft: 405 "Pull Request is still a draft".</summary>
    internal static bool IsDraftRefusal(HttpResponseMessage resp, string body) =>
        (int)resp.StatusCode == 405 && body.Contains("still a draft", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The GraphQL endpoint beside the REST base: <c>/graphql</c> on github.com,
    /// <c>/api/graphql</c> on GitHub Enterprise Server, whose REST base is <c>/api/v3</c>.
    /// </summary>
    internal static Uri GraphQlEndpoint(Uri restBase)
    {
        var path = restBase.AbsolutePath.TrimEnd('/');
        var root = path.EndsWith("/v3", StringComparison.OrdinalIgnoreCase) ? path[..^"/v3".Length] : path;
        return new UriBuilder(restBase) { Path = root + "/graphql", Query = string.Empty }.Uri;
    }

    /// <summary>
    /// Marks a draft PR ready for review. REST cannot do this, so it reads the
    /// PR's node id and sends GraphQL's <c>markPullRequestReadyForReview</c>.
    /// A failure throws the original merge refusal with the reason added, so
    /// the stall still says "still a draft" and why Forge could not change it.
    /// </summary>
    private async Task MarkReadyForReviewAsync(
        HttpClient client, string repo, string num, HttpResponseMessage refusal, string refusalBody, CancellationToken ct)
    {
        string? failure;
        try
        {
            failure = await this.TryMarkReadyForReviewAsync(client, repo, num, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            failure = ex.Message;
        }

        if (failure is null)
        {
            this.logger.LogInformation(
                "GitHub PR {Repo}#{Num} was a draft at merge; marked it ready for review.", repo, num);
            return;
        }

        throw new HttpRequestException(
            $"GitHub PUT pulls/{num}/merge → {(int)refusal.StatusCode} {refusal.ReasonPhrase}. Body: {refusalBody}. "
            + $"Forge could not mark the draft ready for review: {failure}",
            inner: null,
            statusCode: refusal.StatusCode);
    }

    /// <summary>Null when the PR is no longer a draft, otherwise why it still is.</summary>
    private async Task<string?> TryMarkReadyForReviewAsync(
        HttpClient client, string repo, string num, CancellationToken ct)
    {
        var prResp = await client.GetAsync($"repos/{repo}/pulls/{num}", ct);
        this.health.RecordResponse(prResp);
        if (!prResp.IsSuccessStatusCode)
        {
            return $"GET pulls/{num} → {(int)prResp.StatusCode} {prResp.ReasonPhrase}";
        }

        using var prDoc = JsonDocument.Parse(await prResp.Content.ReadAsStringAsync(ct));
        var nodeId = prDoc.RootElement.TryGetProperty("node_id", out var n) ? n.GetString() : null;
        if (string.IsNullOrEmpty(nodeId))
        {
            return $"GET pulls/{num} returned no node_id";
        }

        var payload = JsonSerializer.Serialize(new
        {
            query = "mutation($id:ID!){markPullRequestReadyForReview(input:{pullRequestId:$id}){pullRequest{isDraft}}}",
            variables = new { id = nodeId },
        });
        using var msg = new HttpRequestMessage(HttpMethod.Post, GraphQlEndpoint(client.BaseAddress!))
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            return $"POST graphql → {(int)resp.StatusCode} {resp.ReasonPhrase}. Body: {text}";
        }

        // GraphQL answers 200 with an "errors" array when the mutation is refused.
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("errors", out var errors))
        {
            return $"markPullRequestReadyForReview: {errors.GetRawText()}";
        }

        var stillDraft = doc.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("markPullRequestReadyForReview", out var result)
            && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("pullRequest", out var pr)
            && pr.ValueKind == JsonValueKind.Object
            && pr.TryGetProperty("isDraft", out var isDraft)
            && isDraft.ValueKind == JsonValueKind.True;
        return stillDraft ? "markPullRequestReadyForReview left the PR a draft" : null;
    }

    public async Task<BuildStatus?> TriggerBuildAsync(string branch, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();
        var client = this.NewClient(ctx);
        // `workflow_dispatch` requires a workflow filename — we POST to the
        // generic dispatches endpoint with branch ref. Without a configured
        // workflow we return a "queued" stub so callers see optimistic state.
        var payload = JsonSerializer.Serialize(new { @ref = branch });
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"repos/{this.options.Repo}/dispatches")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        if (!resp.IsSuccessStatusCode) return null;
        return new BuildStatus("queued", $"dispatch on {branch}", 0, null);
    }

    public async Task<BuildStatus?> CancelBuildAsync(string branch, ProviderCallContext ctx, CancellationToken ct = default)
    {
        this.RequireConfigured();
        var client = this.NewClient(ctx);
        // Find the most-recent in-progress run for the branch and cancel it.
        var listResp = await client.GetAsync(
            $"repos/{this.options.Repo}/actions/runs?branch={Uri.EscapeDataString(branch)}&status=in_progress&per_page=1", ct);
        this.health.RecordResponse(listResp);
        if (!listResp.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("workflow_runs", out var runs) || runs.GetArrayLength() == 0)
        {
            return new BuildStatus("queued", "no running build to cancel", 0, null);
        }
        var runId = runs[0].GetProperty("id").GetInt64();
        using var cancelMsg = new HttpRequestMessage(HttpMethod.Post,
            $"repos/{this.options.Repo}/actions/runs/{runId}/cancel");
        var cancelResp = await client.SendAsync(cancelMsg, ct);
        this.health.RecordResponse(cancelResp);
        cancelResp.EnsureSuccessStatusCode();
        return new BuildStatus("queued", $"cancel requested for run {runId}", 0, null);
    }

    private async Task PostReviewAsync(string id, string @event, string? body, ProviderCallContext ctx, CancellationToken ct)
    {
        this.RequireConfigured();
        var client = await this.NewClientAsync(ctx, ct);
        var (repo, num) = this.ResolvePrCoords(id);
        var payload = JsonSerializer.Serialize(new { body, @event });
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"repos/{repo}/pulls/{num}/reviews")
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };
        var resp = await client.SendAsync(msg, ct);
        this.health.RecordResponse(resp);
        resp.EnsureSuccessStatusCode();
    }

    private void RequireConfigured()
    {
        if (!this.IsConfigured)
        {
            throw new InvalidOperationException("GitHub provider is not configured (Forge:GitHub:Repo / Pat)");
        }
    }

    /// <summary>
    /// Resolves the `{owner}/{repo}` URL segment for a per-call PR. Prefers
    /// the per-request override (story-spawn flow passes RepoRow.GhOwner /
    /// GhRepo) and falls back to the global Forge:GitHub:Repo singleton.
    /// </summary>
    private string ScopedRepo(string? owner, string? name)
    {
        if (!string.IsNullOrWhiteSpace(owner) && !string.IsNullOrWhiteSpace(name))
        {
            return $"{owner}/{name}";
        }
        return this.options.Repo ?? string.Empty;
    }

    /// <summary>
    /// Parses a Forge PR id into the GitHub `{owner}/{repo}` + numeric id
    /// pair we need to build the API URL. Two id formats are accepted:
    /// <list type="bullet">
    ///   <item><c>PR owner/repo#42</c> — story-spawn flow encodes the repo
    ///     into the id at creation so subsequent merge/approve/comment
    ///     calls (which only receive the id) can route to the correct repo
    ///     instead of the global singleton.</item>
    ///   <item><c>PR #42</c> or <c>#42</c> — legacy single-repo flow; falls
    ///     back to <c>options.Repo</c>.</item>
    /// </list>
    /// </summary>
    private (string Repo, string Num) ResolvePrCoords(string id)
    {
        var trimmed = id.Replace("PR ", string.Empty, StringComparison.OrdinalIgnoreCase);
        var hashIdx = trimmed.IndexOf('#');
        if (hashIdx > 0)
        {
            var maybeRepo = trimmed[..hashIdx];
            // Owner/repo pattern: must have exactly one '/' and no whitespace.
            if (maybeRepo.Contains('/') && !maybeRepo.Any(char.IsWhiteSpace))
            {
                return (maybeRepo, trimmed[(hashIdx + 1)..]);
            }
        }
        var num = trimmed.TrimStart('#');
        return (this.options.Repo ?? string.Empty, num);
    }

    /// <summary>
    /// Rewrites a freshly-mapped <see cref="Pr"/> so its id encodes the
    /// scoped repo. Story-spawn flow stores this id as the DB row key and
    /// the orchestrator hands it back to merge/approve/comment — without
    /// the encoded repo we'd lose the routing target on the next call.
    /// </summary>
    private static Pr WithScopedId(Pr pr, string scopedRepo)
    {
        if (string.IsNullOrEmpty(scopedRepo) || pr.Id.Contains('/')) return pr;
        var num = pr.Id.Replace("PR ", string.Empty, StringComparison.OrdinalIgnoreCase).TrimStart('#');
        return pr with { Id = $"PR {scopedRepo}#{num}" };
    }

    private HttpClient NewClient(ProviderCallContext ctx)
    {
        // Per-call user PAT wins (e.g. write actions where the calling user's
        // token must be used for attribution). Otherwise the shared singleton
        // client carries whatever token NewClient() configured.
        var client = this.NewClient();
        if (!string.IsNullOrEmpty(ctx.UserPat))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", ctx.UserPat);
        }
        return client;
    }

    /// <summary>
    /// Async variant — falls back to the gh-CLI auth service when neither
    /// <see cref="ProviderCallContext.UserPat"/> nor <see cref="GitHubOptions.Pat"/>
    /// is set. The synchronous <see cref="NewClient(ProviderCallContext)"/>
    /// can't await the gh CLI, so write-side calls (PR create/merge/approve/
    /// comment) now go through this overload — without it the story-spawn
    /// orchestrator hits 401 against private repos when the operator authed
    /// via gh instead of dropping a PAT in config.
    /// </summary>
    private async Task<HttpClient> NewClientAsync(ProviderCallContext ctx, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(ctx.UserPat))
        {
            return this.NewClient(ctx.UserPat);
        }
        var token = await this.ResolveTokenAsync(ct);
        return this.NewClient(token);
    }

    private HttpClient NewClient(string? token = null)
    {
        var client = this.clientFactory.CreateClient(ClientName);
        if (client.BaseAddress is null)
        {
            var apiBase = string.IsNullOrWhiteSpace(this.options.ApiBase)
                ? "https://api.github.com"
                : this.options.ApiBase.TrimEnd('/');
            client.BaseAddress = new Uri(apiBase + "/");
        }
        var effective = token ?? this.options.Pat;
        if (!string.IsNullOrEmpty(effective))
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("token", effective);
        }
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        if (!client.DefaultRequestHeaders.UserAgent.Any())
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        }
        return client;
    }

    /// <summary>
    /// Builds a client with the resolved bearer token (PAT, then gh CLI
    /// fallback). Returns null when no token is available — callers that
    /// previously short-circuited on <see cref="IsConfigured"/> should
    /// short-circuit on this null.
    /// </summary>
    private async Task<HttpClient?> NewClientAsync(CancellationToken ct)
    {
        var token = await this.ResolveTokenAsync(ct);
        if (string.IsNullOrEmpty(token)) return null;
        return this.NewClient(token);
    }
}
