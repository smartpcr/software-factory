# Claude SDK runtime on the official Anthropic C# SDK — design

Status: **done and deployed 2026-12-05.** The SDK transport, token counts
and cost are built, tested and live-accepted (E1, E2). The old hand-written
transport and its setting were removed the same day at the operator's request
(B6), so the Claude SDK runtime has one transport. The last commit,
`498ccfbc`, is on `origin/main` and running in Forge.Api. Copilot remains
every agent's default runtime. See [Final state](#final-state-2026-12-05).
Companion plan:
[claude-sdk-runtime-implementation-plan.md](claude-sdk-runtime-implementation-plan.md).

## Summary

Forge can run an agent on Anthropic in two ways. The **Claude CLI** runtime
starts `claude --print` and gets tools from the CLI. The **Claude SDK** runtime
is named after the SDK it was meant to use, but it does not use one: it is
about 190 lines of hand-written `HttpClient` code in
`AgentRunnerDispatcher.RunClaudeSdk` that posts to `/v1/messages`, reads the
server-sent-event stream line by line, and retries on its own.

This design replaces that hand-written transport with Anthropic's official C#
SDK (NuGet package `Anthropic`, 13.17.0 at the time of writing) while keeping
everything the rest of Forge sees the same. It also fixes the cost the runtime
reports, and it records what stays out of scope, chiefly tools.

## Vocabulary

- **Runtime** — one way of running an agent turn: Copilot SDK, Copilot CLI,
  Claude CLI or Claude SDK. Each crew and agent picks a provider (`backend`)
  and a way of calling it (`invokeMode`). The pair selects the runtime.
- **Agent event** — what every runtime emits to the rest of Forge:
  `Started`, `Token` (a piece of the reply), `Finished` (with token counts and
  cost) or `Failed` (with a reason). The gen-eval loop, the transcript and
  the cost ledger only see these events, so a runtime can change inside
  without anything else changing.
- **Reasoning effort** — how hard the model works on a turn (`low`, `medium`,
  `high`, `xhigh`, `max`). Forge passes it in `AgentContext.ReasoningEffort`;
  a crew sets it (Phase 113) and a workstream can override it per turn
  (Phase 112).
- **Prompt cache** — Anthropic keeps a prefix of the request for five minutes.
  A later request with the same prefix costs about a tenth for that part. The
  runtime marks the agent's instructions and its previous turns as cacheable.
- **API version** — the `anthropic-version` header. The runtime sent
  `2023-06-01` before this change; it now sends `2026-10-21`, the version the
  SDK's 13.x releases send.

## Final state (2026-12-05)

What the Claude SDK runtime does now, on commit `498ccfbc`:

| Area | Now | Where |
|---|---|---|
| Transport | Anthropic's C# SDK (`Anthropic` 13.17.0, pinned); one client per turn on the HTTP client factory's pooled connection. The hand-written transport is gone. | `Agents/ClaudeSdkRunner.cs`, `AgentRunnerDispatcher.RunClaudeSdk` |
| API version and key | `anthropic-version: 2026-10-21`; key sent as `Authorization: Bearer`; no beta header | the SDK (T4) |
| Key source | Read at startup from the file named by `Forge:Agents:AnthropicApiKeyFile` (`%USERPROFILE%\.secrets\agent_subscription`); an explicit `AnthropicApiKey` wins. Settings shows where the key came from, never the key. | `AnthropicApiKeyFile.cs`, `Program.cs`, `appsettings.json` |
| Retries | The SDK's, honouring `retry-after`; attempt count from `MaxRetries` | D4 |
| Prompt cache | Agent instructions and the last earlier turn marked `ephemeral`, as before | D6 |
| Effort | `OutputConfig.Effort`, every level including `xhigh`; a level a model rejects fails the turn with Anthropic's reason | D7 |
| Tokens and cost | Input and cache tokens from the start event, output from the delta; priced at the catalog rates with cache writes at 1.25× and reads at 0.1× input; Opus 4.7 at $5 / $25 | D8 |
| Refused request | An API error before any reply records 0 tokens and $0 | `ClaudeSdkRunner.RejectedFailure` |
| Direct invocation | `POST /api/agents/{agentId}/invocations` runs the agent's runtime (agent override, then crew, then Copilot · SDK), accepts `reasoningEffort`, and records the runner's cost and cache tokens | `AgentsEndpoints.ResolveRuntime`, `LedgerCost` |
| Settings | The Claude card shows a CLI panel (sign-in from `claude auth status`) and an SDK panel (key source) | `AgentProvidersPanel.tsx` |
| Defaults | Every crew and new agent runs Copilot · SDK. The shipped backend policy allows only `copilot`, so no Claude turn runs until an operator adds `claude` to `Forge:BackendPolicy:AllowedBackends`. | `appsettings.json`, `AgentRuntimeDefaultsTests` |
| Claude CLI runtime | Unchanged: `claude --print` with model, effort and the prompt on stdin | `AgentRuntimeDefaultsTests` |
| Undo | No setting any more; reverting `498ccfbc` brings back the hand-written transport | B6 |

**Delivery record.** All on `main`, pushed to `origin/main`:

| Commit | What it delivered |
|---|---|
| `0b8195d1` | Stage 1: SDK transport behind a setting (B1, B2, B3; T1, T3, T4) |
| `ce469e5b` | Stage 2: cache tokens and their cost, Opus 4.7 price (B4; T2) |
| `eb30f4b7` | Direct invocations record the runner's cost and cache tokens (D8) |
| `f2e703d4` | Direct invocations run the agent's runtime; key file; Claude sign-in in Settings |
| `03152f4a` | Stage 3: live evidence recorded, SDK made the default transport |
| `498ccfbc` | Stage 4: old transport removed (B6); refused requests at $0; defaults pinned by tests |

**Deployed.** Forge.Api was restarted on `498ccfbc` at 20:14 on 2026-12-05
with the operator's approval. After the restart: the backend policy reads
`copilot` only, all eight crews are Copilot · SDK, Settings reports the key
from the file and the Claude CLI signed in, and the transport field is gone.
No Claude turn ran on this build: the shipped policy blocks Claude, and no
spend was approved for it.

**Still open** (none blocks this design):
- The $0 refused-request rule is proven by local tests only; a one-call
  live recheck (Haiku 4.5 with effort `low`) would need `claude` allowed, a
  restart and a little spend.
- At phone width the whole app shell, not the Claude card, is wider than the
  screen. It predates this work.
- Thinking (D9), tools (Phase 13.4a) and the newer models stay out of scope.

## Where things stood before this change (verified 2026-12-05)

| Area | Before | Source |
|---|---|---|
| Transport | Raw `HttpClient`, `POST /v1/messages`, `stream: true`, line-by-line SSE parse | `AgentRunnerDispatcher.RunClaudeSdk` |
| Reply | Only `content_block_delta` text becomes `Token` events | same |
| Token counts | Read from `message_delta.usage` only; cache tokens not read | same |
| Retries | Own loop: connection errors and 429/503/529, `MaxRetries` attempts, own backoff; ignores `retry-after` | same |
| Prompt cache | Agent instructions and the last earlier turn marked `ephemeral`; sends the old `prompt-caching-2024-07-31` beta header, no longer needed | same |
| Memory | Earlier turns replayed into `messages` | same |
| Effort | `output_config.effort` when chosen (added 2026-12-05) | `WithClaudeEffort` |
| Thinking | Not requested; thinking stream not read | same |
| Tools | None: the runtime is text-only (UI says "until Phase 13.4a") | `CrewsView.tsx` |
| Models | `claude-opus-4-7`, `claude-sonnet-4-6`, `claude-haiku-4-5-20251001` | `Agents/Models/models.json` |
| Prices | Opus 4.7 listed at $15 / $75 per million tokens; Anthropic's price is $5 / $25 | `models.json` vs Anthropic's price table |
| Tests | No test exercises the runtime end to end | `Forge.Api.Tests` |
| Use | All four crews run Copilot SDK; the workstream override switches Claude to the CLI, not the SDK | Crews view, `WorkstreamAgentOverrides.Apply` |

The last row mattered for priority: almost nothing ran on this runtime, so the change is low risk, and its value is in making the runtime
correct and maintainable before anything depends on it.

## A. What we want to achieve

### Problem

The hand-written transport repeats work the SDK already does: request shapes,
stream parsing, retries that honour `retry-after`, typed errors. Each new API
feature (effort, thinking, the 2026-10-21 version) has to be added by hand and
can be added wrongly without a compile error. Its reported cost is also wrong
for Opus 4.7, and it may under-count input tokens.

### Audience

Operators who pick a runtime for a crew, reviewers of runtime changes, and
engineers who maintain `AgentRunnerDispatcher`.

### Outcomes

| ID | Outcome | Observable result |
|---|---|---|
| O1 | Claude SDK turns call Anthropic through the official `Anthropic` package, with the same agent events as today | A Claude SDK turn streams its reply as `Token` events and ends in `Finished` or `Failed`, as now |
| O2 | The chosen effort reaches Anthropic through the SDK's typed request, including `xhigh` | The request carries the effort; a level a model rejects fails the turn with Anthropic's reason |
| O3 | The runtime sends a current API version on purpose | Requests carry `anthropic-version: 2026-10-21`, and nothing in the request breaks under it |
| O4 | Token counts and cost are right | Input, output and cache tokens match Anthropic's usage; Opus 4.7 is priced at $5 / $25 |
| O5 | The change can be undone without a deploy | A setting switches back to the hand-written transport for one release. *Held through E2, then retired at Stage 4 by the operator; undo is now a revert of `498ccfbc`.* |

### Non-goals

- **Tools.** The runtime stays text-only. Giving it tools needs a tool loop
  and a tool set (Phase 13.4a); moving the transport does not provide them.
- **Thinking.** Turning on adaptive thinking and showing it in the Summary
  tab is listed as deferred work (D9), not part of this change.
- Amazon Bedrock, Google Vertex AI, Microsoft Foundry and Managed Agents.
- The Claude CLI, Copilot SDK and Copilot CLI runtimes.
- Adding new models to the catalog (Opus 5.5, Sonnet 5.5, Fable 5.2).

## B. How we get there

### Decisions

**D1 — Use the official `Anthropic` NuGet package, pinned.**
*Choice:* reference `Anthropic` 13.17.0 (or the newest 13.x at build time)
from `Forge.Api`, pinned like the Copilot SDK.
*Why:* typed request and response types catch shape errors at compile time;
streaming, retries and error types are maintained upstream; new API features
arrive as properties instead of hand-built JSON.
*Tradeoff:* a new dependency that versions quickly. Pinning keeps upgrades
deliberate.
*Supports:* O1, O2, O3. *Verified by:* T1, T4.

**D2 — Keep the agent-event contract; put the SDK code in its own class.**
*Choice:* a new `ClaudeSdkRunner` produces the same `AgentEvent` sequence.
The dispatcher's `(Claude, Sdk)` case calls it.
*Why:* nothing outside the runtime changes, so the gen-eval loop, transcript,
cost ledger and UI need no edits.
*Tradeoff:* none of the SDK's richer events (thinking, stop reasons) reach
Forge yet; that waits for D9.
*Supports:* O1. *Verified by:* T2, T3.

**D3 — Keep the old transport behind a setting for one release.**
*Choice:* `Forge:Agents:ClaudeSdkTransport` = `sdk` or `http`. The default
is `http` until the live checks (Stage 3) pass, then `sdk`; any other value
also means `http`.
*Why:* an operator can switch back without a deploy if the SDK behaves
differently against the live API.
*Tradeoff:* two code paths for one release; the old one is deleted in the
release after acceptance (P6 in the plan).
*Supports:* O5. *Verified by:* T3, E2.
*Outcome:* E2 passed and the setting defaulted to `sdk` after Stage 3. The
operator then asked for Stage 4 the same day, so the release-long fallback
was dropped and the setting removed (`498ccfbc`).

**D4 — Let the SDK retry; map its errors to `Failed`.**
*Choice:* set the client's `MaxRetries` from `AgentRunnerOptions.MaxRetries`
and drop the hand-written loop. Catch the SDK's typed exceptions (rate limit,
5xx, other API errors, connection errors, most specific first) and turn each
into a `Failed` event with the status and Anthropic's message.
*Why:* the SDK honours `retry-after` and `x-should-retry`, which the
hand-written loop does not.
*Tradeoff:* retry timing is no longer Forge's own backoff; the attempt count
stays the same setting.
*Supports:* O1. *Verified by:* T2.

**D5 — Send API version `2026-10-21`.**
*Choice:* accept the version the 13.x SDK sends.
*Why:* `2026-10-21` breaks requests that send `temperature`, `top_p` or
`top_k`, or `citations` on user text. This runtime sends none of them, so no
request changes.
The 13.x SDK also sends the API key as `Authorization: Bearer <key>` instead
of `x-api-key` (stated on the SDK's `ClientOptions.ApiKey`; seen in T4).
*Tradeoff:* none expected. If the live check shows a problem, the SDK lets the
version be set back explicitly. E1 is the first proof that the live API
accepts the bearer form with Forge's key.
*Supports:* O3. *Verified by:* T4, E1.

**D6 — Mark the same two cache breakpoints; drop the old beta header.**
*Choice:* `CacheControlEphemeral` on the agent-instructions block and on the
last earlier turn, as today. Prompt caching needs no beta header.
*Why:* keeps today's cache savings.
*Supports:* O1, O4. *Verified by:* T1, E1 (cache-read tokens above zero on a
repeated turn).

**D7 — Pass effort through the typed `OutputConfig`, including `xhigh`.**
*Choice:* set `OutputConfig.Effort` from `AgentContext.ReasoningEffort`,
trimmed and lower-cased. Confirmed 2026-12-05 against 13.17.0: the `Effort`
enum has `Low`, `Medium`, `High`, `Xhigh` and `Max`, and the field also takes
the raw string, so every level is sent as chosen (T1 checks `xhigh`). A level
a model does not take comes back as a 400, which fails the turn with
Anthropic's reason.
*Why:* the effort must never be silently lost.
*Supports:* O2. *Verified by:* T1.

**D8 — Count tokens from the whole stream and fix the Opus 4.7 price.**
*Choice:* read input and cache tokens from `message_start` and output tokens
from `message_delta`; correct `claude-opus-4-7` in `models.json` to
$5 / $25. Price each count at its own rate. Anthropic's `input_tokens`
leaves out the cached part of the prompt, so cache writes are added at 1.25×
input (5-minute lifetime) and cache reads at 0.1× input. Those are the rates
for the three catalog models on Anthropic's pricing page, read 2026-12-05.
The cache counts go on the end event's existing `CacheWriteTokens` and
`CacheReadTokens` fields, which crew runs already store in `agent_usage`.
*Found while building, and changed:* the direct-invocation endpoint
(`POST /api/agents/{agentId}/invocations`) priced turns at the crew's stored
price times input and output tokens only (Q3's crew-salary rule) and dropped
cache tokens. It now records the runner's cost and cache tokens whenever the
runner reports a cost, and falls back to the crew price otherwise
(`AgentsEndpoints.LedgerCost`). This applies to every runtime on that
endpoint. Operator decision 2026-12-05; see the plan's Stage 2 record.
*Why:* today's parser reads input tokens only from `message_delta`; if
Anthropic reports them only at the start, input is counted as zero. The
recorded capture in E1 settles which.
*Supports:* O4. *Verified by:* T2, E1.

**D9 — Defer thinking (not built here).**
Adaptive thinking would let effort shape the model's reasoning on Opus 4.7 and
Sonnet 4.6, which run without thinking unless asked. It raises cost, and the
reasoning must be streamed to the transcript as the Copilot runtime does.
It gets its own design when wanted.

### Deliverables

| ID | Result | How | Files | Depends on | Priority | Done when |
|---|---|---|---|---|---|---|
| B1 | Forge can call Anthropic through the SDK | Add the pinned package; build an `AnthropicClient` per turn from `AnthropicApiKey`, `AnthropicBaseUrl`, `MaxRetries` and `WallClockBudget`, on the HTTP client factory's pooled connection, so a changed setting applies on the next turn without a restart | `Directory.Packages.props`, `Forge.Api.csproj`, `Agents/ClaudeSdkRunner.cs` | — | P0 | Builds; a captured request carries the configured key and endpoint (T4) |
| B2 | Claude SDK turns run on the SDK with today's events | `ClaudeSdkRunner`: build `MessageCreateParams` (model, max tokens, cached instructions, replayed turns with the cache mark, effort); stream with `CreateStreaming`; text deltas become `Token`; usage becomes `Finished`; SDK errors become `Failed` | `Agents/ClaudeSdkRunner.cs` (new), `AgentRunnerDispatcher.cs` | B1 | P0 | T1, T2 pass |
| B3 | Switch back without a deploy | `ClaudeSdkTransport` setting; dispatcher picks `ClaudeSdkRunner` or the old method | `AgentRunnerOptions.cs`, `AgentRunnerDispatcher.cs` | B2 | P0 | T3 passes. *Done, then removed by B6.* |
| B4 | Correct tokens and cost | Usage from `message_start` + `message_delta`, cache tokens included; Opus 4.7 price fixed | `ClaudeSdkRunner.cs`, `models.json` | B2 | P1 | T2 passes; E1 matches Anthropic's usage |
| B5 | Proof | Unit, fixture and live checks below | `Forge.Api.Tests` | B2–B4 | P0 | Section C passes |
| B6 | One transport left | Delete the hand-written method and the setting | `AgentRunnerDispatcher.cs`, `AgentRunnerOptions.cs` | E2 accepted, one release later (wait waived by the operator 2026-12-05) | P2 | Build and T1–T4 pass without it. *Done in `498ccfbc`.* |

## C. How we prove it

### Local tests

| ID | Proves | Deliverable | What it checks |
|---|---|---|---|
| T1 | The request is built as today, plus effort | B2, D6, D7 | Model, max tokens, instructions with the cache mark, replayed turns with the mark on the last one, `OutputConfig.Effort` for each level, `xhigh` included or refused with a clear reason, no effort when none is chosen |
| T2 | Stream and errors map to the same events | B2, B4, D4 | Against a recorded SSE fixture played back by an in-process HTTP handler (no network): the text becomes the same `Token` sequence as the old parser produced; `Finished` carries input, output and cache tokens and the cost; 429, 529, 400 and a dropped connection become `Failed` with the status and message |
| T3 | The setting chooses the transport | B3 | `sdk` runs `ClaudeSdkRunner`; `http` runs the old method; both give the same events for the same fixture. *Since Stage 4, only the SDK half remains.* |
| T4 | Client and version | B1, D5 | A captured request goes to the configured base URL with `Authorization: Bearer <configured key>`, `anthropic-version: 2026-10-21` and no beta header; the `http` transport still sends its own version and beta header. *Since Stage 4, only the SDK half remains.* |

### Live checks against Anthropic (E)

These call the real API with Forge's configured key and cost money. They run
only with the operator's approval.

**E1 — one turn per catalog model, through the deployed API**
- *Given:* Forge.Api running the new build on the host; `ClaudeSdkTransport =
  sdk`; a scratch agent on a crew set to Claude SDK; models `claude-opus-4-7`,
  `claude-sonnet-4-6`, `claude-haiku-4-5-20251001`.
- *When:* for each model, invoke the agent through `POST /api/agents/{agentId}/invocations`
  with a short fixed prompt, first with no effort and then with `low`; repeat
  the first call within five minutes.
- *Then:* each turn streams text and ends in `Finished`; the usage in the
  `agent_usage` row matches the `usage` Anthropic returned (logged request ID
  kept); the repeated call shows cache-read tokens above zero; Opus 4.7 cost
  uses $5 / $25; Haiku 4.5 with `low` fails with Anthropic's "effort not
  supported" reason (expected), the others succeed.
- *Cleanup:* delete the scratch agent; the usage rows stay as the record.

**E2 — switch back**
- *Given:* as E1.
- *When:* set `ClaudeSdkTransport = http`, restart, repeat one E1 call.
- *Then:* the turn succeeds through the old transport with the same events.
- *Cleanup:* set it back to `sdk` and restart.
- *Result:* passed 2026-12-05 (plan Stage 3, restart 1). The setting was
  removed at Stage 4, so E2 can no longer be run.

### Evidence to record

For each run: build commit, package version, the test names and results, the
E1/E2 request IDs and `agent_usage` row IDs, and the cleanup. A skipped or
failed E check keeps the change open; a local pass alone is not acceptance.

### Scope of the guarantee

The evidence covers the three catalog models, text-only turns and the
Claude API endpoint for the tested build. It says nothing about thinking,
tools, other platforms or models outside the catalog.