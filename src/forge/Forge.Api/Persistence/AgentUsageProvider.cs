// -----------------------------------------------------------------------
// <copyright file="AgentUsageProvider.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Persistence;

/// <summary>
/// Phase 110 — the value written to <see cref="AgentUsageRow.Provider"/>.
/// One place decides it so every ledger writer agrees: the lower-cased agent
/// backend (<c>copilot</c>, <c>claude</c>), except the <c>local-stub</c>
/// model, which bypasses every backend and is recorded as <c>local</c>.
/// </summary>
public static class AgentUsageProvider
{
    public const string Local = "local";

    public static string Normalize(string? model, string? backend)
    {
        if (string.Equals(model, "local-stub", StringComparison.OrdinalIgnoreCase))
        {
            return Local;
        }

        return string.IsNullOrWhiteSpace(backend) ? string.Empty : backend.Trim().ToLowerInvariant();
    }
}
