# -----------------------------------------------------------------------
# <copyright file="tool.rego" company="Microsoft Corp.">
#     Copyright (c) Microsoft Corp. All rights reserved.
# </copyright>
# -----------------------------------------------------------------------
#
# Forge tool-call policy. Forge sends one input per agent tool call and asks
# for data.forge.tool.decision. The rules that apply to the workstream are in
# the input, already resolved by Forge (product, story and workstream scopes),
# so this program holds no data of its own.
#
# input := {
#   "subject": {"product": "...", "spawn": "...", "workstream": "...", "role": "..."},
#   "action": {
#     "kind": "read" | "write" | "shell" | "tool" | "mcp",
#     "tool": "view",                 # agent tool name
#     "server": "github",             # MCP server, for kind "mcp"
#     "command": "git push origin",   # full shell text, for kind "shell"
#     "segments": ["git push origin"],# parsed shell command segments
#     "paths": [{"path": "secrets/key.txt", "in_worktree": true}]
#   },
#   "rules": [{"id": "...", "effect": "deny" | "allow", "action": "read" | ..., "match": ["glob or prefix"], "reason": "..."}]
# }
#
# Paths arrive normalized: forward slashes, lower case, worktree-relative when
# inside the worktree, absolute otherwise.
#
# Semantics: any matching deny rule denies, and its reason is returned. A path
# outside the worktree is denied unless an allow rule matches it. Everything
# else is allowed.
package forge.tool

paths := object.get(input.action, "paths", [])

segments := object.get(input.action, "segments", [])

# A rule matches the action it names. Read rules also match the paths a shell
# command may read, and write rules the paths it may write, so a deny on a
# path is not bypassed by switching from the file tool to the shell.
rule_applies(r) if r.action == input.action.kind

rule_applies(r) if {
  input.action.kind == "shell"
  r.action in {"read", "write"}
}

# A tool rule names the agent tool, whatever the action is.
rule_applies(r) if r.action == "tool"

matches(r) if {
  r.action in {"read", "write"}
  some p in paths
  some g in r.match
  glob.match(lower(g), ["/"], p.path)
}

matches(r) if {
  r.action == "tool"
  some g in r.match
  glob.match(lower(g), [], lower(input.action.tool))
}

matches(r) if {
  r.action == "mcp"
  some g in r.match
  glob.match(lower(g), [], lower(sprintf("%s/%s", [input.action.server, input.action.tool])))
}

matches(r) if {
  r.action == "shell"
  some s in segments
  some prefix in r.match
  startswith(lower(trim_space(s)), lower(trim_space(prefix)))
}

deny_rules contains r if {
  some r in input.rules
  r.effect == "deny"
  rule_applies(r)
  matches(r)
}

allowed_outside(p) if {
  some r in input.rules
  r.effect == "allow"
  r.action in {"read", "write"}
  rule_applies(r)
  some g in r.match
  glob.match(lower(g), ["/"], p.path)
}

outside contains p.path if {
  some p in paths
  not p.in_worktree
  not allowed_outside(p)
}

reasons contains r.reason if some r in deny_rules

reasons contains sprintf("outside the worktree: %s", [p]) if some p in outside

decision := {
  "allow": count(reasons) == 0,
  "reasons": sort([x | some x in reasons]),
  "rule_ids": sort([r.id | some r in deny_rules]),
}