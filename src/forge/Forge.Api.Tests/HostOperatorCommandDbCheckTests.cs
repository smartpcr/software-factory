// -----------------------------------------------------------------------
// <copyright file="HostOperatorCommandDbCheckTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.IO;
using System.Threading.Tasks;
using Forge.Api.Auth;
using Microsoft.Data.Sqlite;
using Xunit;

/// <summary>
/// The operator CLI names the DB it opened when that DB is not a Forge
/// control DB, instead of failing with "no such table: users"
/// (run-forge-ui.ps1 sign-in, 2026-12-05).
/// </summary>
public sealed class HostOperatorCommandDbCheckTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "forge-hoc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(this.folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("open-browser", null)]
    [InlineData("pair", "user-1")]
    [InlineData("grant-role", "user-1")]
    public async Task Command_names_a_db_without_a_users_table(string action, string? userId)
    {
        var args = userId is null
            ? new[] { "--operator", action, "--db-folder", this.folder }
            : new[] { "--operator", action, "--user-id", userId, "--db-folder", this.folder };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => HostOperatorCommand.RunAsync(args));

        Assert.Contains(Path.Combine(this.folder, "forge.db"), ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--db-folder", ex.Message, StringComparison.Ordinal);
    }
}