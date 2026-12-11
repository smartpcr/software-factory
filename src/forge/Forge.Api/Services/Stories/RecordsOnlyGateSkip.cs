// -----------------------------------------------------------------------
// <copyright file="RecordsOnlyGateSkip.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Decides when an iteration's per-iteration gates can be skipped because
/// everything that changed since the last green gate chain is a record, not code:
/// lane evidence files and Forge's own scratch. The code those gates test is then
/// the code that last passed, so running them again only re-measures it.
/// <para>
/// Observed 2026-12-10 on harness:DSH-M5 stage 1.4: iterations 28 and 29 each
/// committed only lane run records (7b67c039, 44483add), and each still ran the
/// scoped <c>go test</c> over the branch's 64 changed files, 15 to 19 minutes
/// apiece, before the evaluator could look at them.
/// </para>
/// <para>
/// Any doubt runs the gates: no green chain yet in this run, a git error, a base
/// merge or any other code since that chain, or a path outside the record globs.
/// </para>
/// </summary>
public static class RecordsOnlyGateSkip
{
    /// <summary>The record paths when <c>Forge:Gates:RecordsOnlyPaths</c> names none.</summary>
    public static readonly IReadOnlyList<string> DefaultGlobs = new[] { "**/evidence/**", ".forge/**" };

    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Compiles path globs: <c>**</c> spans directories, <c>*</c> and <c>?</c> stay within one.</summary>
    public static IReadOnlyList<Regex> Compile(IEnumerable<string> globs) =>
        globs.Where(g => !string.IsNullOrWhiteSpace(g)).Select(ToRegex).ToList();

    /// <summary>True when <paramref name="path"/> (repository-relative, either slash) matches a record glob.</summary>
    public static bool IsRecord(string path, IReadOnlyList<Regex> globs)
    {
        var p = path.Replace('\\', '/').TrimStart('/');
        return globs.Any(g => g.IsMatch(p));
    }

    /// <summary>
    /// The paths changed in <paramref name="workspace"/> since <paramref name="greenSha"/>
    /// (committed since that commit, plus anything uncommitted) when every one is a
    /// record; null when the gates must run.
    /// </summary>
    public static async Task<IReadOnlyList<string>?> RecordsOnlySinceAsync(
        string workspace, string? greenSha, IReadOnlyList<Regex> globs, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(greenSha) || globs.Count == 0) return null;

        var committed = await GitAsync(workspace, ct, "diff", "--name-only", "--no-renames", greenSha, "HEAD");
        var uncommitted = await GitAsync(workspace, ct, "status", "--porcelain", "-uall");
        if (committed is null || uncommitted is null) return null;

        var paths = committed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(uncommitted.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.Length > 3)
                .Select(l => l[3..].Trim().Trim('"')))
            .Select(p => p.Contains(" -> ", StringComparison.Ordinal) ? p[(p.IndexOf(" -> ", StringComparison.Ordinal) + 4)..] : p)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (paths.Count == 0) return null;
        return paths.All(p => IsRecord(p, globs)) ? paths : null;
    }

    /// <summary>The commit <c>HEAD</c> names in <paramref name="workspace"/>, or null when git cannot say.</summary>
    public static async Task<string?> HeadShaAsync(string workspace, CancellationToken ct)
    {
        var sha = (await GitAsync(workspace, ct, "rev-parse", "HEAD"))?.Trim();
        return string.IsNullOrEmpty(sha) ? null : sha;
    }

    private static Regex ToRegex(string glob)
    {
        var g = glob.Replace('\\', '/').TrimStart('/');
        var sb = new StringBuilder("^");
        for (var i = 0; i < g.Length; i++)
        {
            var c = g[i];
            if (c == '*' && i + 1 < g.Length && g[i + 1] == '*')
            {
                var slash = i + 2 < g.Length && g[i + 2] == '/';
                sb.Append(slash ? "(?:.*/)?" : ".*");
                i += slash ? 2 : 1;
            }
            else if (c == '*')
            {
                sb.Append("[^/]*");
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        return new Regex(sb.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }

    private static async Task<string?> GitAsync(string workspace, CancellationToken ct, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = workspace,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("core.quotepath=false");
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(GitTimeout);
            var output = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = proc.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }

            return proc.ExitCode == 0 ? await output : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}