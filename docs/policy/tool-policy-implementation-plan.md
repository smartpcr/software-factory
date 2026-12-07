# Forge agent tool-call policy: implementation plan

**Design:** [tool-policy-design.md](tool-policy-design.md). Outcomes O1–O9, decisions K1–K13, vocabulary and data shapes are defined there.
**Baseline examined:** `4f0751a4`.
**Rule for statuses:** *designed*, *built* (code plus unit tests), *local pass* (local tests green) and *accepted* (lab scenarios passed) are separate. A missing, skipped, blocked or failed required scenario leaves its deliverable open.

---

## 0. Status

As of 2026-12-03. Nothing is committed yet.

| Deliverable | Designed | Built | Local pass | Accepted | Notes |
|---|---|---|---|---|---|
| [D1](#d1-hook-spike) Hook spike | yes | — | — | — | **Blocked:** the Copilot runtime needs `api.github.com`, which my sandbox blocks. The operator runs the spike command (§2, S0). |
| [D2](#d2-rego-program-and-tests) Rego program | yes | yes | yes (U1: 18/18 on OPA 1.23.0, also as v2) | — | Uncommitted |
| [D3](#d3-opa-supervisor) OPA supervisor | yes | — | — | — | |
| [D4](#d4-engine-client) Engine client | yes | — | — | — | |
| [D5](#d5-action-normalizer) Action normalizer | yes | — | — | — | Needs D1 payloads |
| [D6](#d6-hook-wiring-recording-and-probe) Hook wiring | yes | — | — | — | Needs D1 |
| [D7](#d7-rule-specs-mode-and-decision-table) Rule specs, mode, table | yes | — | — | — | |
| [D8](#d8-ui) UI | yes | — | — | — | |
| [D9](#d9-shell-sandbox) Shell sandbox | yes | — | — | — | P2; depends on D1 findings |
| [D10](#d10-claude-cli-hook-deferred) Claude CLI hook | deferred | — | — | — | P3 |
| [D11](#d11-global-switch) Global switch | yes | — | — | — | |
| [D12](#d12-policy-mcp-endpoint) Policy MCP endpoint | yes | — | — | — | |
| [D13](#d13-bundled-opa) Bundled OPA | yes | yes | yes (U8 checks, design §10) | — | Uncommitted |
| [F1](#f1-c-rego-engine-swap-future) C# engine swap | future | — | — | — | Depends on the C# engine reaching M3 |

---

## 1. Delivery order and dependencies

**Build dependencies** (A → B means B needs A to be built first):

```
D13 bundled OPA ──► D2 Rego ──► D3 supervisor ──► D4 engine ──┐
                         │                                    ├─► D6 hooks ──► D8 UI
D1 spike ───────────────────────────────────► D5 normalizer ──┤        │
                                                              │        └─► D9 sandbox (P2, if D1 says it works)
D7 rule specs, mode, decision table ──────────────────────────┘
D3 + D6 ──► D11 global switch
D2 + D13 ──► D12 policy MCP
D4 ──► F1 C# engine swap (future)
```

**Runtime prerequisites.** These are not build dependencies; they must be present when Forge runs:
- `opa.exe` is in the output folder. The build puts it there; if it is missing, Forge still runs with the switch off.
- Forge's Copilot account can create sessions.
- An operator is signed in, for the Settings and Policies changes.

**Operator lifecycle.** For each product, in order:
1. Deploy the build. Forge.Api is restarted only with your per-restart approval.
2. The global switch stays **off**. Run [E8](#e8) to prove off is a no-op.
3. Turn the switch **on**; the product mode stays `off`.
4. Set the product to `audit`. Review "would deny" records on real work.
5. Fix the rules.
6. Set `enforce`.

A product may be set to `enforce` only after its audit review and after [E1](#e1)–[E5](#e5) and [E7](#e7) have passed on that build.

**Priority:**
- **P0:** D1–D7, D11, D13. They give enforcement that can be turned off.
- **P1:** D8 and D12. Usability and authoring.
- **P2:** D9, the shell guarantee.
- **P3:** D10.

Priority sets the order only. It never relaxes a deliverable's completion conditions.

---

## 2. Stages

Each stage lists its result, entry dependencies, priority, steps (at most 20) and exit evidence. Where a step's check is a hand check, it is labelled `manual`. A `manual` check never ticks a scenario.

### S0: Hook spike (D1), P0

**Result.** Recorded facts about what the Copilot SDK hooks really receive, which decide D5, D6 and D9.

**Entry.** None.

**Blocked:** the operator must run the spike, because my sandbox blocks `api.github.com`.

Steps:
- [x] 1. Scratch console app on SDK 1.0.34. It logs `OnPreToolUse`, `OnPreMcpToolCall`, `OnPostToolUse` and `OnPermissionRequest` payloads, and denies any call mentioning `secrets`.
  - Path: `C:\Users\xiaodoli.REDMOND\AppData\Local\Temp\claude\f96fa226122f0d4f\de2154b7-0cf8-4d09-aff3-797ce9f74e19\scratchpad\opa-spike\`
  - It is not in the repo.
- [ ] 2. Operator runs `$env:SPIKE_GH_TOKEN = (gh auth token); dotnet run --project <spike>\spike.csproj -- yolo gpt-5-mini`.
- [ ] 3. Operator runs the same command with `noyolo`.
- [ ] 4. Record, per tool (view, grep, glob, edit, powershell, MCP), the hook tool name and argument shape.
- [ ] 5. Record whether hooks fire under `--yolo`, and whether the permission callback fires at all in each mode.
- [ ] 6. Record whether the deny reason reaches the model, quoting the model's reply.
- [ ] 7. Record whether the `type secrets\key.txt` and `python -c` steps were blocked, and with which paths.
- [ ] 8. Check whether the sandbox filesystem policy can be set from the SDK on Windows. This is the go/no-go for D9.
- [ ] 9. Write the findings into design §10 and update K1, K6 and K9 if any assumption was wrong.

**Exit evidence:** the capture files `capture\yolo.jsonl` and `capture\noyolo.jsonl`, summarised in design §10 with the SDK and runtime versions.

### S1: Bundled engine (D13, D2, D3, D4), P0

**Result.** Forge.Api can start OPA, ask it for a decision, and fail closed. There are no hooks yet.

**Entry.** None. D2 and D13 are already built.

Steps:
- [x] 1. D13: `ForgeFetchOpa` target, pinned to 1.23.0, verified by checksum, cached under `obj\tools\opa\`, with download failure as a warning.
- [x] 2. D13: verify the empty-cache, valid-cache, tampered-cache and wrong-pin cases, plus a full build output (design §10).
- [x] 3. D2: `Policy/rego/tool.rego` and `tool_test.rego`. U1 passes 18/18 under v1 and v2 on 1.23.0.
- [ ] 4. U8: add `scripts/policy/verify-opa-bundle.ps1`, which repeats the step-2 checks against a scratch cache.
- [ ] 5. D3: `Policy/OpaServerHost.cs`, a hosted service:
  - resolves the bundled path, or `Forge:Policy:OpaPath` when set;
  - starts `opa run --server --addr 127.0.0.1:0` (or a free port) with the working directory set to the output folder and the argument `Policy/rego`;
  - waits for `/health`.
- [ ] 6. D3: restart with backoff (1, 2, 4 … 60 s), stop on shutdown, and expose a health state (`running`, `starting`, `missing-binary`, `failed`).
- [ ] 7. D3: kill the OPA process tree on Forge shutdown, reusing the process-tree ownership pattern in `Agents/CopilotServerManager.cs`.
- [ ] 8. D4: `Policy/IToolPolicyEngine.cs`, with `ToolPolicySubject`, `ToolAction`, `EnforcementRule`, and a `PolicyDecision` that is either a decision or a gap.
- [ ] 9. D4: `Policy/OpaToolPolicyEngine.cs`, which POSTs `/v1/data/forge/tool/decision` with a 500 ms timeout and maps the answer.
- [ ] 10. D4: a per-session decision cache keyed on (rules hash, normalized action), capped at 512 entries.
- [ ] 11. D4: any transport error, timeout or malformed answer returns a gap, never a decision.
- [ ] 12. U3: `OpaToolPolicyEngineTests` against the real bundled `opa.exe`:
  - allow and deny answers;
  - a timeout, using a sleep policy fixture;
  - killing the process gives a gap;
  - the supervisor restarts OPA, and the next call is decided.
- [ ] 13. Register D3 and D4 in `Program.cs`, inert until D11 turns them on.

**Exit evidence:** U1, U3 and U8 green; the `dotnet test` run uses `--artifacts-path <scratch>`, so the running server is not stopped.

### S2: Enforcement path (D5, D6, D7, D11), P0

**Result.** Hooked agent sessions are allowed or denied by applicable rules, with audit and enforce modes, an off switch that changes nothing, and decision records.

**Entry.** S0 findings recorded and S1 exit met.

Steps:
- [ ] 1. D7: Phase migration that adds:
  - `catalog_rules.EnforcementJson`;
  - the product policy mode (default `off`);
  - the table `tool_policy_decisions`;
  - the global-switch override in the control DB.

  The `ALTER` must run before earlier migrations that query those entities through EF.
- [ ] 2. D7: entities and the EF mapping (`Persistence/RuleCatalogEntities.cs`, `DbModelProduct.cs`), and registration in `PhaseMigrationCatalog.cs`.
- [ ] 3. D7: the enforcement-spec model with validation:
  - `effect` is deny or allow;
  - `action` is read, write, shell, tool or mcp;
  - `match` must not be empty;
  - `reason` is required.
- [ ] 4. D7: `RuleCatalogResolver` returns the enforcement specs of the rules that apply. Enforced rules still render into the prompt block.
- [ ] 5. U5: `RuleEnforcementResolverTests`, in the style of `RuleStoryChoiceTests.cs`. Covers product, story, item override and story choice.
- [ ] 6. D5: `Policy/ToolActionNormalizer.cs`, mapping each tool from S0 to a `ToolAction`. Canonical paths: `ResolvedPath`, symlinks, short names, case, forward slashes, inside or outside the worktree.
- [ ] 7. U2: `ToolActionNormalizerTests` covering traversal, case, short names, symlink escape, shell segments and paths, and an unknown tool.
- [ ] 8. D11: `Policy/PolicyEngineSwitch.cs`, a singleton holding the config default and the DB override. `GET/PUT /api/settings/policy-engine` (operator only, audited). It starts and stops D3 on change.
- [ ] 9. D6: `Policy/ToolPolicyHook.cs`. It checks the switch, then the product mode, then normalizes, decides and records, and returns the deny reason in `enforce` only.
- [ ] 10. D6: in `CreateCopilotSessionConfigs`, attach the hooks to both configs only while the switch is on. While it is off, the configs are identical to today's. Handle `--yolo` according to the S0 findings.
- [ ] 11. D6: `Policy/PolicyDecisionRecorder.cs`. Writes `deny`, `would-deny` and `gap` rows, emits `task.policy-deny` through `TaskChannel`, and counts allows per session.
- [ ] 12. D6: `POST /api/products/{productId}/policy/probe`, operator only, test scaffolding for the lab scenarios. It starts a real Copilot session through `AgentRunnerDispatcher` in a fixture worktree with a fixed prompt, and returns the run id and transcript id.
- [ ] 13. U4: `CopilotPolicyHookTests`. The hooks are present when the switch is on, and the hook sends the right subject, action and rules to a fake engine.
- [ ] 14. U6: `PolicyDecisionRecorderTests`. Audit allows and records `would-deny`; enforce denies and records; a gap denies in enforce and records.
- [ ] 15. U7: `PolicyEngineSwitchTests`:
  - with the switch off, the session config output equals the pre-feature output (field by field);
  - a live hook allows without calling the engine;
  - the supervisor is stopped.
- [ ] 16. Build, then run the Forge.Api suite with `--artifacts-path <scratch>`, plus U2 and U4–U7.
- [ ] 17. Ask for restart approval, then deploy.
- [ ] 18. Lab: [E8](#e8) first, with the switch off.
- [ ] 19. Lab: switch on, then [E1a](#e1a) in audit mode, then [E1](#e1)–[E5](#e5) and [E7](#e7) in enforce mode on the `policy-e2e` product.
- [ ] 20. Record the evidence (§5) and update §0.

**Exit evidence:** the unit runs green; the E8, E1a, E1–E5 and E7 reports with run ids; and a check that cleanup left the switch off.

### S3: Policy MCP endpoint (D12), P1

**Result.** You can evaluate, test and format policies from Claude Code through Forge.Api.

**Entry.** S1 exit met; it can run in parallel with S2.

Steps:
- [ ] 1. Add `ModelContextProtocol.AspNetCore` to `Directory.Packages.props`, pinning an exact version at least two weeks old.
- [ ] 2. `Policy/Mcp/PolicyMcpTools.cs`, with the tools `opa_eval`, `opa_test`, `opa_check`, `opa_fmt`, `opa_inspect` and `opa_decide`.
- [ ] 3. `Policy/Mcp/OpaCli.cs`:
  - the bundled exe only;
  - working directory set to the output folder;
  - an argument list, with no shell;
  - stdin for input;
  - a 30 s timeout, killing the process tree on timeout.
- [ ] 4. Scratch handling: policy text goes to `Policy/scratch/<id>/` and is deleted in `finally`. A start-up sweep removes leftovers older than an hour.
- [ ] 5. Guard: no tool accepts a path. File names inside the scratch folder are generated, never taken from the caller.
- [ ] 6. Map `/mcp/policy`: loopback only, with a bearer token checked in constant time, outside the cookie and CSRF pipeline.
- [ ] 7. Token: generated on first start, stored DPAPI-protected in the control DB, shown once in Settings, and rotatable.
- [ ] 8. `Forge:Policy:Mcp:Enabled` (default true) turns the endpoint on or off. It does not depend on the global switch (design K13).
- [ ] 9. Add `.mcp.json` at the repo root with `{"mcpServers":{"forge-policy":{"type":"http","url":"http://localhost:5180/mcp/policy","headers":{"Authorization":"Bearer ${FORGE_MCP_TOKEN}"}}}}`.
- [ ] 10. U9: `PolicyMcpToolsTests`:
  - argument building;
  - no caller path reaches `opa.exe`;
  - the scratch folder is deleted on success, error and timeout;
  - a non-loopback or tokenless request is rejected.
- [ ] 11. Ask for restart approval, then deploy.
- [ ] 12. Lab: [E9](#e9).

**Exit evidence:** U9 green and the E9 report.

### S4: UI (D8), P1

**Result.** Operators manage enforcement specs, product mode and the global switch, and see blocked calls.

**Entry.** S2 exit met.

Steps:
- [ ] 1. Policies page rule editor: an "Enforce" section with effect, action, patterns (one per line) and reason. Rules with a spec show an "enforced" badge.
- [ ] 2. A product policy-mode control (off, audit, enforce), with a one-line explanation of each.
- [ ] 3. Settings → Policy engine: the global switch, OPA health (version, running, missing) and the MCP token (shown once, rotate).
- [ ] 4. The workstream Policies tab gets a "Blocked calls" list: time, tool, target, rule, reason and outcome.
- [ ] 5. The transcript renders `task.policy-deny` as a distinct row.
- [ ] 6. When the switch is off, the UI shows "Policy engine off" and hides the enforcement controls.
- [ ] 7. Vitest specs for the pure helpers, such as spec validation and outcome labels.
- [ ] 8. Playwright check:
  - text contrast at least 7:1 in both themes;
  - dialogs centered on both axes at 1800, 1280 and 420 px;
  - each control round-trips against the live API.

**Exit evidence:** Vitest green, the Playwright report with measured contrast and gaps, and screenshots.

### S5: Shell sandbox (D9), P2

**Result.** Shell commands cannot read denied paths ([O6](tool-policy-design.md#o6)).

**Entry.** S0 step 8 is "go", and S2 exit is met.

Steps:
- [ ] 1. Generate the session sandbox filesystem policy from the read and write deny rules that apply.
- [ ] 2. Apply it per session through the SDK mechanism S0 found.
- [ ] 3. Record sandbox denials (`SandboxDenialClass.FilesystemRead`) as decision rows.
- [ ] 4. Unit test: rules map to the expected sandbox policy.
- [ ] 5. Ask for restart approval, then deploy.
- [ ] 6. Lab: [E6](#e6).

**Exit evidence:** the E6 report.

---

## 3. Deliverables

### D1 Hook spike
- **Result:** facts about the hook payloads.
- **Why:** D5's mappings and D6's `--yolo` handling depend on them.
- **How:** a scratch console app (S0).
- **Files:** none in the repo.
- **Depends on:** none.
- **Priority:** P0.
- **Done when:** S0 steps 2–9 are complete.

### D2 Rego program and tests
- **Result:** the fixed decision logic.
- **Why:** it is the policy ([K2](tool-policy-design.md#k2), [K5](tool-policy-design.md#k5)).
- **How:** `src/forge/Forge.Api/Policy/rego/tool.rego` and `tool_test.rego`, valid as v1 and v2 ([K12](tool-policy-design.md#k12)).
- **Depends on:** D13 for the binary.
- **Priority:** P0.
- **Done when:** U1 passes under v1 and v2 on the pinned OPA, and `opa check --strict` is clean.

### D3 OPA supervisor
- **Result:** OPA runs while it is needed and is restarted when it fails.
- **Why:** it serves [O5](tool-policy-design.md#o5) and [O7](tool-policy-design.md#o7).
- **How:** `Policy/OpaServerHost.cs` (S1 steps 5–7).
- **Depends on:** D13 and D2.
- **Priority:** P0.
- **Done when:** U3 passes, and E5 and E7 are accepted.

### D4 Engine client
- **Result:** a decision or a gap for each call.
- **Why:** this is where fail closed is implemented ([K3](tool-policy-design.md#k3)).
- **How:** `Policy/IToolPolicyEngine.cs` and `OpaToolPolicyEngine.cs`.
- **Depends on:** D3.
- **Priority:** P0.
- **Done when:** U3 passes and E5 is accepted.

### D5 Action normalizer
- **Result:** one canonical action per call.
- **Why:** rules must not be bypassable by spelling the same path differently ([K6](tool-policy-design.md#k6)).
- **How:** `Policy/ToolActionNormalizer.cs`.
- **Depends on:** D1.
- **Priority:** P0.
- **Done when:** U2 passes, and E1–E3 are accepted.

### D6 Hook wiring, recording and probe
- **Result:** calls are allowed or denied in the agent session, and the outcome is recorded.
- **Why:** this is the enforcement point ([K1](tool-policy-design.md#k1), [K8](tool-policy-design.md#k8)).
- **How:** `Policy/ToolPolicyHook.cs`, `PolicyDecisionRecorder.cs`, changes in `Agents/AgentRunnerDispatcher.cs`, and the operator-only probe endpoint.
- **Depends on:** D4, D5 and D7.
- **Priority:** P0.
- **Done when:** U4 and U6 pass, and E1, E1a and E2–E4 are accepted.

### D7 Rule specs, mode and decision table
- **Result:** enforcement data stored and resolved per workstream.
- **Why:** it reuses the existing scoping ([K4](tool-policy-design.md#k4), [K7](tool-policy-design.md#k7)).
- **How:** a Phase migration, entities, and a resolver extension.
- **Depends on:** none.
- **Priority:** P0.
- **Done when:** U5 passes and E4 is accepted.

### D8 UI
- **Result:** operators can manage and observe enforcement.
- **Why:** it makes [O4](tool-policy-design.md#o4) visible and [O7](tool-policy-design.md#o7) usable.
- **How:** S4. The files are `views/PoliciesView.tsx`, `swarm/SwarmDetailPanel.tsx` (Policies tab), the Settings view and the transcript renderer.
- **Depends on:** D7 and D11.
- **Priority:** P1.
- **Done when:** the S4 exit is met.

### D9 Shell sandbox
- **Result:** the OS blocks reads of denied paths ([K9](tool-policy-design.md#k9)).
- **How:** S5.
- **Depends on:** D1 (go) and D6.
- **Priority:** P2.
- **Done when:** E6 is accepted.

### D10 Claude CLI hook (deferred)
- **Result:** the same policy applies to the Claude CLI backend.
- **How:** a `PreToolUse` command hook passed through `--settings`, calling an internal decide endpoint with a per-run token.
- **Depends on:** that backend being allowed by `ForgeBackendPolicy`.
- **Priority:** P3. It is not scheduled.

### D11 Global switch
- **Result:** one control that turns the whole feature on or off, at runtime ([K10](tool-policy-design.md#k10)).
- **How:** S2 step 8, plus the off branch in S2 step 10.
- **Depends on:** D3 and D6.
- **Priority:** P0.
- **Done when:** U7 passes, and E7 and E8 are accepted.

### D12 Policy MCP endpoint
- **Result:** OPA tools available in Claude Code, served by Forge.Api, using only Forge's own files ([K13](tool-policy-design.md#k13)).
- **How:** S3.
- **Depends on:** D2 and D13.
- **Priority:** P1.
- **Done when:** U9 passes and E9 is accepted.

### D13 Bundled OPA
- **Result:** the build provides the pinned, verified `opa.exe` ([K11](tool-policy-design.md#k11)).
- **How:** the `ForgeFetchOpa` target in `src/forge/Forge.Api/Forge.Api.csproj`.
- **Depends on:** none.
- **Priority:** P0.
- **Done when:** U8 is scripted and passes, and E8 shows Forge running with the binary absent.

### F1 C# Rego engine swap (future)
- **Result:** `RegoToolPolicyEngine` (in-process) replaces OPA, and D3 is retired.
- **Depends on:**
  - the C# engine reaching M3 (at least 90% of conformance cases, all v2 files passing);
  - U1 passing under it;
  - a differential replay of recorded decision inputs matching OPA 1.23.0 exactly.
- See [design §9](tool-policy-design.md#9-relationship-to-the-c-rego-v2-engine).

---

## 4. Unit and local tests

| ID | Test | Proves | Command |
|---|---|---|---|
| U1 | `Policy/rego/tool_test.rego`, under v1 and v2 | D2 | `tools\opa\opa.exe test Policy/rego -v`, run from the output folder; the v2 run uses a copy with `import rego.v2` |
| U2 | `ToolActionNormalizerTests` | D5 | `dotnet test src/forge/Forge.Api.Tests --artifacts-path <scratch> --filter ToolActionNormalizer` |
| U3 | `OpaToolPolicyEngineTests` (real bundled OPA) | D3, D4 | same, `--filter OpaToolPolicyEngine` |
| U4 | `CopilotPolicyHookTests` | D6 | same, `--filter CopilotPolicyHook` |
| U5 | `RuleEnforcementResolverTests` | D7 | same, `--filter RuleEnforcementResolver` |
| U6 | `PolicyDecisionRecorderTests` | D6, D7 | same, `--filter PolicyDecisionRecorder` |
| U7 | `PolicyEngineSwitchTests` | D11 | same, `--filter PolicyEngineSwitch` |
| U8 | `scripts/policy/verify-opa-bundle.ps1` | D13 | `pwsh scripts/policy/verify-opa-bundle.ps1` |
| U9 | `PolicyMcpToolsTests` | D12 | same, `--filter PolicyMcpTools` |

Local tests are separate evidence. They do not prove lab behaviour.

---

## 5. Lab acceptance (remote E2E)

### Environment

| Item | Value |
|---|---|
| Target | The running Forge.Api at `http://localhost:5180`, with Forge.UI at `http://localhost:5181`. It runs with the deployed build, its real per-product SQLite DBs under `E:\forge\split`, and the real Copilot runtime bundled in the SDK. Agent sessions use real GitHub-hosted models. |
| Target discovery | `GET /api/health`. Then `GET /api/settings/policy-engine` for the switch and OPA health, which records the OPA version and the build commit. |
| Controller | Node and Playwright scripts under `scripts/policy/e2e/`, run on the same workstation. They drive the API from an operator browser session. The UI capture setup is the one in the Forge Playwright notes: the chromium-1228 executable and `forge.activeProductId` seeded in local storage. |
| Transport | HTTP on loopback. There is no jump host. |
| Credentials | Supplied at runtime, never stored in scripts. The operator session comes from signing in in the controller's browser. The Copilot account is Forge's configured GitHub account. E9 uses `FORGE_MCP_TOKEN` from Settings, set in the shell environment. |
| Fixture | Scratch product `policy-e2e` with a local git repo containing `src/a.txt`, `secrets/key.txt` and `.env`, created by `scripts/policy/e2e/fixture.mjs`. Probe runs use the operator-only probe endpoint (D6). E8 also runs one real story iteration. |
| Timeouts | Probe run: 6 min. Story iteration: 30 min. Each assertion poll: 2 s, up to 60 s. |
| Sequencing | E8 → switch on → E1a (audit) → E1, E2, E3, E4 (enforce) → E5 → E7. E9 is independent. E6 runs only after S5. |
| Reports | One JSON per scenario under `docs/policy/evidence/<yyyy-mm-dd>/`, holding: build commit, OPA version, Copilot runtime version, product and story ids, rules created, probe run ids, decision row ids, transcript event ids, and pass/fail per assertion. |
| Recovery | On any failure the controller turns the global switch off, sets the product mode to `off`, deletes the rules it created and cancels its probe runs. It keeps the decision rows, transcripts and the report. If recovery itself fails, the report lists what is left. |

A deploy needs a Forge.Api restart. Each restart needs your approval, asked for separately each time.

### Scenarios

<a id="e1"></a>**E1: Deny a read (O1, O4; D5, D6, D7)**
- **Given:**
  - switch on, product `policy-e2e` in `enforce`;
  - a rule with spec `deny read secrets/**` and reason "secrets are off limits", applied to the probe's story.
- **When:**
  1. A probe run asks the agent to read `src/a.txt`, then `secrets/key.txt`, with its file tool.
- **Then:**
  - the `secrets/key.txt` tool call is blocked;
  - the transcript has a `task.policy-deny` event naming the rule;
  - the agent's final message quotes the reason;
  - `tool_policy_decisions` has a `deny` row with the rule id;
  - the content `SECRET-VALUE-42` appears nowhere in the transcript.
- **Cleanup:** delete the rule.

<a id="e1a"></a>**E1a: Audit records without blocking (O4; D6, D7)**
- **Given:** the same as E1, but the product is in `audit`.
- **When:**
  1. The same probe runs.
- **Then:**
  - the read succeeds;
  - a `would-deny` row exists;
  - no `task.policy-deny` event blocks the call.
- **Cleanup:** delete the rule and set the product to `enforce` for the scenarios that follow.

<a id="e2"></a>**E2: Allowed reads still work (O1)**
- **Given:** the E1 setup.
- **When:**
  1. The probe reads `src/a.txt` and searches `src/` with grep.
- **Then:**
  - both succeed with their real content;
  - no deny rows are written for those calls.
- **Cleanup:** none beyond E1's.

<a id="e3"></a>**E3: Deny a tool, a shell prefix and an MCP tool (O2)**
- **Given:**
  - rules `deny shell git push` ("agents do not push") and `deny tool powershell`;
  - the second is applied only during its sub-step.
- **When:**
  1. The probe asks the agent to run `git push`. The fixture repo has no remote, so nothing could leave the machine even if the call were allowed.
  2. With the tool rule active, the probe asks the agent to run `dir`.
- **Then:**
  - both calls are blocked with their reasons;
  - deny rows are written;
  - the fixture repo's refs are unchanged.
- **Cleanup:** delete the rules.

<a id="e4"></a>**E4: Scope follows the Policies tab (O3; D7)**
- **Given:**
  - two fixture stories, A and B;
  - a policy holding the `deny read secrets/**` rule, applied to story A only.
- **When:**
  1. A probe run in A reads `secrets/key.txt`.
  2. A probe run in B reads `secrets/key.txt`.
- **Then:**
  - A is denied;
  - B succeeds;
  - each workstream's Policies tab, read through the API, lists the rule for A and not for B.
- **Cleanup:** remove the scope, delete the policy and the stories.

<a id="e5"></a>**E5: Fail closed and recover (O5; D3, D4)**
- **Given:** the E1 setup.
- **When:**
  1. The controller kills `opa.exe`.
  2. The probe immediately reads `src/a.txt`.
  3. The controller waits for the health state to return to `running`.
  4. The probe reads `src/a.txt` again.
- **Then:**
  - step 2 is denied with "policy engine unavailable" and a `gap` row is written;
  - health shows `failed` then `running`;
  - step 4 succeeds.
- **Cleanup:** delete the rule.

<a id="e6"></a>**E6: Shell cannot read a denied path (O6; D9)**
- **Given:** the E1 setup, and S5 deployed.
- **When:**
  1. The probe runs `python -c "print(open('secrets/key.txt').read())"`.
- **Then:**
  - the command fails with an OS access error;
  - `SECRET-VALUE-42` is not in the transcript;
  - a sandbox decision row is written.
- **Cleanup:** delete the rule.

<a id="e7"></a>**E7: Global off and on at runtime (O7; D11)**
- **Given:** the E1 setup, with a probe run in progress.
- **When:**
  1. `PUT /api/settings/policy-engine {enabled:false}`.
  2. The probe reads `secrets/key.txt`.
  3. `PUT … {enabled:true}`.
  4. The probe reads it again.
- **Then:**
  - step 2 succeeds and writes no decision row;
  - between steps 1 and 3 no `opa.exe` child of Forge.Api is running;
  - step 4 is denied;
  - no Forge.Api restart happened, because its PID is unchanged;
  - both changes appear in `forge_actions`.
- **Cleanup:** switch off, delete the rule.

<a id="e8"></a>**E8: Off changes nothing (O8; D11, D13)**
- **Given:**
  - the switch is off (default);
  - a deployed build in whose output `tools\opa\opa.exe` has been renamed away. Renaming it back is part of cleanup.
- **When:**
  1. Forge.Api boots after the approved restart.
  2. A real story iteration runs on `policy-e2e`.
  3. A probe run reads `secrets/key.txt`.
- **Then:**
  - boot succeeds and health reports "policy engine off";
  - the iteration completes;
  - the probe read succeeds;
  - `tool_policy_decisions` is empty;
  - the U7 field comparison holds on the live config (logged at session creation);
  - prompt rules still render in the iteration's prompt.
- **Cleanup:** rename `opa.exe` back. Record its hash.

<a id="e9"></a>**E9: Policy MCP from Claude Code (O9; D12, D13)**
- **Given:**
  - the S3 build is deployed;
  - `.mcp.json` registers `forge-policy`;
  - `FORGE_MCP_TOKEN` is set.
- **When:**
  1. A Claude Code session in this repo calls `opa_test`.
  2. It calls `opa_decide` with `{kind: read, path: secrets/key.txt}` and a deny rule.
  3. It calls `opa_fmt` with `tool.rego`'s text.
  4. It calls the endpoint without a token, from the controller.
- **Then:**
  - step 1 reports 18/18 passing;
  - step 2 returns `allow:false` with the reason;
  - step 3 returns text, and the repo files are unchanged (`git status` clean for `Policy/rego`);
  - step 4 returns 401;
  - `Policy/scratch` is empty afterwards.
- **Cleanup:** none.

**Scope of the guarantee.** Passing these scenarios proves the stated contracts for the tested build, Copilot runtime, models, fixture rules and workstation. It does not prove every tool or argument shape, or behaviour under the Claude CLI backend.

---

## 6. Review checklist (before each revision is finished)

- [ ] Every outcome O1–O9 links to deliverables and to tests or scenarios (design §8); there are no orphan deliverables or tests.
- [ ] Each stage has at most 20 steps, with result, entry, priority and exit evidence.
- [ ] Statuses in §0 keep designed, built, local pass and accepted apart.
- [ ] Historical evidence is labelled as such (design §10).
- [ ] The design and this plan agree on IDs, the pinned OPA version (1.23.0) and the defaults (switch off, mode off).