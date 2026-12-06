# Claude SDK runtime on the official Anthropic C# SDK — implementation plan

Status: **all four stages done and deployed** (2026-12-05). Stages 1–3 are
built, tested and live-accepted. Stage 4 removed the old transport the same
day, at the operator's request, instead of after one release. The last
commit, `498ccfbc`, is on `origin/main`, and Forge.Api runs it. The design's
[Final state](claude-sdk-runtime-design.md#final-state-2026-12-05) section
lists what the runtime does now and what is still open. Design:
[claude-sdk-runtime-design.md](claude-sdk-runtime-design.md). Outcome (O),
decision (D), deliverable (B), test (T) and live-check (E) IDs refer to the
design.

## Order and dependencies

```
Stage 1 (B1, B2, B3, local tests) ──► Stage 2 (B4 accounting) ──► Stage 3 (E1, E2 live)
                                                                     │
                                    same day (operator's call) ──► Stage 4 (B6 remove old path)
```

- **Build dependencies:** B2 needs B1; B3 and B4 need B2; B6 needs E2
  accepted and one release in production. The operator waived the release
  wait on 2026-12-05.
- **Runtime prerequisites:** an Anthropic API key, now read at startup from
  the file named by `Forge:Agents:AnthropicApiKeyFile` (or set directly in
  `Forge:Agents:AnthropicApiKey`); and `claude` in
  `Forge:BackendPolicy:AllowedBackends`, which ships as `copilot` only.
  Without either, no Claude SDK turn runs.
- **Enabling:** `ClaudeSdkTransport` defaulted to `http` until Stage 3
  passed, so a merged Stage 1 changed nothing for a running Forge. It then
  defaulted to `sdk` (`03152f4a`), and Stage 4 removed it (`498ccfbc`).
- **Priority:** P0 = Stages 1 and 3, P1 = Stage 2, P2 = Stage 4. Priority
  sets order only; every stage keeps its completion criteria.

## Stage 1 — SDK transport behind a setting (P0)

*Result:* a Claude SDK turn can run on the official SDK with the same agent
events, chosen by a setting that defaults to the old transport.
*Entry:* none. *Delivers:* B1, B2, B3, T1, T3, T4.

1. Add the `Anthropic` package, pinned to the newest 13.x, with a comment on
   why it is pinned (D1).
2. Build an `AnthropicClient` per turn from `AnthropicApiKey`,
   `AnthropicBaseUrl`, `MaxRetries` and `WallClockBudget`, on the HTTP
   client factory's pooled connection (B1). Per turn rather than one DI
   singleton, so a changed key or endpoint applies without a restart.
3. Add `ClaudeSdkTransport` (`http` | `sdk`, default `http`) to
   `AgentRunnerOptions` (B3).
4. Create `Agents/ClaudeSdkRunner.cs` with a pure `BuildParams(AgentContext,
   string prompt, ModelInfo)` that returns `MessageCreateParams` (B2).
5. In `BuildParams`, put the agent instructions in a `TextBlockParam` with
   `CacheControlEphemeral` (D6).
6. Replay earlier turns as user and assistant messages; mark the last earlier
   turn with `CacheControlEphemeral` (D6).
7. Set `MaxTokens` from `ClaudeMaxOutputTokens`.
8. Set `OutputConfig.Effort` from `AgentContext.ReasoningEffort` (D7).
9. Confirm whether `xhigh` can be sent (raw value into the effort field);
   if not, fail an `xhigh` turn with a clear reason. Record which.
10. Stream with `client.Messages.CreateStreaming`; turn each text delta into
    a `Token` event.
11. Catch the SDK's typed errors, most specific first, and emit `Failed` with
    the status and Anthropic's message (D4).
12. Emit `Started` before the call and `Finished` with token counts and cost
    after the stream ends.
13. In the dispatcher's `(Claude, Sdk)` case, call `ClaudeSdkRunner` when the
    setting is `sdk`, the old method otherwise (B3).
14. T1: unit tests for `BuildParams` (all effort levels, none, `xhigh`, cache
    marks, replay).
15. Record an SSE fixture for the local tests (a short reply from the live
    API or Anthropic's documented event sequence), stored under
    `Forge.Api.Tests/Fixtures`.
16. T3: run both transports against the fixture played back by an
    in-process HTTP handler; assert the same events.
17. T4: assert the captured request headers (`anthropic-version:
    2026-10-21`, no beta header, `Authorization: Bearer` with the
    configured key) and the configured base URL.
18. Build, and run the new tests and the existing runtime tests.

*Exit evidence:* build commit; T1, T3, T4 results; the note from step 9; a
`manual` check that a Forge restart with the default `http` setting still
runs a Claude SDK turn as before. "Built" here is not "done": the live checks
are in Stage 3.

*Recorded 2026-12-05 (Stage 1 build, committed as `0b8195d1`):*
- Package: `Anthropic` 13.17.0, the newest on nuget.org that day.
- Step 9: `xhigh` is sendable. 13.17.0's `Effort` enum has `Xhigh`, and the
  field takes the raw string; T1 checks every level.
- Found while building: the 13.x SDK sends the key as `Authorization: Bearer`,
  not `x-api-key` (design D5). E1 must show the live API accepts it.
- Done early from Stage 2: input tokens are read from the stream's start
  event as well as its delta event. Cache tokens and their cost stay in
  Stage 2.
- Fixture: Anthropic's documented event sequence (message start, a ping,
  three text deltas, message delta with usage, message stop), not a live
  recording, so no money was spent.
- Tests: `ClaudeSdkRunnerTests` 18/18 pass (T1 request shape and every effort
  level, T3 same events on both transports plus a 400 that fails with status,
  message and request id, T4 headers). `WorkstreamAgentOverrideTests`,
  `Phase74ConcurrentDispatchGuardTests`, `Phase58GeneratorCapTests` and
  `CopilotMemoryStoreTests` pass. Three failures in `AgentSalaryAndLedgerTests` (2)
  and `AgentRuntimeTests` (1) are in seeded-data and auth checks that never
  reach the Claude runtime; they match the failures already seen with the
  uncommitted test-factory changes in the working tree.
- `manual` check: not done at build time (it needed a restart and a key);
  passed in Stage 3, restart 1 (ledger row 22495).

## Stage 2 — token counts and cost (P1)

*Result:* tokens and cost on the SDK transport match Anthropic's usage.
*Entry:* Stage 1. *Delivers:* B4, T2.

1. Read input and cache-creation and cache-read tokens from the stream's
   start event, output tokens from its delta events (D8).
2. Compute cost from input, output and cache tokens with the catalog prices.
3. Correct `claude-opus-4-7` in `models.json` to $5 input / $25 output per
   million tokens, citing the source and date.
4. T2: fixture tests for usage, cost, and the error cases (429, 529, 400,
   dropped connection).
5. Run T1–T4.

*Exit evidence:* T2 results; the fixture's usage and the computed cost.

*Recorded 2026-12-05 (Stage 2 build, `ce469e5b`; the endpoint change below
in `eb30f4b7`):*
- Prices: Anthropic's pricing page
  (https://platform.claude.com/docs/en/about-claude/pricing, read
  2026-12-05) lists Opus 4.7 at $5 input / $25 output, 5-minute cache writes
  $6.25 and cache reads $0.50. That is 1.25× and 0.1× input, and Sonnet 4.6
  and Haiku 4.5 follow the same pattern. `models.json` now has Opus 4.7 at
  $5 / $25; Sonnet 4.6 ($3 / $15) and Haiku 4.5 ($1 / $5) were already right.
- Usage: the start event gives input, cache-write and cache-read tokens; the
  delta event gives output and overrides the others when it repeats them.
  Both end events carry the cache tokens, and a failed turn carries the cost
  so far.
- Tests: `ClaudeSdkRunnerTests` 26/26 pass. The new T2 cases check
  - the cost at each rate (fixture: $0.00875 for 25 input, 1,000 cache-write,
    4,000 cache-read and 15 output tokens);
  - that the cache counts stay empty when there are no cache tokens;
  - that input reported only at the start is counted, where the old
    transport counts 0;
  - that 400, 429 and 529 fail with status, message and request ID;
  - that a 429 that clears is retried by the SDK and the turn finishes;
  - that a dropped connection fails as a connection failure;
  - that an error event mid-stream fails the turn and keeps the text and
    tokens so far.
- Rerun after the change: `WorkstreamAgentOverrideTests`,
  `Phase74ConcurrentDispatchGuardTests`, `Phase58GeneratorCapTests`,
  `CopilotMemoryStoreTests` and `ModelCatalogEnrichmentTests` pass, 114/114.
- **Decided 2026-12-05 (operator), built after Stage 2's commit:** the
  direct-invocation endpoint records the runner's cost and cache tokens
  whenever the runner reports a cost above zero. It falls back to the crew's
  stored price (input and output only) otherwise, e.g. for the local stub.
  This applies to every runtime on that endpoint. Copilot turns there are now
  priced from the catalog the way crew runs already were.
  `AgentsEndpoints.LedgerCost` holds the rule. Its tests are
  `ClaudeSdkRunnerTests.Ledger_*`, and the existing priced-crew test in
  `AgentSalaryAndLedgerTests` still passes for the fallback. The finding
  that led to it: crew runs (the queue worker and the story gen-eval loop)
  record the runner's cost and cache tokens in `agent_usage`.
  The direct-invocation endpoint, `POST /api/agents/{agentId}/invocations`,
  does not. It prices every turn at the crew's stored price (the "crew
  salary" rule, Q3 in `docs/forge_implementation.md`) times input and
  output only, and drops the cache tokens. Crews keep the price they were
  created with: new crews default to $15 / $75, and the catalog fix does not
  change an existing crew's price. So before the change an E1 run through
  that endpoint would not have shown the corrected cost.

## Stage 3 — live acceptance (P0)

*Result:* the SDK transport is proven against the live Anthropic API through
the deployed Forge, and becomes the default.
*Entry:* Stages 1 and 2 merged; operator approval to spend on E1/E2 and to
restart Forge.Api. *Delivers:* E1, E2, the default switch.

1. With approval, restart Forge.Api with `ClaudeSdkTransport = sdk`.
2. Create the scratch agent on a crew set to Claude SDK.
3. Run E1 for the three catalog models (no effort, then `low`, then a repeat
   within five minutes); keep the Anthropic request IDs.
4. Compare each `agent_usage` row with Anthropic's returned usage; confirm
   cache-read tokens on the repeat and the Opus 4.7 price.
5. Run E2 (switch to `http`, restart with approval, one call, switch back).
6. Delete the scratch agent.
7. Change the setting's default to `sdk`.

*Exit evidence:* request IDs, `agent_usage` row IDs, the comparison, E2
result, cleanup record. A skipped or failed E check keeps the stage open.

*Prerequisites found 2026-12-05 (operator approved the spend and the four
restarts; nothing run yet):*
- **Key.** The running Forge had no Anthropic key. Forge now reads it at
  startup from the file named by `Forge:Agents:AnthropicApiKeyFile` in
  `appsettings.json` (`%USERPROFILE%\.secrets\agent_subscription`, one
  `name: key` line). `Forge:Agents:AnthropicApiKey` still wins when set.
  Settings → Agent providers → Claude shows whether the key came from the
  file, and never shows the key itself.
- **Endpoint runtime.** `POST /api/agents/{agentId}/invocations` ignored the
  agent's and crew's runtime and always ran Copilot · SDK. It now resolves
  the runtime the way crew runs do (agent override, then crew, then Copilot ·
  SDK) and accepts `reasoningEffort` (otherwise the crew's generator effort).
  Without this, E1 would never have reached the Claude SDK runtime.
- **Backend policy (blocking, operator decision).** `Forge:BackendPolicy` in
  `appsettings.json` allows only `copilot`. On every boot it pins every crew
  to Copilot and clears any agent's `claude` override. The policy was added
  after the Anthropic quota burn of 2026-05-09. E1 needs `claude` in
  `AllowedBackends` while it runs, and the scratch agent's override then
  routes to Claude; crews stay pinned to Copilot either way.
- **Agents mid-turn.** At the first planned restart, Q2 and DC (crew-qa) were
  mid-turn; the operator chose to restart later.

*Recorded 2026-12-05 (Stage 3 run, operator-approved):*
- **Build.** Commit `f2e703d4`, plus the runner's per-turn log line (message ID
  and usage, no text), uncommitted while running and committed in
  `03152f4a`. `Anthropic` 13.17.0. Key
  loaded from the key file (Settings: `apiKeySource: file`).
- **Policy, only during the checks.** Restarts 1 and 2 set
  `Forge__BackendPolicy__AllowedBackends__1=claude` in the server's
  environment (`AllowedBackends` = `copilot, claude`). `appsettings.json`
  was not edited. Restart 3 dropped it, and the policy reads `copilot` again.
- **Fixture.** A scratch crew, `livecheck-claude-sdk`, with no effort, no
  assigned work, a $5 daily budget and a concurrency of 1. A scratch agent,
  `LC-SDK`, with a `claude`/`sdk` override. The system prompt was about 5,000
  tokens of fixed filler, so every model can cache it (minimums: Opus 4.7
  2,048, Sonnet 4.6 1,024, Haiku 4.5 4,096). The user turn was
  "Reply with exactly the word: ok". Calls went through
  `POST /api/agents/LC-SDK/invocations`.
- **Restart 1 (`http`): Stage 1's manual check and E2.** Ledger row 22495:
  `finished`, provider `claude`, 51 input and 6 output tokens, $0.000405,
  which is 51 × $5 + 6 × $25 per million, the corrected Opus price.
  Anthropic's `count_tokens` for the same request gave 51
  (`req_011Chjm62MLiBykhM6HggKrC`). E2 ran here, before E1 rather than after.
  It is the same `http` code path that switching back selects.
- **Restart 2 (`sdk`): E1.** All rows `finished` unless noted.

  | Row | Model | Effort | Anthropic message | Input | Cache write | Cache read | Output | Cost (USD) |
  |---|---|---|---|---|---|---|---|---|
  | 22497 | Opus 4.7 | none | `msg_011ChjmDZBwAGMyUwGWVv5QB` | 22 | 12,274 | 0 | 6 | 0.076972 |
  | 22498 | Opus 4.7 | none, repeat | `msg_011ChjmDhQ3J3UvMY7KWZ9Xp` | 22 | 0 | 12,274 | 6 | 0.006397 |
  | 22499 | Opus 4.7 | low | `msg_011ChjmDrCsUeQgbs7cYcPog` | 22 | 12,274 | 0 | 6 | 0.076972 |
  | 22500 | Sonnet 4.6 | none | `msg_011ChjmDzyxmdVvabdztrWbe` | 13 | 8,877 | 0 | 4 | 0.033388 |
  | 22501 | Sonnet 4.6 | none, repeat | `msg_011ChjmE9ipyBtWgu1PHfjZE` | 13 | 0 | 8,877 | 4 | 0.002762 |
  | 22502 | Sonnet 4.6 | low | `msg_011ChjmEJQxjBtEYsQA82eNx` | 13 | 8,877 | 0 | 4 | 0.033388 |
  | 22503 | Haiku 4.5 | none | `msg_011ChjmET9KeCnnmisoJfd8Y` | 13 | 8,876 | 0 | 4 | 0.011128 |
  | 22504 | Haiku 4.5 | none, repeat | `msg_011ChjmEbqx4CvbagBqjUaw1` | 13 | 0 | 8,876 | 4 | 0.000921 |
  | 22505 | Haiku 4.5 | low | failed: `Anthropic 400: This model does not support the effort parameter. (request req_011ChjmEkaZuUKoqrL2xpXQ7)` | | | | | |

  - **Usage.** Each `agent_usage` row equals the runner's log line for that
    turn. Anthropic's `count_tokens` for the same request equals input plus
    cache tokens: Opus 12,296, Sonnet 8,890, Haiku 8,889.
  - **Cost.** Every cost checks by hand against the pricing page. For
    example, Opus: 22 × $5 + 12,274 × $6.25 + 6 × $25 per million =
    $0.076972.
  - **Cache.** Every repeat within five minutes read the whole prompt from
    the cache. The `low` turns wrote it again: changing the effort starts a
    new cache entry, as Anthropic documents.
  - **Rejected effort.** Haiku 4.5 rejected `low` as the design expected,
    and the turn failed with Anthropic's reason and request ID.
- **Cleanup.** `LC-SDK` and `livecheck-claude-sdk` deleted (agent lookup
  returns 404). Ledger rows 22495–22505 kept as the record. Restart 3 back to
  normal config: policy `copilot`, transport `http` until the default change
  below is deployed.
- **Spend.** About $0.24 across the ten ledger rows. `count_tokens` is free.
- **Found, fixed after the run:** the failed Haiku call recorded an
  estimated 7 input / 1 output tokens ($0.000012), though Anthropic does not
  bill a 400. The dispatcher's failure fallback estimated from characters
  because the runner reported no usage. Now a request Anthropic refuses with
  an API error before any reply starts records 0 tokens and $0
  (`ClaudeSdkRunner.RejectedFailure`, `498ccfbc`; built for both transports,
  only the SDK one remains). A dropped connection with
  no answer keeps the estimate, because whether Anthropic processed it is
  unknown. A reply that fails part-way keeps the usage Anthropic reported.
  Tests: the T2 API-error cases, the HTTP-transport refusal, and the
  dropped-connection estimate.
- **Found, not fixed:**
  - Local sign-in returned a transient 403 once; a retry succeeded.
  - At phone width the whole app shell, not this card, is wider than the
    screen.
- **Step 7.** `ClaudeSdkTransport` defaulted to `sdk` in `03152f4a`, which
  was pushed and deployed by the next restart. Claude turns still need
  `claude` in `Forge:BackendPolicy:AllowedBackends`.

## Stage 4 — remove the old transport (P2)

*Result:* one transport left. *Entry:* Stage 3 accepted and one release in
production without a switch back (the release wait was waived; see below).

1. Delete `RunClaudeSdk`'s hand-written body and `WithClaudeEffort`'s JSON
   path; keep the dispatcher case pointing at `ClaudeSdkRunner`.
2. Delete the `ClaudeSdkTransport` setting and T3's `http` half.
3. Build and run T1, T2, T4.

*Exit evidence:* build commit and test results.

*Recorded 2026-12-05 (Stage 4 build, `498ccfbc`):*
- **Timing.** The operator asked for Stage 4 the same day instead of after
  one release. The switch-back setting is gone, so returning to the old
  transport now means reverting the commit.
- **Removed.**
  - `RunClaudeSdk`'s hand-written request and stream parser; the method now
    checks the key and model, emits `Started` and streams through
    `ClaudeSdkRunner`.
  - The JSON-only helpers: `WithClaudeEffort`, `BackoffMs` and `JsonOpts`.
  - The settings `ClaudeSdkTransport` and `AnthropicApiVersion`. A leftover
    `Forge__Agents__ClaudeSdkTransport` value is ignored.
  - `ClaudeSdkRunner.IsSelected` and its constants.
  - The Settings card's Transport row.
  - The HTTP halves of T3 and T4, the HTTP refusal test, and the
    `WithClaudeEffort` test; T1 covers effort.
- **Defaults unchanged, now pinned by `AgentRuntimeDefaultsTests`.**
  - `AgentRunnerOptions` and a new `AgentContext` default to Copilot · SDK.
  - A direct invocation with no agent or crew runtime resolves to Copilot ·
    SDK.
  - The shipped `appsettings.json` backend policy pins crews to `copilot`
    and allows only `copilot`; with no policy configured, the fallback is
    the same.
- **Claude CLI still works.**
  - `AgentRuntimeDefaultsTests` runs a Claude · CLI turn through the
    dispatcher against a stand-in `claude` script. It checks the turn starts,
    streams the script's answer and finishes. It also checks the arguments
    (`--print`, `--model claude-opus-4-7`, `--effort high`) and that the
    instructions and prompt arrive on stdin.
  - The installed CLI (2.1.337) lists every flag Forge passes: `--print`,
    `--model`, `--effort`, `--disallowedTools`, `--output-format`,
    `--include-partial-messages` and `--resume`.
- **Tests.** 128 of 129 pass across `AgentRuntimeDefaultsTests`,
  `ClaudeSdkRunnerTests`, `WorkstreamAgentOverrideTests`,
  `ClaudeCliAuthProbeTests`, `AnthropicApiKeyFileTests`,
  `Phase74ConcurrentDispatchGuardTests`, `Phase58GeneratorCapTests`,
  `CopilotMemoryStoreTests`, the backend-policy tests and
  `AgentRuntimeTests`. The one failure, `PauseAgent_Without_PO_Returns_403`,
  fails the same way without this change: it comes from the uncommitted
  test-factory edits in the working tree.
- **Deployed.** Pushed to `origin/main` and Forge.Api restarted on it at
  20:14 on 2026-12-05, with the operator's approval; the build had no
  errors. Checked on the running server afterwards:
  - the backend policy reads `copilot` only;
  - all eight crews are Copilot · SDK;
  - Settings → Agent providers → Claude reports the key from the file and
    the Claude CLI signed in, and no longer reports a transport.
- **Not run live.** No Claude turn ran on `498ccfbc`: the shipped policy
  blocks Claude and no spend was approved. The SDK path itself is unchanged
  from the live-accepted build. The $0 refused-request rule is proven by the
  T2 API-error tests only.

## Status

| Stage | Commit | Design | Built | Local tests | Live acceptance | Deployed |
|---|---|---|---|---|---|---|
| 1 | `0b8195d1` | done | built | T1, T3, T4 pass | `manual` check passed 2026-12-05 | yes |
| 2 | `ce469e5b`, `eb30f4b7` | done | built | T1–T4 pass | E1 usage and cost passed 2026-12-05 | yes |
| 3 | `f2e703d4`, `03152f4a` | done | default switched to `sdk` | T1–T4 pass | E1, E2 passed 2026-12-05 | yes |
| 4 | `498ccfbc` | done | built (old transport removed) | T1–T4 and defaults tests pass | none required; deployed config checked; no Claude turn run on this build | yes, 2026-12-05 20:14 |

### Follow-ups (outside this plan)

- Optional live recheck of the $0 refused-request rule: one Haiku 4.5 call
  with effort `low`. Needs `claude` allowed in the policy, a restart and the
  operator's approval to spend.
- At phone width the whole app shell is wider than the screen (predates this
  work).
- Thinking (design D9), tools (Phase 13.4a) and adding newer models to the
  catalog each need their own design.