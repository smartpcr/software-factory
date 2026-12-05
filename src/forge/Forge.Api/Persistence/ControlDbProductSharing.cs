// -----------------------------------------------------------------------
// <copyright file="ControlDbProductSharing.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Finds the products whose data lives in the control DB (<c>forge.db</c>).
///
/// <para><see cref="ProductDbContextFactory"/> opens a product's own
/// <c>{slug}.db</c> only when that file exists and the Phase 73 split marker
/// is stamped; otherwise it binds the product to the control DB. The queue
/// worker then claims every open <c>task_queue</c> row in that file while it
/// drains that product, so rows in the control DB are live work, not orphans.
/// The boot self-heal uses this to avoid cancelling them (harness:DSH-M4
/// stage 8.8, queue row 60, 2026-12-05).</para>
/// </summary>
public static class ControlDbProductSharing
{
    /// <summary>
    /// Return the slugs that resolve to the control DB, using the same rule
    /// as <see cref="ProductDbContextFactory"/>.
    /// </summary>
    /// <param name="paths">DB path resolver.</param>
    /// <param name="productSlugs">Every product slug in the control DB.</param>
    /// <param name="splitApplied">Whether the Phase 73 split marker is stamped.</param>
    /// <returns>The sharing slugs, lower-cased and sorted; empty when every
    /// product has its own DB.</returns>
    public static IReadOnlyList<string> ProductsUsingControlDb(
        IForgeDbPaths paths,
        IEnumerable<string?> productSlugs,
        bool splitApplied)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(productSlugs);

        return productSlugs
            .Where(slug => !string.IsNullOrWhiteSpace(slug))
            .Select(slug => slug!.ToLowerInvariant())
            .Where(slug => !splitApplied || !paths.ProductDbExists(slug))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(slug => slug, StringComparer.Ordinal)
            .ToList();
    }
}