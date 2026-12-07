// -----------------------------------------------------------------------
// <copyright file="WorktreeContentTree.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// A git tree id for a worktree's current content: committed, staged,
/// unstaged and untracked (not ignored) files alike. Two snapshots tell the
/// qa-e2e evaluator exactly which files changed since its last verdict, so it
/// re-runs only the rows those files can affect.
/// <para>
/// The snapshot is written through a throwaway index (<c>GIT_INDEX_FILE</c>),
/// seeded from the worktree's real index so only changed files are hashed.
/// It never touches the real index, HEAD or the working tree, so it cannot
/// disturb an agent's staged work.
/// </para>
/// </summary>
public static class WorktreeContentTree
{
    /// <summary>
    /// Writes the worktree's current content as a git tree and returns its id,
    /// or null when git fails (the caller then treats every file as changed).
    /// </summary>
    /// <param name="worktree">The worktree root.</param>
    /// <param name="ct">Cancels the git calls.</param>
    public static async Task<string?> TreeAsync(string worktree, CancellationToken ct)
    {
        var tempIndex = Path.Combine(Path.GetTempPath(), $"forge-snapshot-{Guid.NewGuid():N}.index");
        try
        {
            var realIndex = await GitAsync(worktree, null, ct, "rev-parse", "--path-format=absolute", "--git-path", "index");
            if (realIndex.ExitCode == 0)
            {
                var path = realIndex.Stdout.Trim();
                if (File.Exists(path)) File.Copy(path, tempIndex, overwrite: true);
            }

            var add = await GitAsync(worktree, tempIndex, ct, "add", "-A", "--", ".");
            if (add.ExitCode != 0) return null;
            var tree = await GitAsync(worktree, tempIndex, ct, "write-tree");
            var id = tree.Stdout.Trim();
            return tree.ExitCode == 0 && id.Length > 0 ? id : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(tempIndex); }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// The paths that differ between two snapshots, or null when git fails.
    /// </summary>
    /// <param name="worktree">The worktree root.</param>
    /// <param name="fromTree">The earlier snapshot.</param>
    /// <param name="toTree">The later snapshot.</param>
    /// <param name="ct">Cancels the git call.</param>
    public static async Task<IReadOnlyList<string>?> ChangedAsync(
        string worktree, string fromTree, string toTree, CancellationToken ct)
    {
        try
        {
            var diff = await GitAsync(worktree, null, ct, "diff", "--name-only", "--no-renames", fromTree, toTree);
            if (diff.ExitCode != 0) return null;
            return diff.Stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => !p.StartsWith(".forge/", StringComparison.Ordinal))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The block Forge puts at the top of a qa-e2e evaluator brief: what
    /// changed since the evaluator's last verdict in this run.
    /// </summary>
    /// <param name="changed">The changed paths; null on the first verdict or when git failed.</param>
    /// <param name="firstVerdict">True when there is no earlier verdict in this run.</param>
    public static string EvaluatorHeader(IReadOnlyList<string>? changed, bool firstVerdict)
    {
        const int MaxPaths = 100;
        var sb = new StringBuilder("## Changed since your last verdict -- GROUND TRUTH (from Forge)\n\n");
        if (firstVerdict)
        {
            sb.Append("This is your first verdict in this run: run this stage's suite once.\n");
        }
        else if (changed is null)
        {
            sb.Append("Forge could not compare the worktree with your last verdict, so treat every row as changed.\n");
        }
        else if (changed.Count == 0)
        {
            sb.Append("No file changed since your last verdict. Re-run only the rows that failed in it.\n");
        }
        else
        {
            sb.Append(changed.Count).Append(" file(s) changed since your last verdict:\n\n");
            foreach (var p in changed.Take(MaxPaths))
            {
                sb.Append("- `").Append(p).Append("`\n");
            }

            if (changed.Count > MaxPaths)
            {
                sb.Append("- ... and ").Append(changed.Count - MaxPaths).Append(" more\n");
            }

            sb.Append("\nRe-run the rows these files can affect, plus the rows that failed in your last verdict; ")
                .Append("carry the other rows' results over.\n");
        }

        return sb.ToString();
    }

    private static async Task<(int ExitCode, string Stdout)> GitAsync(
        string cwd, string? indexFile, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (indexFile is not null) psi.Environment["GIT_INDEX_FILE"] = indexFile;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("git did not start");
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        await stderr;
        return (proc.ExitCode, await stdout);
    }
}