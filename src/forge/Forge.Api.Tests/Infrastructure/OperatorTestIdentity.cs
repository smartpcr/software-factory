namespace Forge.Api.Tests.Infrastructure;

using System.Net.Http.Json;
using System.Text.Json;
using Forge.Api.Auth;
using Forge.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Real host enrollment and cookie pairing against isolated fixture state. Headers never identify an operator.</summary>
public static class OperatorTestIdentity
{
    public static HttpClient AnonymousClient(this WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost:5180"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Origin", "http://localhost:5181");
        return client;
    }

    public static async Task EnrollAsync(this WebApplicationFactory<Program> app, string id, bool admin = false,
        string? productId = null, string role = "product-owner")
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        if (!await db.Users.AnyAsync(u => u.Id == id)) db.Users.Add(new UserRow { Id = id, DisplayName = id, Role = "human" });
        if (productId is not null)
        {
            var grant = await db.UserProductRoles.FindAsync(id, productId);
            if (grant is null) { grant = new UserProductRoleRow { UserId = id, ProductId = productId }; db.UserProductRoles.Add(grant); }
            grant.Role = role;
        }
        await db.SaveChangesAsync();
        app.Services.GetRequiredService<HostIdentityStore>().Enroll(id, admin);
    }

    public static async Task<HttpClient> PairedClientAsync(this WebApplicationFactory<Program> app, string id)
    {
        var client = app.AnonymousClient();
        await RefreshCsrfAsync(client);
        var challenge = app.Services.GetRequiredService<HostIdentityStore>().IssueBrowserChallenge(id);
        using var response = await client.PostAsJsonAsync("/api/operator/pair", new { challenge });
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await response.Content.ReadAsStringAsync());
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Remove(OperatorAuthentication.CsrfHeader);
        client.DefaultRequestHeaders.Add(OperatorAuthentication.CsrfHeader, json.GetProperty("token").GetString());
        return client;
    }

    public static async Task RefreshCsrfAsync(HttpClient client)
    {
        var json = await client.GetFromJsonAsync<JsonElement>("/api/operator/csrf");
        client.DefaultRequestHeaders.Remove(OperatorAuthentication.CsrfHeader);
        client.DefaultRequestHeaders.Add(OperatorAuthentication.CsrfHeader, json.GetProperty("token").GetString());
    }

    public static void Link(this WebApplicationFactory<Program> app, string id, string tenant = "123", string sender = "123")
    {
        var identities = app.Services.GetRequiredService<HostIdentityStore>();
        var token = identities.IssueLinkChallenge(id, "telegram", tenant, sender);
        if (identities.RedeemLinkChallenge(token, "telegram", tenant, sender) is null) throw new InvalidOperationException("Fixture link failed");
    }
    public static async Task SeedProductAsync(this WebApplicationFactory<Program> app, string product = "p")
    {
        using var scope = app.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        if (!await control.Products.AnyAsync(p => p.Id == product))
            control.Products.Add(new ProductRow { Id = product, Slug = product, Name = product });
        if (!await control.RepoRegistry.AnyAsync(r => r.Id == "repo-" + product))
            control.RepoRegistry.Add(new RepoRegistryRow { Id = "repo-" + product, ProductId = product, ProductSlug = product,
                RemoteUrl = "https://example.invalid/" + product, CloneRoot = Path.Combine(Path.GetTempPath(), "forge-fixture-" + product) });
        if (!await db.Repos.AnyAsync(r => r.Id == "repo-" + product))
            db.Repos.Add(new RepoRow { Id = "repo-" + product, ProductId = product, RemoteUrl = "https://example.invalid/" + product,
                CloneRoot = Path.Combine(Path.GetTempPath(), "forge-fixture-" + product) });
        await control.SaveChangesAsync();
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Seeds a work item in the default product's repo (<see cref="ForgeSeed.DefaultRepoId"/>)
    /// unless it exists. Per-item routes authorize the caller against the item's repo, so a
    /// test that addresses an item by id needs the item itself, not only its child rows.
    /// </summary>
    public static async Task SeedOwnedWorkItemAsync(this WebApplicationFactory<Program> app, string id, string type = "task")
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        if (await db.WorkItems.AnyAsync(w => w.Id == id)) return;
        db.WorkItems.Add(new WorkItemRow
        {
            Id = id, RepoId = ForgeSeed.DefaultRepoId, Type = type, Track = "dev", State = "active", Title = id,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Mirrors a product-DB repo into the control-DB repo registry, as attaching a repo
    /// through the API does. <c>/api/repos/{id}</c> routes resolve the owning product from
    /// the registry, so a repo seeded only in the product DB belongs to no product.
    /// </summary>
    public static RepoRow Registered(ControlDbContext control, string productSlug, RepoRow repo)
    {
        control.RepoRegistry.Add(new RepoRegistryRow
        {
            Id = repo.Id, ProductId = repo.ProductId, ProductSlug = productSlug, Kind = repo.Kind,
            RemoteUrl = repo.RemoteUrl, DisplayName = repo.DisplayName, CloneRoot = repo.CloneRoot,
            LastSyncAt = repo.LastSyncAt, LastSyncCursor = repo.LastSyncCursor,
            LastSyncStatus = repo.LastSyncStatus, LastSyncError = repo.LastSyncError,
        });
        return repo;
    }

    /// <summary>
    /// A product-DB repo in the default product with no clone root, so rows bound to it are
    /// owned by the signed-in test operator while git cleanup paths stay skipped.
    /// </summary>
    public static RepoRow OwnedRepo(string id) => new()
    {
        Id = id, ProductId = ForgeSeed.DefaultProductId, Kind = "local", DisplayName = id,
        RemoteUrl = $"https://example.invalid/{id}-{Guid.NewGuid():N}", DefaultBranch = "main", CloneRoot = string.Empty,
    };

    /// <summary>
    /// A signed-in client for an operator who is NOT the product owner: enrolled (not host
    /// admin), granted <paramref name="role"/> on <paramref name="productId"/>, paired through
    /// the real flow, with that product selected. For tests asserting that a non-owner caller
    /// is refused; <see cref="AnonymousClient"/> covers a caller with no session at all.
    /// </summary>
    public static async Task<HttpClient> NonOwnerClientAsync(this WebApplicationFactory<Program> app,
        string id = "non-owner", string role = "human", string productId = ForgeSeed.DefaultProductId)
    {
        await app.EnrollAsync(id, admin: false, productId: productId, role: role);
        var client = await app.PairedClientAsync(id);
        client.DefaultRequestHeaders.Add(ProductScope.HeaderName, productId);
        return client;
    }

    /// <summary>Seeds a standalone workstream in the default product's repo unless it exists.</summary>
    public static async Task SeedOwnedWorkstreamAsync(this WebApplicationFactory<Program> app, string id, string status = "active")
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        if (await db.Workstreams.AnyAsync(w => w.Id == id)) return;
        db.Workstreams.Add(new WorkstreamRow { Id = id, RepoId = ForgeSeed.DefaultRepoId, Name = id, Status = status });
        await db.SaveChangesAsync();
    }

    public static async Task<ForgeActor> ProviderActorAsync(this WebApplicationFactory<Program> app, string tenant = "123", string sender = "123")
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ForgeActorResolver>().FromProviderAsync("telegram", tenant, sender)
            ?? throw new InvalidOperationException("Fixture operator must be enrolled and linked explicitly.");
    }

}
