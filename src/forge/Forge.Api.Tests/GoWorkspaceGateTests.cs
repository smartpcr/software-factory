// -----------------------------------------------------------------------
// <copyright file="GoWorkspaceGateTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Collections.Generic;
using System.IO;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// Pure-logic lock-in for <see cref="GoWorkspaceGate"/> — the go.work
/// multi-module awareness that lets the gate run `go test ./...` inside
/// each workspace module instead of finding zero packages from the root
/// (the root cause that drove an agent to commit a fake
/// `tools/forge_gate_proxy` shim).
/// </summary>
public sealed class GoWorkspaceGateTests
{
    [Theory]
    [InlineData("go test ./...", true)]
    [InlineData("  go   build ./...", true)]
    [InlineData("GO test ./...", true)]
    [InlineData("dotnet test", false)]
    [InlineData("cargo test", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsGoCommand_detects_go_program(string? command, bool expected)
    {
        Assert.Equal(expected, GoWorkspaceGate.IsGoCommand(command));
    }

    [Fact]
    public void ParseUseDirectives_handles_block_form_with_comments()
    {
        var text =
            "// header comment\n" +
            "go 1.25.1\n" +
            "\n" +
            "use (\n" +
            "\t.                          // root module\n" +
            "\t./services/agent-memory\n" +
            "\t./services/clean-code\n" +
            ")\n";

        var dirs = GoWorkspaceGate.ParseUseDirectives(text);

        Assert.Equal(new[] { ".", "services/agent-memory", "services/clean-code" }, dirs);
    }

    [Fact]
    public void ParseUseDirectives_handles_single_line_form()
    {
        var dirs = GoWorkspaceGate.ParseUseDirectives("go 1.22\nuse ./services/clean-code\n");
        Assert.Equal(new[] { "services/clean-code" }, dirs);
    }

    [Fact]
    public void ParseUseDirectives_dedupes_and_canonicalises_root()
    {
        var dirs = GoWorkspaceGate.ParseUseDirectives("use (\n  ./\n  .\n)\n");
        Assert.Equal(new[] { "." }, dirs);
    }

    [Fact]
    public void SelectImpactedModules_attributes_file_to_longest_prefix()
    {
        var modules = new[] { ".", "services/agent-memory", "services/clean-code" };
        var changed = new[]
        {
            "services/clean-code/internal/cli/walk/walker.go",
            "README.md", // root-owned
        };

        var impacted = GoWorkspaceGate.SelectImpactedModules(modules, changed);

        // clean-code (specific) + "." (owns the root README) — NOT agent-memory.
        Assert.Contains("services/clean-code", impacted);
        Assert.Contains(".", impacted);
        Assert.DoesNotContain("services/agent-memory", impacted);
    }

    [Fact]
    public void SelectImpactedModules_scopes_to_only_the_touched_service()
    {
        var modules = new[] { ".", "services/agent-memory", "services/clean-code" };
        var changed = new[] { "services/clean-code/policy/rulepacks/decoupling/cycles.yaml" };

        var impacted = GoWorkspaceGate.SelectImpactedModules(modules, changed);

        // The whole point: a clean-code-only diff must NOT drag in
        // agent-memory's (pre-existing-broken) tests.
        Assert.Equal(new[] { "services/clean-code" }, impacted);
    }

    [Fact]
    public void SelectImpactedModules_empty_changes_returns_all()
    {
        var modules = new[] { ".", "services/clean-code" };
        Assert.Equal(modules, GoWorkspaceGate.SelectImpactedModules(modules, System.Array.Empty<string>()));
        Assert.Equal(modules, GoWorkspaceGate.SelectImpactedModules(modules, null));
    }

    [Theory]
    [InlineData("go test ./...", "go test ./...")]
    [InlineData("go test -count=1 ./services/clean-code/internal/cli/walk/... -run '^TestX$'",
                "go test -count=1 -run '^TestX$' ./...")]
    [InlineData("go test -count=1 services/clean-code/...", "go test -count=1 ./...")]
    [InlineData("go build ./...", "go build ./...")]
    [InlineData("go test all", "go test ./...")]
    public void ScopeCommandToModule_strips_package_spec_keeps_flags(string input, string expected)
    {
        Assert.Equal(expected, GoWorkspaceGate.ScopeCommandToModule(input));
    }

    [Fact]
    public void ScopeCommandToModule_passes_through_non_go_command()
    {
        Assert.Equal("dotnet test", GoWorkspaceGate.ScopeCommandToModule("dotnet test"));
    }

    [Fact]
    public void TryReadWorkspaceModules_null_without_go_work()
    {
        var dir = Directory.CreateTempSubdirectory("forge-gowork-none-");
        try
        {
            Assert.Null(GoWorkspaceGate.TryReadWorkspaceModules(dir.FullName));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void TryReadWorkspaceModules_returns_only_real_modules()
    {
        var root = Directory.CreateTempSubdirectory("forge-gowork-");
        try
        {
            // go.work references three modules but only two exist with a go.mod.
            File.WriteAllText(Path.Combine(root.FullName, "go.work"),
                "go 1.25.1\nuse (\n  .\n  ./services/clean-code\n  ./services/ghost\n)\n");
            File.WriteAllText(Path.Combine(root.FullName, "go.mod"), "module example\n\ngo 1.22\n");
            var svc = Directory.CreateDirectory(Path.Combine(root.FullName, "services", "clean-code"));
            File.WriteAllText(Path.Combine(svc.FullName, "go.mod"), "module example/clean-code\n\ngo 1.25.1\n");
            // services/ghost has no directory/go.mod → must be dropped.

            var modules = GoWorkspaceGate.TryReadWorkspaceModules(root.FullName);

            Assert.NotNull(modules);
            Assert.Equal(new[] { ".", "services/clean-code" }, modules!);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void FindUnlistedModules_finds_tool_modules_and_skips_testdata_and_hidden_dirs()
    {
        var root = Directory.CreateTempSubdirectory("forge-gowork-unlisted-");
        try
        {
            void Mod(string rel) =>
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root.FullName, rel)).FullName, "go.mod"), "module x\n");
            Mod("src/harness");
            Mod("tools/harness-gate");
            Mod("tools/harness-gate/testdata/seeded");
            Mod(".worktree/other/src/harness");
            Mod("web/node_modules/pkg");

            var unlisted = GoWorkspaceGate.FindUnlistedModules(root.FullName, new[] { "src/harness" });

            Assert.Equal(new[] { "tools/harness-gate" }, unlisted);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void SelectImpactedModules_with_unlisted_picks_the_tool_module_not_every_listed_one()
    {
        var listed = new[] { "src/go", "src/sdk", "src/harness" };
        var unlisted = new[] { "tools/harness-gate", "tools/hugo" };

        Assert.Equal(
            new[] { "tools/harness-gate" },
            GoWorkspaceGate.SelectImpactedModules(listed, unlisted, new[] { "tools/harness-gate/test/e2e/m4/x_test.go" }));
        Assert.Equal(
            new[] { "src/harness", "tools/harness-gate" },
            GoWorkspaceGate.SelectImpactedModules(listed, unlisted, new[] { "src/harness/a.go", "tools/harness-gate/b.go" }));

        // A change in no module keeps the old fallback: the listed modules.
        Assert.Equal(listed, GoWorkspaceGate.SelectImpactedModules(listed, unlisted, new[] { "docs/plan.yaml" }));
        Assert.Equal(listed, GoWorkspaceGate.SelectImpactedModules(listed, unlisted, null));
    }

    [Fact]
    public async System.Threading.Tasks.Task RunGoWorkspace_runs_an_unlisted_module_with_GOWORK_off_and_passes_a_tag_only_change()
    {
        var root = Directory.CreateTempSubdirectory("forge-gowork-run-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "go.work"), "go 1.22\n\nuse ./lib\n");
            var lib = Directory.CreateDirectory(Path.Combine(root.FullName, "lib"));
            File.WriteAllText(Path.Combine(lib.FullName, "go.mod"), "module example/lib\n\ngo 1.22\n");
            File.WriteAllText(Path.Combine(lib.FullName, "lib.go"), "package lib\n");
            var tool = Directory.CreateDirectory(Path.Combine(root.FullName, "tools", "gate"));
            File.WriteAllText(Path.Combine(tool.FullName, "go.mod"), "module example/gate\n\ngo 1.22\n");
            File.WriteAllText(Path.Combine(tool.FullName, "gate_test.go"),
                "package gate\n\nimport \"testing\"\n\nfunc TestGate(t *testing.T) {}\n");
            var e2e = Directory.CreateDirectory(Path.Combine(tool.FullName, "test", "e2e"));
            File.WriteAllText(Path.Combine(e2e.FullName, "e2e_test.go"),
                "//go:build e2e\n\npackage e2e\n\nimport \"testing\"\n\nfunc TestE2E(t *testing.T) { t.Fatal(\"must not run\") }\n");

            var listed = GoWorkspaceGate.TryReadWorkspaceModules(root.FullName)!;
            var unlisted = GoWorkspaceGate.FindUnlistedModules(root.FullName, listed);
            var all = new List<string>(listed);
            all.AddRange(unlisted);
            Assert.Equal(new[] { "tools/gate" }, unlisted);

            async System.Threading.Tasks.Task<Forge.Api.Services.Stories.StoryBuildResult> Run(string changed)
            {
                var changedFiles = new[] { changed };
                var modules = GoWorkspaceGate.SelectImpactedModules(listed, unlisted, changedFiles);
                var commands = new List<string>();
                foreach (var m in modules)
                {
                    commands.Add(GoWorkspaceGate.ScopeTestCommandToPackages("go test -count=1 ./...", m, all, changedFiles));
                }

                return await StoryBuildRunner.RunGoWorkspaceAsync(
                    root.FullName, modules, "go test -count=1 ./...", System.Threading.CancellationToken.None,
                    timeout: System.TimeSpan.FromMinutes(5), perModuleCommands: commands, unlistedModules: unlisted);
            }

            // The tool module's own test runs: in workspace mode Go would refuse it.
            var unit = await Run("tools/gate/gate_test.go");
            Assert.True(unit.Success, unit.ErrorSummary);

            // An e2e-only change: the package builds only under the e2e tag,
            // so the unit gate has nothing to test, which is not a failure.
            var tagOnly = await Run("tools/gate/test/e2e/e2e_test.go");
            Assert.True(tagOnly.Success, tagOnly.ErrorSummary);
        }
        finally { root.Delete(recursive: true); }
    }
}
