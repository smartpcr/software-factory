# Claude SDK runtime on the official Anthropic C# SDK — implementation plan

Status: **plan** (nothing built). Design:
[claude-sdk-runtime-design.md](claude-sdk-runtime-design.md). Outcome (O),
decision (D), deliverable (B), test (T) and live-check (E) IDs refer to the
design.

## Order and dependencies

```
Stage 1 (B1, B2, B3, local tests) ──► Stage 2 (B4 accounting) ──► Stage 3 (E1, E2 live)
                                                                     │
                                              one release later ──► Stage 4 (B6 remove old path)
```

- **Build dependencies:** B2 needs B1; B3 and B4 need B2; B6 needs E2
  accepted and one release in production.
- **Runtime prerequisite:** an Anthropic API key in
  `Forge:Agents:AnthropicApiKey`. Without it every Claude SDK turn fails, as
  today.
- **Enabling:** `ClaudeSdkTransport` defaults to `sdk` once Stage 3 passes.
  Until then it defaults to `http`, so a merged Stage 1 changes nothing for a
  running Forge.
- **Priority:** P0 = Stages 1 and 3, P1 = Stage 2, P2 = Stage 4. Priority
  sets order only; every stage keeps its completion criteria.

## Stage 1 — SDK transport behind a setting (P0)

*Result:* a Claude SDK turn can run on the official SDK with the same agent
events, chosen by a setting that defaults to the old transport.
*Entry:* none. *Delivers:* B1, B2, B3, T1, T3, T4.

1. Add the `Anthropic` package, pinned to the newest 13.x, with a comment on
   why it is pinned (D1).
2. Register one `AnthropicClient` in DI from `AnthropicApiKey`,
   `AnthropicBaseUrl` and `MaxRetries`, with the runner's timeout (B1).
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
16. T3: run both transports against the fixture served by a local test
    server; assert the same events.
17. T4: assert the captured request headers (`anthropic-version:
    2026-10-21`, no beta header) and the client's key and base URL.
18. Build, and run the new tests and the existing runtime tests.

*Exit evidence:* build commit; T1, T3, T4 results; the note from step 9; a
`manual` check that a Forge restart with the default `http` setting still
runs a Claude SDK turn as before. "Built" here is not "done": the live checks
are in Stage 3.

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

## Stage 4 — remove the old transport (P2)

*Result:* one transport left. *Entry:* Stage 3 accepted and one release in
production without a switch back.

1. Delete `RunClaudeSdk`'s hand-written body and `WithClaudeEffort`'s JSON
   path; keep the dispatcher case pointing at `ClaudeSdkRunner`.
2. Delete the `ClaudeSdkTransport` setting and T3's `http` half.
3. Build and run T1, T2, T4.

*Exit evidence:* build commit and test results.

## Status

| Stage | Design | Built | Local tests | Live acceptance |
|---|---|---|---|---|
| 1 | done | not started | — | — |
| 2 | done | not started | — | — |
| 3 | done | — | — | not started |
| 4 | done | not started | — | — |