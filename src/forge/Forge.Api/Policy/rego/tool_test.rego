# -----------------------------------------------------------------------
# <copyright file="tool_test.rego" company="Microsoft Corp.">
#     Copyright (c) Microsoft Corp. All rights reserved.
# </copyright>
# -----------------------------------------------------------------------
#
# Proves D2 (Forge tool-call policy). Run: opa test src/forge/Forge.Api/Policy/rego -v
package forge.tool_test

import data.forge.tool

secrets_rule := {"id": "r-secrets", "effect": "deny", "action": "read", "match": ["secrets/**", "**/.env"], "reason": "secrets are off limits"}

push_rule := {"id": "r-push", "effect": "deny", "action": "shell", "match": ["git push"], "reason": "agents do not push"}

pwsh_rule := {"id": "r-pwsh", "effect": "deny", "action": "tool", "match": ["powershell"], "reason": "no PowerShell tool"}

mcp_rule := {"id": "r-mcp", "effect": "deny", "action": "mcp", "match": ["github/delete_*"], "reason": "no deletes through GitHub MCP"}

sdk_docs := {"id": "r-docs", "effect": "allow", "action": "read", "match": ["c:/users/*/.nuget/packages/**"], "reason": "SDK docs may be read"}

read_of(p, inside) := {"kind": "read", "tool": "view", "paths": [{"path": p, "in_worktree": inside}]}

test_read_inside_worktree_is_allowed if {
  d := tool.decision with input as {"action": read_of("src/a.txt", true), "rules": [secrets_rule]}
  d.allow
  d.reasons == []
}

test_read_of_denied_path_is_denied_with_reason if {
  d := tool.decision with input as {"action": read_of("secrets/key.txt", true), "rules": [secrets_rule]}
  not d.allow
  d.reasons == ["secrets are off limits"]
  d.rule_ids == ["r-secrets"]
}

test_glob_crosses_directories if {
  d := tool.decision with input as {"action": read_of("src/app/.env", true), "rules": [secrets_rule]}
  not d.allow
}

test_rule_globs_are_case_insensitive if {
  rule := object.union(secrets_rule, {"match": ["Secrets/**"]})
  d := tool.decision with input as {"action": read_of("secrets/key.txt", true), "rules": [rule]}
  not d.allow
}

test_write_rule_does_not_block_a_read if {
  # A write rule does not block a read of the same path.
  rule := object.union(secrets_rule, {"action": "write"})
  d := tool.decision with input as {"action": read_of("secrets/key.txt", true), "rules": [rule]}
  d.allow
}

test_read_outside_worktree_is_denied_by_default if {
  d := tool.decision with input as {"action": read_of("c:/windows/system32/drivers/etc/hosts", false), "rules": []}
  not d.allow
  d.reasons == ["outside the worktree: c:/windows/system32/drivers/etc/hosts"]
}

test_allow_rule_opens_a_root_outside_worktree if {
  d := tool.decision with input as {"action": read_of("c:/users/me/.nuget/packages/x/lib/x.xml", false), "rules": [sdk_docs]}
  d.allow
}

test_deny_wins_over_allow if {
  rule := {"id": "r-nuget-secret", "effect": "deny", "action": "read", "match": ["**/secret.json"], "reason": "no secret files"}
  d := tool.decision with input as {"action": read_of("c:/users/me/.nuget/packages/x/secret.json", false), "rules": [sdk_docs, rule]}
  not d.allow
  d.rule_ids == ["r-nuget-secret"]
}

test_shell_prefix_is_denied if {
  action := {"kind": "shell", "tool": "powershell", "command": "git push origin main", "segments": ["git push origin main"], "paths": []}
  d := tool.decision with input as {"action": action, "rules": [push_rule]}
  not d.allow
  d.reasons == ["agents do not push"]
}

test_shell_prefix_checks_every_segment if {
  action := {"kind": "shell", "tool": "powershell", "command": "git status; git push", "segments": ["git status", " git push"], "paths": []}
  d := tool.decision with input as {"action": action, "rules": [push_rule]}
  not d.allow
}

test_other_shell_commands_are_allowed if {
  action := {"kind": "shell", "tool": "powershell", "command": "git status", "segments": ["git status"], "paths": []}
  d := tool.decision with input as {"action": action, "rules": [push_rule]}
  d.allow
}

test_shell_reading_denied_path_is_denied if {
  # The read rule also covers paths a shell command may touch.
  action := {"kind": "shell", "tool": "powershell", "command": "type secrets\\key.txt", "segments": ["type secrets\\key.txt"], "paths": [{"path": "secrets/key.txt", "in_worktree": true}]}
  d := tool.decision with input as {"action": action, "rules": [secrets_rule]}
  not d.allow
  d.rule_ids == ["r-secrets"]
}

test_tool_name_is_denied if {
  action := {"kind": "tool", "tool": "PowerShell", "paths": []}
  d := tool.decision with input as {"action": action, "rules": [pwsh_rule]}
  not d.allow
}

test_tool_rule_also_blocks_shell_through_that_tool if {
  action := {"kind": "shell", "tool": "powershell", "command": "dir", "segments": ["dir"], "paths": []}
  d := tool.decision with input as {"action": action, "rules": [pwsh_rule]}
  not d.allow
  d.rule_ids == ["r-pwsh"]
}

test_mcp_tool_glob_is_denied if {
  action := {"kind": "mcp", "server": "github", "tool": "delete_branch", "paths": []}
  d := tool.decision with input as {"action": action, "rules": [mcp_rule]}
  not d.allow
  d.reasons == ["no deletes through GitHub MCP"]
}

test_other_mcp_tool_is_allowed if {
  action := {"kind": "mcp", "server": "github", "tool": "get_issue", "paths": []}
  d := tool.decision with input as {"action": action, "rules": [mcp_rule]}
  d.allow
}

test_no_rules_inside_worktree_allows_everything if {
  d := tool.decision with input as {"action": {"kind": "write", "tool": "edit", "paths": [{"path": "src/a.cs", "in_worktree": true}]}, "rules": []}
  d.allow
}

test_multiple_denies_report_every_reason if {
  action := {"kind": "shell", "tool": "powershell", "command": "type secrets\\k.txt; git push", "segments": ["type secrets\\k.txt", "git push"], "paths": [{"path": "secrets/k.txt", "in_worktree": true}]}
  d := tool.decision with input as {"action": action, "rules": [secrets_rule, push_rule]}
  not d.allow
  d.reasons == ["agents do not push", "secrets are off limits"]
  d.rule_ids == ["r-push", "r-secrets"]
}