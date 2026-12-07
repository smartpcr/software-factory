# Forge agent tool-call policy: design

**Status (2026-12-03):** design written. Two deliverables are built and pass local checks, uncommitted: [D2](tool-policy-implementation-plan.md#d2-rego-program-and-tests) (the Rego program) and [D13](tool-policy-implementation-plan.md#d13-bundled-opa) (bundled OPA). Nothing is enforced yet, and no lab acceptance has run. Per-deliverable status is in the [implementation plan](tool-policy-implementation-plan.md#0-status).
**Implementation plan:** [tool-policy-implementation-plan.md](tool-policy-implementation-plan.md)
**Related:** [Rego v2 engine in C# with web policy designer](#9-relationship-to-the-c-rego-v2-engine) (separate project, Dec 3, 2026).
**Baseline examined:** `4f0751a4`.

---

## 1. What we want to achieve (A)

### The problem

Forge runs AI agents (generator, evaluator, reviewer, architect) that read files, run shell commands and call tools inside a repository worktree. Operators can attach **rules** and **policies** to a product or a story, but today those only add text to the agent's prompt. The agent is asked to follow them, and nothing stops it if it doesn't:

- Rules reach the agent only as a "STANDING RULES" prompt block (`Services/Stories/CrewStoryArtifactStrategy.cs:728-747`).
- Every agent session approves every tool call: `OnPermissionRequest = PermissionHandler.ApproveAll` (`Agents/AgentRunnerDispatcher.cs:151,180`) and `copilot --yolo` (`Agents/AgentRunnerOptions.cs:113`).
- The existing guards look after the fact. The off-task guard (`Services/Stories/WorkstreamScopeGuard.cs`), for example, compares edits and `git diff` once an iteration has finished.

So an agent can read a secrets file, push a branch, or call a destructive MCP tool even when a policy says not to, and Forge only finds out afterwards, if at all.

### Who this is for

- **Operators** who decide what agents may touch on a product or story.
- **Reviewers** who need to see what an agent was prevented from doing, and why.
- **Engineers** maintaining Forge's agent runtime and the policy program.

### Desired behaviour

Before an agent's tool call runs, Forge asks a policy engine whether it is allowed. If it is not, the call is blocked, the agent is told which rule blocked it and why, and the block is recorded for the operator. Operators edit these rules where they already manage policies, and can turn the whole mechanism off with one switch.

### Outcomes

| ID | Outcome (observable) | Built by | Proved by |
|---|---|---|---|
| <a id="o1"></a>O1 | A file read or write made through an agent tool is denied when a rule that applies to the workstream denies that path, and the agent sees the rule's reason. | D2, D5, D6, D7 | U1, U2, U4, [E1](tool-policy-implementation-plan.md#e1), [E2](tool-policy-implementation-plan.md#e2) |
| <a id="o2"></a>O2 | A tool call, MCP call or shell command prefix is denied when a rule that applies denies it. | D2, D5, D6, D7 | U1, U2, U4, [E3](tool-policy-implementation-plan.md#e3) |
| <a id="o3"></a>O3 | Rules use today's scoping (product, story, single workstream, per-rule story choice), so a workstream is limited by exactly the rules its Policies tab shows. | D7 | U5, [E4](tool-policy-implementation-plan.md#e4) |
| <a id="o4"></a>O4 | Every denial and every engine gap is recorded and visible in the workstream's transcript and Policies tab. An audit mode records "would deny" without blocking. | D6, D7, D8 | U4, U6, [E1](tool-policy-implementation-plan.md#e1), [E1a](tool-policy-implementation-plan.md#e1a) |
| <a id="o5"></a>O5 | While the engine is on, if it cannot answer (OPA down, timeout, bad policy), the call is denied with "policy engine unavailable". It never silently allows. | D3, D4 | U3, [E5](tool-policy-implementation-plan.md#e5) |
| <a id="o6"></a>O6 | (P2) A shell command cannot read a denied path even through an interpreter, because the OS sandbox blocks it. | D9 | [E6](tool-policy-implementation-plan.md#e6) |
| <a id="o7"></a>O7 | An operator can turn the whole policy engine off with one switch, at runtime, without restarting Forge. | D11 | U7, [E7](tool-policy-implementation-plan.md#e7) |
| <a id="o8"></a>O8 | With the switch off, everything works exactly as before: no OPA process, no hooks, no denials, no decision rows. Forge builds, boots and runs agents even when OPA could not be downloaded. | D11, D13 | U7, U8, [E8](tool-policy-implementation-plan.md#e8) |
| <a id="o9"></a>O9 | An operator in Claude Code can evaluate, test and format policies through an MCP endpoint hosted by Forge.Api, using exactly the OPA binary and policy files that Forge enforces, with nothing read from folders outside Forge. | D12, D13 | U9, [E9](tool-policy-implementation-plan.md#e9) |

### Scope

In scope:
- agent sessions run through the GitHub Copilot SDK, which is Forge's default and only allowed backend (`Configuration/ForgeBackendPolicy.cs:72-76`);
- file read and write, shell, built-in tools and MCP tools;
- rules as data, edited on the Policies page;
- the bundled OPA binary;
- an MCP endpoint for writing policies.

Non-goals, for now:
- Raw Rego written by operators. Only the fixed program ships.
- The Claude CLI backend (D10, deferred until that backend is allowed).
- Network egress policy.
- Policies for HTTP API callers. Forge's own operator authorization is unchanged.
- The C# Rego engine and web designer, a separate project; see [§9](#9-relationship-to-the-c-rego-v2-engine).

---

## 2. Vocabulary

These terms are used throughout both documents.

| Term | Meaning | Why it exists |
|---|---|---|
| **Tool call** | One action an agent asks its runtime to take: view a file, edit a file, run a shell command, call an MCP tool. | The unit a policy decides on. |
| **Hook** | A function the Copilot SDK calls *before* a tool call runs (`SessionHooks.OnPreToolUse`, `OnPreMcpToolCall`). It answers allow or deny, with a reason. | The **enforcement point**: the only place a call can be stopped before it happens. |
| **Policy engine** | The component that answers "is this call allowed?". Here, OPA running the Forge Rego program. | The **decision point**. Kept separate from the hook so it can be tested and replaced. |
| **OPA** | Open Policy Agent, a CNCF project. It evaluates policies written in the Rego language. | A standard, testable policy engine (see [K2](#k2)). |
| **Rego program** | `Policy/rego/tool.rego`: the fixed logic that turns *an action plus the applicable rules* into a decision. | Operators don't write it; they write rules (data) that it reads. |
| **Rule** | An existing Forge catalog rule (`catalog_rules`). It may now carry an **enforcement spec**. | Rules are already scoped and shown per workstream, so enforcement reuses that. |
| **Enforcement spec** | A rule's machine-readable part: effect (deny/allow), action kind (read/write/shell/tool/mcp), patterns, reason. | Rules without one stay prompt-only; rules with one are also enforced. |
| **Policy, scope, story choice** | Existing Forge concepts. A policy groups rules; it is applied to a product or a story; a single rule can be picked for or left out of a story. | They decide *which* rules apply to a workstream ([O3](#o3)). |
| **Subject** | Who is asking: product, story spawn, workstream, agent role. | Lets the same rule set apply differently by scope, and lets denials name their source. |
| **Decision** | `{allow, reasons, rule_ids}` returned by the engine for one call. | What the hook enforces and what is recorded. |
| **Decision record** | A row in `tool_policy_decisions`, plus a `task.policy-deny` transcript event. | The audit trail operators and reviewers read ([O4](#o4)). |
| **Engine gap** | A call for which the engine gave no answer: down, timed out or erroring. | Distinguished from a deny-by-rule, so outages are visible ([O5](#o5)). |
| **Mode** (per product) | `off`, `audit` or `enforce`. In audit mode a would-be denial is recorded but the call is allowed. | Safe rollout: find false denials before blocking. |
| **Global switch** | One host-wide on/off for the whole policy engine. | A single way to remove every effect of this feature ([O7](#o7), [O8](#o8)). |
| **Worktree** | The per-workstream checkout the agent runs in (`{cloneRoot}\.worktree\...`). | Paths inside it are allowed by default; paths outside are denied by default. |

How the parts relate:

```
 Agent (Copilot runtime)                         Forge.Api
 ───────────────────────                         ─────────────────────────────────────────────
 wants to call view("secrets/key.txt")
        │  pre-tool hook (in-process callback)
        ▼
                                  ToolPolicyHook ── global switch off? ──► allow, nothing recorded
                                        │ on
                                        ▼
                                  ToolActionNormalizer  → {kind: read, paths: [secrets/key.txt, in worktree]}
                                        │
                                  RuleCatalogResolver   → rules that apply to this workstream (enforcement specs)
                                        │
                                  IToolPolicyEngine ──HTTP──► opa.exe (bundled, loopback) runs tool.rego
                                        │                         └─► {allow:false, reasons:["secrets are off limits"]}
                                        ▼
                                  mode = enforce → deny + reason to agent;  audit → allow
                                  record decision → tool_policy_decisions + task.policy-deny event
```

---

## 3. How a tool call is decided

**Worked example.** A story has the policy "Protect secrets" applied. It holds a rule with the enforcement spec `deny read secrets/**, **/.env — "secrets are off limits"`. The generator agent tries to `view secrets/key.txt`.

1. The Copilot runtime calls Forge's pre-tool hook with the tool name `view`, its arguments and the working directory.
2. The hook checks the global switch. It is on, so the hook continues.
3. The normalizer turns the call into an **action**:
   - kind `read`, tool `view`;
   - one path, resolved to its canonical form inside the worktree and written as `secrets/key.txt`, lower case, forward slashes.
4. The hook already holds the rules that apply to this workstream. They were resolved once when the session started, by the same resolver that fills the Policies tab, and refreshed when rules change.
5. The engine sends `{subject, action, rules}` to OPA, which answers `{allow: false, reasons: ["secrets are off limits"], rule_ids: ["…"]}`.
6. The product's mode is `enforce`, so the hook returns `deny` with the reason "Blocked by Forge policy: secrets are off limits". The model sees this as the tool's result and can choose another approach.
7. Forge writes a decision record and emits a `task.policy-deny` transcript event naming the rule.

**Default answers.** The program applies these in order:
- Any matching **deny** rule denies, and every matching reason is returned. Deny wins over allow.
- A path **outside the worktree** is denied unless an **allow** rule matches it. This lets an operator open, say, the NuGet package cache for SDK docs.
- Everything else is allowed. Inside its own worktree an agent works as it does today.

**Shell commands.** The runtime parses each shell command into segments (for example `git status`, then `git push`) and the paths it may touch.
- A shell-prefix rule is checked against every segment.
- Read and write rules are also checked against those paths, so switching from the `view` tool to `type secrets\key.txt` does not get round a read rule.
- A tool rule naming `powershell` blocks every shell call made through that tool.

The parsing is best effort. A command such as `python -c "open('secrets/key.txt')"` hides its path from the parser. Only the OS sandbox ([O6](#o6), [K9](#k9)) closes that gap.

**Failure, retry and recovery.**

| Situation | What happens | Recorded as |
|---|---|---|
| Global switch off | Allowed without asking OPA. No hook is attached to new sessions at all. | Nothing |
| Product mode `off` | Allowed without asking OPA. | Nothing |
| OPA answers deny, mode `audit` | Allowed. | Decision record `would-deny` |
| OPA answers deny, mode `enforce` | Denied with reasons. | Decision record `deny` and transcript event |
| OPA down, times out (500 ms) or errors | Denied with "policy engine unavailable" (fail closed, [K3](#k3)). The supervisor restarts OPA with backoff, and the next call is decided normally once OPA is healthy. | Decision record `gap` and transcript event |
| Rules cannot be resolved (DB error) | Treated like an engine gap: denied in `enforce`, allowed in `audit`, recorded either way. | `gap` |
| OPA binary missing (download failed) | Forge boots normally. The Settings health line shows "OPA not bundled". Only products in `enforce` mode are affected, and they fail closed. | `gap` |

A denial is not retried by Forge. The agent receives the reason and decides what to do next, as it would with any failed tool. Nothing the policy engine does creates, changes or deletes repository content, so there is nothing to roll back. The policy feature owns two things: the OPA child process, which the supervisor stops on switch-off and shutdown, and the decision rows, which are kept as evidence.

---

## 4. Design decisions (B)

Each decision states the choice, why it is needed, the tradeoff, the outcome it supports and how it is verified.

<a id="k1"></a>**K1. Enforce in-process through Copilot SDK hooks.**
- **Choice.** Set `SessionConfigBase.Hooks` with `OnPreToolUse` and `OnPreMcpToolCall` where Forge creates each session (`AgentRunnerDispatcher.CreateCopilotSessionConfigs`, `:133-198`), on both the new-session and resume configs. The permission callback (`OnPermissionRequest`) moves off `ApproveAll` only as a secondary check, because its decision type `GitHub.Copilot.Rpc.PermissionDecision` is marked evaluation-only in SDK 1.0.34 (compiler diagnostic `GHCP001`).
- **Why.** The hook runs before the call, in Forge's own process. It already knows the product, story and workstream, so no external script and no lookup from session to workstream are needed. A deny comes with a reason the model sees.
- **Tradeoff.** It covers only the Copilot backend; other backends need their own hook (D10). Whether hooks fire under `--yolo`, and exactly which arguments each tool sends, is unverified until the S0 spike.
- **Outcomes:** O1, O2.
- **Verified by:** U4 (the session config carries the hooks, and the hook calls the engine with the right subject), E1–E3.

<a id="k2"></a>**K2. OPA decides, running as a local server owned by Forge.Api.**
- **Choice.** Forge.Api starts the bundled `opa.exe run --server`, bound to `127.0.0.1` on a free port, with the working directory set to its output folder and the policy loaded from `Policy/rego`. It asks `POST /v1/data/forge/tool/decision`. The resolved rules travel **in the input**; OPA holds only the fixed program.
- **Why.** OPA is a CNCF standard with `opa test`, decision semantics that can be reviewed, and a path to raw Rego later. A running server answers in about a millisecond, while one `opa eval` process costs about 400 ms on Windows (measured, §10). Because rules are sent in the input, there is no data to keep in sync and no rule can go stale inside OPA.
- **Tradeoff.** It adds an extra child process to supervise. A C# evaluator could apply the same data rules with no process, so the engine sits behind an interface ([K3](#k3)) and the C# Rego engine can replace OPA later ([§9](#9-relationship-to-the-c-rego-v2-engine)). Absolute Windows paths can't be passed to OPA, because it reads `C:\...` as `prefix:path`; hence the working directory and relative paths.
- **Outcomes:** O1, O2, O5.
- **Verified by:** U1 (`opa test`), U3 (engine against a real `opa.exe`), E1–E5.

<a id="k3"></a>**K3. An engine interface that denies when it can't answer.**
- **Choice.** `IToolPolicyEngine.DecideAsync(subject, action, rules)` → `Decision | Gap`. The OPA implementation applies a 500 ms timeout per call and a short per-session cache of identical actions. The hook turns `Gap` into deny in `enforce` mode.
- **Why.** You chose fail closed: an outage must not quietly disable protection. The interface also keeps the hook independent of OPA, so tests can use a fake and the C# engine can be swapped in.
- **Tradeoff.** An OPA outage stalls agents in `enforce` products until OPA is restarted. The supervisor and the global switch ([K10](#k10)) limit the impact.
- **Outcome:** O5.
- **Verified by:** U3 (kill OPA, expect a gap), E5.

<a id="k4"></a>**K4. Enforcement specs live on existing rules.**
- **Choice.** Add a nullable `EnforcementJson` to `catalog_rules`, holding a list of `{effect, action, match[], reason}`. A rule with a spec is enforced **and** still rendered into the prompt, so the agent knows the rule in advance and rarely trips it. `RuleCatalogResolver.Resolve` (`Services/Rules/RuleCatalog.cs:213`) also returns the specs.
- **Why.** Reusing rules gives policy grouping, product and story scopes, per-workstream overrides and story choices for free, so the Policies tab already shows exactly what applies ([O3](#o3)).
- **Tradeoff.** The spec language is deliberately small (globs, prefixes, names). Anything more needs raw Rego, which is out of scope.
- **Outcome:** O3.
- **Verified by:** U5, E4.

<a id="k5"></a>**K5. Deny wins; the worktree is open and outside it is closed.**
- **Choice.** Any matching deny denies. A path outside the worktree is denied unless an allow rule matches it. Everything else is allowed. A baseline policy "Protect secrets" (`**/.env`, `**/*.pfx`, `**/*.pem`, `**/id_rsa*`) is seeded **disabled**.
- **Why.** These semantics are predictable, every denial names its rule, and agents keep working inside their worktree as they do today.
- **Tradeoff.** Denying outside the worktree by default may block reads agents do today, such as SDK docs or a global config. Audit mode ([K7](#k7)) surfaces these before enforcement.
- **Outcome:** O1.
- **Verified by:** U1 (`test_read_outside_worktree_is_denied_by_default`, `test_allow_rule_opens_a_root_outside_worktree`, `test_deny_wins_over_allow`).

<a id="k6"></a>**K6. Normalize every action before deciding.**
- **Choice.** `ToolActionNormalizer` turns paths into canonical absolute paths (the SDK's `ResolvedPath` when present, symlinks resolved, 8.3 short names expanded). Each path is then compared case-insensitively and expressed relative to the worktree (forward slashes, lower case) when inside it, absolute otherwise. Shell requests contribute `CommandSegments` and `PossiblePaths`. The path-escape logic is reused from `AgentToolHost.ResolveInsideRoot` (`Agents/AgentToolHost.cs:136-170`).
- **Why.** A rule must not be bypassed by spelling the same file differently (`..\`, `SECRETS\Key.TXT`, a short name or a symlink).
- **Tradeoff.** It depends on the argument shapes the S0 spike captures, and each new tool's arguments need a mapping. An unknown tool is still decided by tool name, with no paths.
- **Outcomes:** O1, O2.
- **Verified by:** U2.

<a id="k7"></a>**K7. Per-product mode: off, audit or enforce.**
- **Choice.** A product setting, defaulting to `off`. A product can be switched to `enforce` only after its audit run has been reviewed.
- **Why.** It lets you find false denials on real work before anything is blocked.
- **Tradeoff.** Audit mode protects nothing; it only reports.
- **Outcome:** O4.
- **Verified by:** U6, E1a.

<a id="k8"></a>**K8. Decision records sit beside the transcript.**
- **Choice.** A new product-DB table `tool_policy_decisions` stores time, subject, tool, action kind, normalized target, outcome (`deny`, `would-deny`, `gap`), rule ids, reasons, engine latency and the engine version. Denials and gaps are always written; allows are counted per session, not written per call. Each denial or gap is also emitted through `TaskChannel` as `task.policy-deny`, the same channel tool calls already use (`TaskChannel.cs:98-171`).
- **Why.** Reviewers see blocks in the same transcript as the agent's tool calls. The existing `forge_actions` audit only records HTTP writes.
- **Tradeoff.** Allow decisions are not individually auditable, to avoid one row per tool call.
- **Outcome:** O4.
- **Verified by:** U6, E1.

<a id="k9"></a>**K9. The shell guarantee comes from the OS sandbox.**
- **Choice.** Generate the Copilot runtime's sandbox filesystem policy (`deniedPaths` / `readonlyPaths`, the `SandboxControl.Filesystem` types in SDK 1.0.34) from the same deny rules, per session.
- **Why.** A hook sees command text, not the files a process opens. Only the OS can stop `python -c "open(...)"`.
- **Tradeoff.** Whether that sandbox can be configured from the SDK on Windows is unverified, so this is gated on S0 and is P2.
- **Outcome:** O6.
- **Verified by:** E6.

<a id="k10"></a>**K10. One global switch removes the whole feature.**
- **Choice.** `Forge:Policy:Enabled` (default `false`) sets the boot value. A runtime override, stored in the control DB and changed from Settings → Policy engine, is audited in `forge_actions`. While the switch is off:
  - the supervisor stops `opa.exe`;
  - new sessions get **no** hooks and keep today's `ApproveAll`;
  - hooks already attached to live sessions check the switch on every call and allow without contacting OPA;
  - no decision rows are written;
  - the Policies UI shows "Policy engine off".

  Turning it on takes effect at the next tool call, with no restart.
- **Why.** You asked to be able to turn everything off and have everything still work. Off is an operator choice, not a failure, so fail closed does not apply.
- **Tradeoff.** A session created while the switch was off stays unhooked until it ends. That is acceptable, because turning the switch on is a deliberate act and the next session is hooked.
- **Outcomes:** O7, O8.
- **Verified by:** U7, E7, E8.

<a id="k11"></a>**K11. OPA is bundled by the build, checksum-pinned and optional.**
- **Choice.** The `ForgeFetchOpa` target in `Forge.Api.csproj` runs on every build:
  - It hashes the cached `obj\tools\opa\<version>\opa.exe` and skips the download only when the file exists and its SHA-256 matches the pin.
  - Otherwise it deletes the file, downloads `opa_windows_amd64.exe`, verifies it, then copies it to `$(OutDir)tools\opa\opa.exe` and the policy to `$(OutDir)Policy\rego\`.
  - A failed download or checksum is a warning (`FORGEOPA001` / `FORGEOPA002`), never an error.
  - `-p:ForgeSkipOpaDownload=true` opts out.
- **Why.** You asked for an automatic download into the output folder, skipped when the file exists and matches. Keeping it inside the project removes any dependency on a tools folder. The pin stops a changed binary from being used silently.
- **Tradeoff.** The first build needs network access to GitHub releases.
- **Outcomes:** O8, O9.
- **Verified by:** U8, and the build checks recorded in §10.

<a id="k12"></a>**K12. Pin OPA 1.23.0 and keep the program valid as both Rego v1 and v2.**
- **Choice.** Bundle OPA **1.23.0** (sha256 `ceac79fc…aaf1c`), the same release the C# engine plan pins as its reference. `tool.rego` avoids constructs whose meaning differs between v1 and v2 (`not` over composite expressions), so it evaluates the same under either. A v2 run of the test suite is part of U1.
- **Why.** One binary serves as Forge's engine now and as the oracle the C# engine is compared against later. A program that is the same under both versions keeps that swap simple.
- **Tradeoff.** The program cannot yet use `and`/`or`. It doesn't need them.
- **Outcome:** O1, and the future swap ([§9](#9-relationship-to-the-c-rego-v2-engine)).
- **Verified by:** U1, run under both language versions (results in §10).

<a id="k13"></a>**K13. The policy MCP endpoint is hosted by Forge.Api, is read-only, and uses only Forge's own files.**
- **Choice.** Forge.Api maps an MCP endpoint at `/mcp/policy` (`ModelContextProtocol.AspNetCore`). It accepts loopback only, with a per-host bearer token stored DPAPI-protected in Forge's control data and shown once in Settings. The endpoint is outside the operator cookie and CSRF pipeline. Tools:
  - `opa_eval`
  - `opa_test`
  - `opa_check`
  - `opa_fmt`, which returns text and never writes
  - `opa_inspect`
  - `opa_decide`, which builds the exact Forge input and returns the decision

  Every tool runs the bundled `tools\opa\opa.exe`, with the output folder as its working directory and an argument list rather than a shell, under a 30 s timeout. Tools read only `Policy/rego`. Policy text a caller sends is written to `Policy/scratch/<id>/` and deleted afterwards; input goes over stdin. No tool takes a file path.
- **Why.** You asked for MCP access to the OPA CLI, hosted by Forge.Api, and for no dependency on outside folders. Read-only tools with no path arguments can't be used to read or write elsewhere.
- **Tradeoff.** It is available only while Forge.Api runs, and is for Claude Code operators; Forge's agents don't get it. It is not on the enforcement path, so the global switch does not disable it. Authoring stays available while enforcement is off.
- **Outcome:** O9.
- **Verified by:** U9, E9.

---

## 5. Interfaces and data (reference)

**Engine input** (sent to `data.forge.tool.decision`):

```json
{
  "subject": {"product": "harness", "spawn": "spawn-m3", "workstream": "ws-123", "role": "generator"},
  "action": {
    "kind": "read",
    "tool": "view",
    "server": null,
    "command": null,
    "segments": [],
    "paths": [{"path": "secrets/key.txt", "in_worktree": true}]
  },
  "rules": [
    {"id": "r-secrets", "effect": "deny", "action": "read", "match": ["secrets/**", "**/.env"], "reason": "secrets are off limits"}
  ]
}
```

**Decision:** `{"allow": false, "reasons": ["secrets are off limits"], "rule_ids": ["r-secrets"]}`. Reasons and rule ids are sorted. A path outside the worktree with no allow rule adds the reason `outside the worktree: <path>`.

**How each rule kind matches:**

| `action` | `match` holds | Checked against |
|---|---|---|
| `read`, `write` | path globs (`**` crosses folders, case-insensitive) | `action.paths`, for the same kind and also for `shell` |
| `tool` | tool-name globs | `action.tool`, for every kind |
| `mcp` | `server/tool` globs | MCP calls |
| `shell` | command prefixes | every `action.segments` entry |

**Storage** (per-product DB):
- the `catalog_rules.EnforcementJson` column, nullable;
- the product's policy mode;
- the `tool_policy_decisions` table.

The global switch override lives in the control DB. All of these are added by one new Phase migration. A column added to an existing entity needs its `ALTER` to run before any earlier migration that queries that entity through EF.

**Configuration:**
- `Forge:Policy:Enabled` (default `false`)
- `Forge:Policy:OpaPath` (optional override; default is the bundled path)
- `Forge:Policy:DecisionTimeoutMs` (default `500`)
- `Forge:Policy:Mcp:Enabled` (default `true`)

**HTTP:**
- `GET/PUT /api/settings/policy-engine`: global switch, operator only, audited.
- `GET /api/products/{productId}/policy/decisions`: decision records.
- The MCP endpoint `/mcp/policy`.
- Rule enforcement specs are edited through the existing rule-catalog routes (`Endpoints/RuleCatalogEndpoints.cs:35-59`).

---

## 6. What is guaranteed, and what is not

**With the engine on and a product in `enforce`:**
- File reads and writes made through agent file tools, tool calls and MCP calls are decided before they run, against the rules shown on that workstream's Policies tab.
- An engine failure denies; it never allows.
- Every denial and gap is recorded.

**Not guaranteed:**
- **Shell commands whose file access isn't visible in the command text.** Interpreters, scripts and build tools can read any file the OS user can read. Only [K9](#k9) and the OS sandbox close that gap.
- **The Claude CLI backend** (D10).
- **Sessions created while the global switch was off.**
- **Anything outside the agent runtime**, such as Forge's own git operations and gate runs.
- **Untested conditions.** Acceptance evidence proves the stated contracts for the tested build, Copilot runtime version, rules and environment, not every possible tool or argument shape.

---

## 7. Risks

| Risk | Effect | Mitigation |
|---|---|---|
| Hooks don't fire under `--yolo`, or a tool's arguments don't contain the path | Calls escape the policy | S0 spike captures real payloads first. D6 removes `--yolo` if needed. An unmapped tool is still decided by name. |
| Denying outside the worktree by default blocks legitimate reads | Agents stall | Audit mode first ([K7](#k7)); allow rules for known roots |
| OPA outage in an `enforce` product | Agents blocked | Supervisor restarts with backoff; health line; the global switch |
| The permission-callback API changes (evaluation-only) | Build or behaviour break | Hooks are the primary path; the callback is secondary and isolated |
| Policy latency slows agent loops | Longer iterations | Local server (about 1 ms), per-session cache, 500 ms ceiling |
| Download blocked at build | No engine | Warning only; Forge works with the switch off ([O8](#o8)) |

---

## 8. Traceability

| Outcome | Decisions | Deliverables | Unit/local | Lab scenarios |
|---|---|---|---|---|
| O1 | K1 K2 K5 K6 | D1 D2 D5 D6 D7 | U1 U2 U4 | E1 E2 |
| O2 | K1 K2 K6 | D2 D5 D6 D7 | U1 U2 U4 | E3 |
| O3 | K4 | D7 | U5 | E4 |
| O4 | K7 K8 | D6 D7 D8 | U4 U6 | E1 E1a |
| O5 | K3 | D3 D4 | U3 | E5 |
| O6 | K9 | D9 | — | E6 |
| O7 | K10 | D11 | U7 | E7 |
| O8 | K10 K11 | D11 D13 | U7 U8 | E8 |
| O9 | K11 K13 | D12 D13 | U9 | E9 |

The deliverables, tests (U1–U9) and scenarios (E1–E9) are defined in the [implementation plan](tool-policy-implementation-plan.md).

---

## 9. Relationship to the C# Rego v2 engine

The separate plan "Rego v2 engine in C# with web policy designer" (Dec 3, 2026) proposes:
- a managed C# Rego engine (parser, compiler, evaluator, all builtins) that defaults to Rego v2;
- a language server;
- a TypeScript designer whose canvas and Monaco editor edit one Rego source.

It is about 42 engineer-months and leaves OPA's REST server out of scope.

How the two fit together:

- **This feature does not wait for it.** Forge enforces with the bundled OPA now.
- **It is the planned replacement for the OPA process.** `IToolPolicyEngine` ([K3](#k3)) is shaped so that an in-process implementation built on its `PreparedQuery.EvaluateAsync(input)` can replace `OpaToolPolicyEngine`. The supervisor (D3) and the extra process then go away, and every decision becomes an in-process call.
- **When the swap is allowed** (future deliverable F1 in the plan):
  - the C# engine has reached its M3 milestone (at least 90% of conformance cases, every v2 file passing);
  - U1 passes under the C# engine;
  - a differential run over recorded `tool_policy_decisions` inputs gives the same decisions as OPA 1.23.0.
- **Shared pin.** Both plans pin OPA 1.23.0 ([K12](#k12)), so Forge's bundled binary is also the C# engine's differential oracle.
- **The designer is for Rego, not for rules.** Forge operators edit enforcement specs (data) on the Policies page. The web designer would become relevant if raw Rego authoring is added later. Its language server could then sit behind the same Forge-hosted MCP and HTTP surface as [K13](#k13).

---

## 10. Measured facts (historical evidence, 2026-12-03)

These were measured while designing. They are not acceptance results.

- **Copilot SDK 1.0.34 API** (read from the package's `GitHub.Copilot.SDK.xml`):
  - `SessionConfigBase.Hooks` exists, along with `SessionHooks.OnPreToolUse` and `OnPreMcpToolCall`.
  - `PreToolUseHookOutput.PermissionDecision` takes `"allow"`, `"deny"` or `"ask"`, alongside `PermissionDecisionReason`.
  - The permission requests are typed: `PermissionRequestRead.Path`, `PermissionRequestShell.CommandSegments` and `PossiblePaths`.
  - The sandbox types are `SandboxControl.Filesystem`, `SandboxFilesystemPolicyDetails.DeniedPaths` and `ReadonlyPaths`.
- **GHCP001:** compiling against `GitHub.Copilot.Rpc.PermissionDecision` fails with GHCP001 (evaluation-only) unless suppressed.
- **Process cost:** one `opa eval` process takes about 400 ms on this workstation (10 runs in 4.0 s).
- **Absolute paths:** OPA reads a `C:\...` argument as `prefix:path`. Running from the output folder with `Policy/rego` works.
- **Build target:** `ForgeFetchOpa` was checked with `dotnet msbuild -t:ForgeFetchOpa` and a full `dotnet build --artifacts-path <scratch>`:
  - an empty cache downloads and verifies;
  - a valid cache skips the download;
  - a tampered cache raises FORGEOPA002, is deleted and downloads again;
  - a wrong pin raises MSB3952 and FORGEOPA001, leaves an empty cache, and the build still succeeds;
  - the output contains `tools\opa\opa.exe` and `Policy\rego\*.rego`.
- **Pin moved to 1.23.0:** checksum `ceac79fc9f9ee73a27429e8f291f8841d6638768db2e93be2bab277f5fdfaf1c` verified; `opa version` reports 1.23.0.
- **Rego tests:** `opa test Policy/rego` passes 18/18 on OPA 1.4.2 and 1.23.0, `opa check --strict` is clean, and a copy with `import rego.v2` also passes 18/18 on 1.23.0.
- **Spike blocked:** the S0 live hook spike has not run. My sandbox blocks the Copilot runtime's call to `api.github.com`, and running it outside the sandbox was refused.