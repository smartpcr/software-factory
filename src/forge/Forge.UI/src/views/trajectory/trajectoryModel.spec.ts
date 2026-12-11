// The trajectory model turns transcript events into iterations → agent runs →
// steps → records. Payload shapes are the ones the 6.6-e2e workstream's
// generator (DC) and evaluator (Q2) really emitted.

import { describe, expect, it } from 'vitest';
import type { TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';
import {
  barLabel, batchFamily, buildTrajectory, commandActivity, findLedgerRecord, firstEventId, mergeEvents, normalizeKind, recordMatches, recordOverlaps, toolCallSummary, toolFamily, toolTally,
} from './trajectoryModel';

let id = 100;
const T0 = Date.parse('2026-12-04T00:20:00Z');
const ev = (kind: string, sec: number, payload: Record<string, unknown> = {}): TaskTranscriptEvent => ({
  id: id++, workItemId: 'ws-6-6-e2e', kind, at: new Date(T0 + sec * 1000).toISOString(), payload,
});
const gen = (extra: Record<string, unknown> = {}) => ({ invocationId: 'inv-gen', role: 'generator', agentId: 'DC', crewId: 'crew-qa', ...extra });
const evl = (extra: Record<string, unknown> = {}) => ({ invocationId: 'inv-eval', role: 'evaluator', agentId: 'Q2', crewId: 'crew-qa', ...extra });

function iteration(): TaskTranscriptEvent[] {
  return [
    ev('task.iteration.started', 0, { iter: 1, generatorAgentId: 'DC', evaluatorAgentId: 'Q2' }),
    ev('task.prompt', 1, { agentId: 'DC', role: 'generator', model: 'claude-opus-5.5', systemPrompt: 'You are DC.', userPrompt: 'Build stage 6.6 e2e.', iter: 1 }),
    ev('task.memory.resumed', 1, { role: 'generator', agentId: 'DC', resumeSession: true, priorTurns: 0, iter: 1 }),
    ev('task.started', 2, gen()),
    ev('task.reasoning', 6, gen({ text: 'I need the record' })),
    ev('task.reasoning', 7, gen({ text: ' format first.' })),
    ev('task.token', 8, gen({ text: 'Writ' })),
    ev('task.token', 8, gen({ text: 'ing the feature file.' })),
    ev('task.token', 9, gen({ text: 'Writing the feature file.' })),
    ev('task.toolcall', 9, gen({ toolName: 'powershell', toolCallId: 'c1', toolPayload: '{"command":"go test ./...","description":"Run the e2e tests"}' })),
    ev('task.toolresult', 21, gen({ toolCallId: 'c1', toolPayload: '{"content":"ok  harness/e2e 11.9s"}', durationMs: 11900 })),
    ev('task.token', 25, gen({ text: 'Done.' })),
    ev('task.finished', 26, gen({ inputTokens: 1200000, outputTokens: 31000, cacheReadTokens: 1100000, reasoningTokens: 6000, costUsd: 60.75 })),
    ev('task.test-gate.passed', 40, { gateStage: 'test', durationSec: 12.5, testCommand: 'go test ./...', logUrl: '/api/workstreams/ws/logs/test-1.log' }),
    ev('task.started', 41, evl()),
    ev('task.token', 50, evl({ text: '{"score":70}' })),
    ev('task.finished', 51, evl({ inputTokens: 299415, outputTokens: 2228, costUsd: 0.93 })),
    ev('task.iteration.scored', 52, { iter: 1, score: 70, verdict: 'iterate', totalCostUsd: 61.68 }),
    ev('task.iteration.iterated', 52, { iter: 1, score: 70, notes: 'The lab scenario is missing.' }),
  ];
}

describe('buildTrajectory', () => {
  it('groups an iteration into agent runs, steps and records', () => {
    const traj = buildTrajectory(iteration());
    expect(traj.turns).toHaveLength(1);
    const turn = traj.turns[0];
    expect([turn.label, turn.score, turn.verdict, turn.costUsd]).toEqual(['Iteration 1', 70, 'iterate', 61.68]);
    expect(turn.groups.map((g) => [g.kind, g.role, g.agentId])).toEqual([
      ['agent', 'generator', 'DC'],
      ['forge', null, null],
      ['agent', 'evaluator', 'Q2'],
      ['forge', null, null],
    ]);

    const [genRun, gates, evalRun, verdicts] = turn.groups;
    expect(genRun.model).toBe('claude-opus-5.5');
    expect(genRun.finished).toBe(true);
    expect(genRun.usage).toMatchObject({ input: 1200000, output: 31000, cacheRead: 1100000, reasoning: 6000, costUsd: 60.75 });
    expect(genRun.steps.map((s) => [s.index, s.records.map((r) => r.kind)])).toEqual([
      [0, ['prompt', 'context']],
      [1, ['assistant', 'tool']],
      [2, ['assistant']],
    ]);
    expect(gates.steps[0].records.map((r) => r.kind)).toEqual(['gate']);
    expect(evalRun.usage?.costUsd).toBe(0.93);
    expect(verdicts.steps[0].records.map((r) => [r.kind, r.title, r.output])).toEqual([
      ['verdict', 'Verdict: iterate', 'The lab scenario is missing.'],
    ]);
    expect(traj.records.map((r) => r.index)).toEqual(traj.records.map((_, i) => i + 1));
  });

  it('keeps an answer\'s reasoning and reply in one record, timed from when the model was asked', () => {
    const answer = buildTrajectory(iteration()).turns[0].groups[0].steps[1].records[0];
    expect(answer.thinking).toBe('I need the record format first.');
    expect(answer.output).toBe('Writing the feature file.');
    expect(answer.preview).toBe('Writing the feature file.');
    // Asked when the run started (2 s), first output at 6 s, reply at 8 s, done at 9 s.
    expect([answer.startedAt! - T0, answer.firstOutputAt! - T0, answer.replyAt! - T0, answer.endedAt! - T0]).toEqual([2000, 6000, 8000, 9000]);
    expect(answer.durationMs).toBe(7000);
    // The next answer was asked when the tool result came back.
    const next = buildTrajectory(iteration()).turns[0].groups[0].steps[2].records[0];
    expect(next.startedAt! - T0).toBe(21000);
  });

  it('pairs a tool call with its result, and a gate gets its start from its duration', () => {
    const traj = buildTrajectory(iteration());
    const tool = traj.records.find((r) => r.kind === 'tool')!;
    expect([tool.title, tool.preview, tool.status, tool.durationMs, tool.output]).toEqual(['powershell', 'Run the e2e tests', 'ok', 11900, 'ok  harness/e2e 11.9s']);
    expect(tool.events).toHaveLength(2);
    const gate = traj.records.find((r) => r.kind === 'gate')!;
    expect([gate.status, gate.durationMs, gate.endedAt! - gate.startedAt!, gate.logUrl]).toEqual(['ok', 12500, 12500, '/api/workstreams/ws/logs/test-1.log']);
  });

  it('draws Forge bookkeeping between iterations as timed spans on the Forge lane', () => {
    // harness:DSH-M5 implementation-plan.md iteration 1: the verdict's commit
    // waited 6 m 40 s on the git lock, then the plan reconcile took about 2 min.
    const traj = buildTrajectory([
      ...iteration(),
      ev('task.plan-doc.committed', 452, { iter: 1, step: 'post-eval', durationMs: 400_000, note: 'Committed this iteration\'s doc.' }),
      ev('task.plan-doc.reconciled', 570, { iter: 1, durationMs: 118_000, note: 'Reconciled the workstreams.' }),
    ]);
    const spans = traj.records.filter((r) => r.kind === 'bookkeeping');
    expect(spans.map((r) => [r.title, r.durationMs, r.endedAt! - r.startedAt!])).toEqual([
      ['plan-doc commit', 400_000, 400_000],
      ['plan-doc reconcile', 118_000, 118_000],
    ]);
    expect(spans.map((r) => barLabel(r))).toEqual(['plan-doc commit · 6m 40s', 'plan-doc reconcile · 1m 58s']);
    expect(barLabel({ ...spans[0], durationMs: 900 })).toBeNull();
  });

  it('gives the failed first attempt of a retried test gate its own span', () => {
    // 4.6 iteration 1: attempt 1 failed after 42.8 s, the retry failed after 38.4 s.
    const traj = buildTrajectory([
      ev('task.build-gate.passed', 20, { gateStage: 'build', durationSec: 20.2, buildCommand: 'dotnet build OpaNet.sln' }),
      ev('task.test-gate.flake-retry', 64, { gateStage: 'test', attempt1ExitCode: 1, attempt1DurationSec: 42.8, attempt1ErrorSummary: 'undefined function trim', reason: 'attempt-1 failed; running one retry' }),
      ev('task.test-gate.failed', 102, { gateStage: 'test', durationSec: 38.4, exitCode: 1 }),
    ]);
    const gates = traj.records.filter((r) => r.kind === 'gate');
    expect(gates.map((r) => [r.title, r.status, r.durationMs])).toEqual([
      ['build-gate.passed', 'ok', 20200], ['test-gate.flake-retry', 'error', 42800], ['test-gate.failed', 'error', 38400],
    ]);
    expect(gates[1].endedAt! - gates[1].startedAt!).toBe(42800);
    expect(gates[1].output).toBe('undefined function trim');
  });

  it('draws a run from the thinned timeline when its events are not loaded', () => {
    // The loaded window holds only the end of the run; the timeline holds the
    // run's other events and the first and last fragment of each answer.
    const full = iteration();
    const loaded = full.slice(-6);
    // Server thinning: the reply run Writ / ing the feature file. / (whole) keeps its first and last fragment.
    const timeline = full.filter((e) => (e.payload as { text?: string }).text !== 'ing the feature file.');
    expect(timeline).toHaveLength(full.length - 1);
    const merged = mergeEvents(timeline, loaded);
    expect(merged.map((e) => e.id)).toEqual([...new Set([...timeline, ...loaded].map((e) => e.id))].sort((a, b) => a - b));
    const lanes = buildTrajectory(merged).records;
    const whole = buildTrajectory(full).records;
    expect(lanes.map((r) => [r.kind, r.startedAt, r.endedAt])).toEqual(whole.map((r) => [r.kind, r.startedAt, r.endedAt]));
    expect(buildTrajectory(loaded).records.some((r) => r.kind === 'tool')).toBe(false);
  });

  it('marks a call without a result as running and a failed call as an error', () => {
    const traj = buildTrajectory([
      ev('task.started', 0, gen()),
      ev('task.toolcall', 1, gen({ toolName: 'view', toolCallId: 'a', toolPayload: '{"path":"README.md"}' })),
      ev('task.toolcall', 2, gen({ toolName: 'powershell', toolCallId: 'b', toolPayload: '{"command":"exit 1"}' })),
      ev('task.toolresult', 3, gen({ toolCallId: 'b', error: 'exit code 1', durationMs: 900 })),
    ]);
    expect(traj.records.map((r) => [r.toolCallId, r.status, r.output ?? null])).toEqual([['a', 'running', null], ['b', 'error', 'exit code 1']]);
    expect(traj.turns[0].label).toBe('Before the first iteration');
  });

  it('nests a call under its parent call', () => {
    const traj = buildTrajectory([
      ev('task.toolcall', 1, gen({ toolName: 'task', toolCallId: 'p', toolPayload: '{"description":"Explore the lanes"}' })),
      ev('task.toolcall', 2, gen({ toolName: 'rg', toolCallId: 'k', parentToolCallId: 'p', toolPayload: '{"pattern":"lane"}' })),
      ev('task.toolresult', 3, gen({ toolCallId: 'k', toolPayload: '{"content":"2 matches"}', durationMs: 400 })),
      ev('task.toolresult', 4, gen({ toolCallId: 'p', toolPayload: '{"content":"done"}', durationMs: 3000 })),
    ]);
    const step = traj.turns[0].groups[0].steps[0];
    expect(step.records.map((r) => r.toolCallId)).toEqual(['p']);
    expect(step.records[0].children.map((c) => [c.toolCallId, c.preview, c.status])).toEqual([['k', 'lane', 'ok']]);
    expect(traj.records).toHaveLength(2);
  });

  it('fills a result whose call is outside the loaded window from its duration', () => {
    const traj = buildTrajectory([ev('task.toolresult', 10, gen({ toolCallId: 'gone', toolPayload: '{"content":"late"}', durationMs: 4000 }))]);
    const r = traj.records[0];
    expect([r.kind, r.status, r.output, r.endedAt! - r.startedAt!]).toEqual(['tool', 'ok', 'late', 4000]);
  });

  it('reads the story crew\'s story.agent-* and hyphenated tool kinds the same way', () => {
    expect(['story.agent-token', 'story.agent-toolcall', 'task.tool-result'].map(normalizeKind)).toEqual(['task.token', 'task.toolcall', 'task.toolresult']);
    const traj = buildTrajectory([
      ev('story.agent-reasoning', 1, gen({ text: 'Plan the doc.' })),
      ev('story.agent-token', 2, gen({ text: 'Drafting.' })),
      ev('task.tool-call', 3, gen({ toolName: 'create', toolCallId: 'x', toolPayload: '{"path":"plan.md"}' })),
    ]);
    expect(traj.records.map((r) => [r.kind, r.preview])).toEqual([['assistant', 'Drafting.'], ['tool', 'plan.md']]);
  });
});

describe('the PR reviewer\'s run (story.agent-* events, no role and no call ids)', () => {
  const rev = (extra: Record<string, unknown> = {}) => ({ phase: 'review:ws-6-6-e2e', team: 'Review', agentId: 'XY', ...extra });

  it('is named by its review phase, and pairs results with calls in order', () => {
    const traj = buildTrajectory([
      ev('story.agent-prompt', 0, { phase: 'impl:spawn', team: 'coding', generatorPromptPreview: 'You are DC.', evaluatorPromptPreview: 'You are Q2.' }),
      ev('story.agent-prompt', 1, rev({ model: 'claude-opus-5.5', promptPreview: 'You are the Reviewer agent reviewing PR #488.' })),
      ev('story.agent-started', 1, rev({ invocationId: 'inv-rev' })),
      ev('story.agent-toolcall', 3, rev({ invocationId: 'inv-rev', toolName: 'powershell', toolPayload: '{"command":"git diff --stat"}' })),
      ev('story.agent-toolresult', 4, rev({ invocationId: 'inv-rev', toolPayload: '{"content":"12 files changed"}' })),
      ev('story.agent-toolcall', 5, rev({ invocationId: 'inv-rev', toolName: 'view', toolPayload: '{"path":"lanes/inputs.ps1"}' })),
    ]);
    const [spawn, run] = traj.turns[0].groups;
    expect(spawn.kind).toBe('forge');
    expect(spawn.steps[0].records.map((r) => [r.title, r.input])).toEqual([
      ['spawn prompt', '── generatorPromptPreview ──\nYou are DC.\n\n── evaluatorPromptPreview ──\nYou are Q2.'],
    ]);
    expect([run.role, run.agentId, run.model, run.invocationId, run.finished]).toEqual(['reviewer', 'XY', 'claude-opus-5.5', 'inv-rev', false]);
    const rows = run.steps.flatMap((s) => s.records);
    expect(rows.map((r) => [r.kind, r.title, r.status, r.output ?? null, r.durationMs])).toEqual([
      ['prompt', 'Prompt', null, null, null],
      ['tool', 'powershell', 'ok', '12 files changed', 1000],
      ['tool', 'view', 'running', null, null],
    ]);
    expect(rows[0].input).toBe('── User prompt ──\nYou are the Reviewer agent reviewing PR #488.');
  });
});

describe('an iteration that starts again', () => {
  it('stays one turn when a retry or resume logs "started" again with the same number', () => {
    const traj = buildTrajectory([
      ev('task.iteration.started', 0, { iter: 6 }),
      ev('task.impl.spawn-finished', 1, { success: false, exceptionType: 'ParkedByAnswerException', message: 'Parked by the answer to \'a\'' }),
      ev('task.impl.spawn-started', 60, {}),
      ev('task.iteration.resumed', 61, { resumeFromIter: 5, nextIter: 6 }),
      ev('task.iteration.started', 61, { iter: 6 }),
      ev('task.impl.spawn-finished', 62, { success: false, exceptionType: 'ParkedByAnswerException', message: 'Parked by the answer to \'b\'' }),
      ev('task.iteration.started', 120, { iter: 7 }),
    ]);
    expect(traj.turns.map((t) => t.label)).toEqual(['Iteration 6', 'Iteration 7']);
    const six = traj.turns[0];
    expect(six.startedAt).toBe(T0);
    expect(six.endedAt).toBe(T0 + 62000);
    expect(six.groups.flatMap((g) => g.steps.flatMap((s) => s.records)).filter((r) => r.title.includes('spawn-finished'))).toHaveLength(2);
  });
});

describe('worktree ticks', () => {
  it('are their own kind, summarised as the uncommitted files, branch diff and head commit', () => {
    const traj = buildTrajectory([
      ev('task.worktree-tick', 1, {
        baseBranch: 'main', added: 0, modified: 7, deleted: 0, ahead: 2, behind: 0, dirty: 7,
        head: { sha: 'db0ff1be358bee259015da40e1c805cc77a72999', message: 'forge[CY] iter 2' },
        branchDiff: { added: ['a.md', 'b.go'], modified: ['c.yml'], deleted: [] },
      }),
    ]);
    expect(traj.records.map((r) => [r.kind, r.title, r.preview])).toEqual([
      ['worktree', 'worktree', 'uncommitted +0 ~7 -0 · branch +2 ~1 -0 vs main · 2 ahead, 0 behind · HEAD db0ff1b forge[CY] iter 2'],
    ]);
  });
});

describe('a background wait', () => {
  const lane = (step: string | null, lastLine: string | null) => ({ name: 'windows lane', pid: 7, log: 'E:\\l\\win.log', step, lastLine });

  it('folds its start, heartbeats and progress into one timed row that says what the job is doing', () => {
    const traj = buildTrajectory([
      ev('task.waiting.background', 0, { iter: 27, reason: 'windows lane rerun', running: ['windows lane'] }),
      ev('task.waiting.heartbeat', 300, { iter: 27, running: ['windows lane'], waitedSeconds: 300, jobs: [lane(null, null)] }),
      ev('task.waiting.progress', 360, { iter: 27, waitedSeconds: 360, jobs: [lane('harness-gate: gate 5/14 test', 'ok  pkg/a  1.2s')] }),
      ev('task.waiting.progress', 420, { iter: 27, waitedSeconds: 420, jobs: [lane('harness-gate: gate 5/14 test', 'harness-gate: gate 5/14 test')] }),
      ev('task.waiting.finished', 900, { iter: 27, timedOut: false, stillRunning: [], waitedSeconds: 900 }),
    ]);

    expect(traj.records).toHaveLength(1);
    const [r] = traj.records;
    expect([r.kind, r.title, r.status, r.durationMs, r.input]).toEqual(['event', 'waiting on background work', 'ok', 900_000, 'windows lane rerun']);
    expect(r.preview).toBe('windows lane: harness-gate: gate 5/14 test');
    expect(r.events).toHaveLength(5);
    expect(r.output!.split('\n')).toHaveLength(5);
    expect(r.output).toContain('waiting.progress  windows lane: harness-gate: gate 5/14 test · ok  pkg/a  1.2s');
  });

  it('opens from a heartbeat whose start is not loaded, dated back by the time waited, and stays running', () => {
    const traj = buildTrajectory([
      ev('task.waiting.heartbeat', 3600, { iter: 27, running: ['windows lane'], waitedSeconds: 3000 }),
    ]);

    const [r] = traj.records;
    expect([r.status, r.durationMs, r.preview]).toEqual(['running', 3_000_000, 'running: windows lane']);
  });

  it('marks a hold that reached its limit, and a gate wait gets its own title', () => {
    const traj = buildTrajectory([
      ev('task.gate.waiting-for-own-lanes', 0, { iter: 3, reason: 'lanes', running: ['wsl lane'] }),
      ev('task.gate.own-lanes-wait-finished', 60, { iter: 3, timedOut: true, stillRunning: ['wsl lane'], waitedSeconds: 60 }),
      ev('task.gate.waiting-for-lanes', 61, { iter: 3, holders: [{ workItemId: 'ws-other', reason: 'r', running: ['x'] }] }),
      ev('task.gate.lanes-wait-finished', 90, { iter: 3, timedOut: false, waitedSeconds: 29 }),
    ]);

    expect(traj.records.map((r) => [r.title, r.status, r.preview])).toEqual([
      ['gates wait for own lanes', 'error', 'timed out · running: wsl lane'],
      ['gates wait for other stages\' lanes', 'ok', 'held by ws-other'],
    ]);
  });
});

describe('trajectory helpers', () => {
  it('summarises a call by its most telling argument', () => {
    expect(toolCallSummary('{"command":"Get-ChildItem","description":"List lanes"}')).toBe('List lanes');
    expect(toolCallSummary('{"path":"E:\\\\work\\\\a.go"}')).toBe('E:\\work\\a.go');
    expect(toolCallSummary('not json')).toBe('not json');
  });

  it('searches text the row does not show, and finds records active in an interval', () => {
    const traj = buildTrajectory(iteration());
    const tool = traj.records.find((r) => r.kind === 'tool')!;
    expect(recordMatches(tool, 'GO TEST')).toBe(true);
    expect(recordMatches(tool, 'harness/e2e')).toBe(true);
    expect(recordMatches(tool, 'nothing like this')).toBe(false);
    expect(recordOverlaps(tool, T0 + 15000, T0 + 16000)).toBe(true);
    expect(recordOverlaps(tool, T0 + 22000, T0 + 23000)).toBe(false);
  });
});

// The 8.10-e2e generator (2026-12-05): its reasoning ended "Next I'll write
// the probes." at 14:57:38.96, then nothing streamed until three `create`
// calls (14.4k chars of file text) all arrived at 14:58:26.47.
describe('the time the model spends writing tool calls', () => {
  const writing = () => buildTrajectory([
    ev('task.iteration.started', 0, { iter: 1 }),
    ev('task.started', 1, gen()),
    ev('task.reasoning', 2, gen({ text: 'Next I\'ll write the probes.' })),
    ev('task.toolcall', 49.51, gen({ toolName: 'create', toolCallId: 'a', toolPayload: '{"path":"first_run_probe.go.txt"}' })),
    ev('task.toolcall', 49.515, gen({ toolName: 'create', toolCallId: 'b', toolPayload: '{"path":"shell_probe.go.txt"}' })),
    ev('task.toolcall', 49.52, gen({ toolName: 'view', toolCallId: 'c', toolPayload: '{"path":"x"}' })),
    ev('task.toolresult', 49.68, gen({ toolCallId: 'a', toolPayload: '{"content":"Parent directory does not exist"}', error: 'failed' })),
    ev('task.toolresult', 49.7, gen({ toolCallId: 'b', toolPayload: '{"content":"ok"}' })),
    ev('task.toolresult', 49.71, gen({ toolCallId: 'c', toolPayload: '{"content":"ok"}' })),
    ev('task.toolcall', 50, gen({ toolName: 'powershell', toolCallId: 'd', toolPayload: '{"command":"mkdir probes"}' })),
    ev('task.toolresult', 51, gen({ toolCallId: 'd', toolPayload: '{"content":""}' })),
    ev('task.toolcall', 90, gen({ toolName: 'create', toolCallId: 'e', toolPayload: '{"path":"first_run_probe.go.txt"}' })),
  ]).records.filter((r) => r.kind === 'tool');

  it('spans a batch of calls from the run\'s last output to the last call\'s arrival', () => {
    const [a, b, c] = writing();
    expect(a.writingFrom! - T0).toBe(2000);
    expect(a.writingBatch).toEqual({ calls: 3, tools: ['create', 'create', 'view'], to: T0 + 49520 });
    // The rest of the batch shares the span but does not draw it again.
    expect([b.writingFrom, c.writingFrom]).toEqual([a.writingFrom, a.writingFrom]);
    expect([b.writingBatch, c.writingBatch]).toEqual([undefined, undefined]);
    expect(toolTally(a.writingBatch!.tools)).toBe('create ×2, view');
  });

  it('starts the next span at the last tool result, and skips a call written in under two seconds', () => {
    const [, , , mkdir, retry] = writing();
    expect(mkdir.writingFrom).toBeUndefined();
    expect(retry.writingFrom! - T0).toBe(51000);
    expect(retry.writingBatch).toEqual({ calls: 1, tools: ['create'], to: T0 + 90000 });
  });

  it('colours a call by what it does: commands, reading, changing files, or anything else', () => {
    // Every tool the 8.10-e2e run used, plus the common names of other runtimes.
    expect(['powershell', 'bash', 'read_powershell', 'run_in_terminal'].map(toolFamily)).toEqual(['shell', 'shell', 'shell', 'shell']);
    expect(['view', 'grep', 'glob', 'rg', 'read_file'].map(toolFamily)).toEqual(['read', 'read', 'read', 'read', 'read']);
    expect(['edit', 'create', 'write', 'apply_patch', 'str_replace_editor'].map(toolFamily)).toEqual(['edit', 'edit', 'edit', 'edit', 'edit']);
    expect(['task', 'web_fetch', 'mcp__github__get_pr', undefined].map(toolFamily)).toEqual(['other', 'other', 'other', 'other']);
    expect(batchFamily(['view', 'create', 'create'])).toBe('edit');
    expect(batchFamily(['view', 'create'])).toBe('read');
  });

  it('gives a nested call no span of its own', () => {
    const nested = buildTrajectory([
      ev('task.started', 0, gen()),
      ev('task.toolcall', 1, gen({ toolName: 'task', toolCallId: 'p', toolPayload: '{}' })),
      ev('task.toolcall', 30, gen({ toolName: 'view', toolCallId: 'n', parentToolCallId: 'p', toolPayload: '{}' })),
    ]).records.find((r) => r.toolCallId === 'n')!;
    expect(nested.writingFrom).toBeUndefined();
  });
});
describe('buildTrajectory with an unloaded stretch', () => {
  // The 9.2-e2e view: the iteration's prompt is pinned, the loaded window
  // starts six minutes later, and everything between is not loaded.
  const window = (): TaskTranscriptEvent[] => {
    id = 1000;
    const pinned = [
      ev('task.iteration.started', 0, { iter: 1 }),
      ev('task.prompt', 1, { agentId: 'DC', role: 'generator', model: 'claude-opus-5.5', userPrompt: 'Build 9.2 e2e.', iter: 1 }),
    ];
    id = 5000;
    const loaded = [
      ev('task.reasoning', 351, gen({ text: "I'm checking the fields" })),
      ev('task.reasoning', 352, gen({ text: ' of the Asset struct.' })),
      ev('task.toolcall', 352, gen({ toolName: 'view', toolCallId: 'v1', toolPayload: '{"path":"publish/asset.go"}' })),
      ev('task.toolresult', 352, gen({ toolCallId: 'v1', toolPayload: '{"content":"type Asset struct"}' })),
    ];
    return [...pinned, ...loaded];
  };

  it('marks the stretch as not loaded and times the first loaded answer from its own output', () => {
    const traj = buildTrajectory(window(), { windowStartId: 5000 });
    const gap = traj.records.find((r) => r.id.startsWith('gap:'));
    expect(gap).toMatchObject({ kind: 'event', title: 'Not loaded', status: 'skipped' });
    const answer = traj.records.find((r) => r.kind === 'assistant')!;
    expect(answer.thinking).toBe("I'm checking the fields of the Asset struct.");
    // Not 5m 50s from the pinned prompt: the wait before it is not loaded.
    expect(answer.startedAt).toBe(T0 + 351_000);
    expect(answer.durationMs).toBe(1_000);
    // The gap sits before the answer in the same run.
    expect(traj.records.indexOf(gap!)).toBeLessThan(traj.records.indexOf(answer));
  });

  it('adds no gap when the window reaches back to the pinned events', () => {
    const traj = buildTrajectory(window(), { windowStartId: 1000 });
    expect(traj.records.some((r) => r.id.startsWith('gap:'))).toBe(false);
    expect(buildTrajectory(window()).records.some((r) => r.id.startsWith('gap:'))).toBe(false);
  });

  it('builds the same answers from server-merged fragment runs as from the raw fragments', () => {
    // The server keeps a run's first fragment, carrying the text of all but
    // the last, and the last fragment; the closing whole reply stays alone.
    id = 2000;
    const head = [ev('task.iteration.started', 0, { iter: 1 }), ev('task.started', 1, gen())];
    const r = [
      ev('task.reasoning', 5, gen({ text: 'I need ' })),
      ev('task.reasoning', 6, gen({ text: 'the record ' })),
      ev('task.reasoning', 7, gen({ text: 'format.' })),
    ];
    const t = [
      ev('task.token', 8, gen({ text: 'Writ' })),
      ev('task.token', 8, gen({ text: 'ing the ' })),
      ev('task.token', 9, gen({ text: 'file.' })),
      ev('task.token', 9, gen({ text: 'Writing the file.' })),
    ];
    const tail = [ev('task.toolcall', 10, gen({ toolName: 'view', toolCallId: 'v', toolPayload: '{}' }))];
    const raw = [...head, ...r, ...t, ...tail];
    const merged = [
      ...head,
      { ...r[0], payload: { ...(r[0].payload as object), text: 'I need the record ' } }, r[2],
      { ...t[0], payload: { ...(t[0].payload as object), text: 'Writing the ' } }, t[2], t[3],
      ...tail,
    ];
    const shape = (events: TaskTranscriptEvent[]) => buildTrajectory(events).records
      .filter((x) => x.kind === 'assistant')
      .map((x) => [x.thinking, x.output, x.startedAt, x.firstOutputAt, x.replyAt, x.endedAt]);
    expect(shape(merged)).toEqual(shape(raw));
    expect(shape(raw)[0].slice(0, 2)).toEqual(['I need the record format.', 'Writing the file.']);
  });

  it('tags test and build commands, and Forge gates by their stage', () => {
    expect(commandActivity("$env:GOWORK='off'; go -C tools/harness-gate test ./... 2>&1 | Select-Object -Last 30")).toBe('test');
    expect(commandActivity('dotnet test src/Foo.UnitTests/Foo.UnitTests.csproj --filter Name~Bar')).toBe('test');
    expect(commandActivity('npm run build && npx vitest run')).toBe('test');
    expect(commandActivity('go vet ./... && go build ./cmd/x')).toBe('build');
    expect(commandActivity('dotnet build Workflow.sln')).toBe('build');
    expect(commandActivity('git --no-pager log --oneline -5')).toBeNull();
    expect(commandActivity('Get-Content latest.txt')).toBeNull();
    const traj = buildTrajectory([
      ev('task.build-gate.passed', 300, { gateStage: 'build', stage: 'per-iter', durationSec: 242.1, buildCommand: 'go vet' }),
      ev('task.test-gate.skipped', 300, { gateStage: 'test', stage: 'per-iter', reason: 'no test command resolved' }),
    ]);
    expect(traj.records.map((r) => [r.kind, r.activity])).toEqual([['gate', 'build'], ['gate', 'test']]);
    expect(barLabel(traj.records[0])).toBe('build gate · 4m 2s');
  });

  it('cuts off a call its run ended under, and ties shell waits to the command they wait on', () => {
    // harness DSH-M4 10.2 iteration 1: a test run outlived initial_wait, two
    // read_powershell waits on its shell, then a second run the 39-minute
    // limit ended before it returned.
    const traj = buildTrajectory([
      ev('task.started', 0, gen()),
      ev('task.toolcall', 10, gen({ toolName: 'powershell', toolCallId: 't1', toolPayload: '{"command":"go -C tools/harness-gate test ./...","initial_wait":600}' })),
      ev('task.toolresult', 610, gen({ toolCallId: 't1', toolPayload: '{"content":"<command with shellId: 1172 is still running after 600 seconds.>"}', durationMs: 600000 })),
      ev('task.toolcall', 620, gen({ toolName: 'read_powershell', toolCallId: 'r1', toolPayload: '{"delay":300,"shellId":"1172"}' })),
      ev('task.toolresult', 920, gen({ toolCallId: 'r1', toolPayload: '{"content":"FAIL ...\n<shellId: 1172 completed with exit code 1>"}', durationMs: 300000 })),
      ev('task.toolcall', 930, gen({ toolName: 'view', toolCallId: 'v1', toolPayload: '{"path":"go.mod"}' })),
      ev('task.toolresult', 931, gen({ toolCallId: 'v1', toolPayload: '{"content":"module x"}', durationMs: 20 })),
      ev('task.toolcall', 940, gen({ toolName: 'powershell', toolCallId: 't2', toolPayload: '{"command":"go -C tools/harness-gate test ./... | Select-String FAIL","initial_wait":600}' })),
      ev('task.failed', 1396, gen({ error: 'Copilot SDK hard timeout: exceeded 39m budget' })),
      ev('task.generator.ended-at-budget', 1396, { iter: 1, invocationId: 'inv-gen', reason: 'Copilot SDK hard timeout: exceeded 39m budget' }),
    ]);
    const byCall = new Map(traj.records.filter((r) => r.kind === 'tool').map((r) => [r.toolCallId, r]));
    const t1 = byCall.get('t1')!;
    const r1 = byCall.get('r1')!;
    const t2 = byCall.get('t2')!;
    expect([t1.activity, r1.activity, r1.waitsOn, byCall.get('v1')!.activity ?? null]).toEqual(['test', 'test', t1.id, null]);
    expect(r1.preview).toBe(`waiting on #${t1.index}: go -C tools/harness-gate test ./...`);
    expect([t2.status, t2.cutOff, t2.durationMs]).toEqual(['error', 'Copilot SDK hard timeout: exceeded 39m budget', 456000]);
    expect(t2.output).toContain('before this call returned');
    expect(barLabel(t1)).toBe('tests · 10m 0s');
    expect(barLabel(r1)).toBe('tests (waiting) · 5m 0s');
    expect(barLabel(t2)).toBe('tests · 7m 36s · cut off');
    expect(barLabel(byCall.get('v1')!)).toBeNull();
    // The failure still has its own Forge row.
    expect(traj.records.some((r) => r.kind === 'event' && r.title === 'failed' && r.status === 'error')).toBe(true);
  });

  it('labels a long call that is neither a test nor a build, and a call still running', () => {
    const traj = buildTrajectory([
      ev('task.started', 0, gen()),
      ev('task.toolcall', 1, gen({ toolName: 'web_fetch', toolCallId: 'w', toolPayload: '{"url":"https://example.test"}' })),
      ev('task.toolresult', 95, gen({ toolCallId: 'w', toolPayload: '{"content":"ok"}', durationMs: 94000 })),
      ev('task.toolcall', 100, gen({ toolName: 'powershell', toolCallId: 'b', toolPayload: '{"command":"dotnet build"}' })),
    ]);
    const [w, b] = traj.records.filter((r) => r.kind === 'tool');
    expect(barLabel(w)).toBe('web_fetch · 1m 34s');
    expect(barLabel(b, T0 + 160_000)).toBe('build · 1m 0s · running');
    expect(b.cutOff).toBeUndefined();
  });

  it('finds the ledger row of a bar drawn from the thinned timeline', () => {
    // The lanes see only the edges of an answer's fragments; the ledger sees
    // them all, so the answer can start at a different event.
    const full = [
      ev('task.started', 0, gen()),
      ev('task.reasoning', 5, gen({ text: 'I ' })),
      ev('task.reasoning', 5, gen({ text: 'check' })),
      ev('task.toolcall', 9, gen({ toolName: 'powershell', toolCallId: 'p1', toolPayload: '{"command":"go test ./..."}' })),
      ev('task.toolresult', 12, gen({ toolCallId: 'p1', toolPayload: '{"content":"ok"}' })),
    ];
    const ledger = buildTrajectory(full);
    const lanes = buildTrajectory([full[0], full[2], full[3], full[4]]);
    const laneAnswer = lanes.records.find((r) => r.kind === 'assistant')!;
    const ledgerAnswer = ledger.records.find((r) => r.kind === 'assistant')!;
    expect(laneAnswer.id).not.toBe(ledgerAnswer.id);
    expect(findLedgerRecord(laneAnswer, ledger.records)).toBe(ledgerAnswer);
    const laneCall = lanes.records.find((r) => r.toolCallId === 'p1')!;
    expect(findLedgerRecord(laneCall, ledger.records)?.toolCallId).toBe('p1');
    expect(firstEventId(laneCall)).toBe(full[3].id);
    // Not loaded in the ledger: no row, so the view pages back to it.
    expect(findLedgerRecord(laneAnswer, buildTrajectory([full[3], full[4]]).records)).toBeNull();
  });

  it('finds the ledger row of an answer that starts too far from the bar to match by time', () => {
    // The loaded window starts inside the answer, after the run's start, and
    // the thinned timeline dropped the answer's first fragment. Neither the
    // start nor the first output is within a second, but they share an event.
    const full = [
      ev('task.started', 0, gen()),
      ev('task.token', 5, gen({ text: 'Reading ' })),
      ev('task.token', 9, gen({ text: 'the plan.' })),
      ev('task.toolcall', 12, gen({ toolName: 'powershell', toolCallId: 'q1', toolPayload: '{"command":"go vet ./..."}' })),
    ];
    const ledger = buildTrajectory([full[1], full[2], full[3]], { windowStartId: full[1].id });
    const laneAnswer = buildTrajectory([full[0], full[2], full[3]]).records.find((r) => r.kind === 'assistant')!;
    const ledgerAnswer = ledger.records.find((r) => r.kind === 'assistant')!;
    const apart = (a: number | null | undefined, b: number | null | undefined) => Math.abs((a ?? 0) - (b ?? 0)) > 1000;
    expect(apart(laneAnswer.startedAt, ledgerAnswer.startedAt)).toBe(true);
    expect(apart(laneAnswer.firstOutputAt, ledgerAnswer.firstOutputAt)).toBe(true);
    expect(findLedgerRecord(laneAnswer, ledger.records)).toBe(ledgerAnswer);
  });

  it('closes a run Forge.Api stopped under, in the run\'s own iteration', () => {
    // harness:DSH-M4 10.4-e2e, 2026-12-06: a restart killed the generator
    // mid-call. At the next start Forge wrote task.interrupted; here it
    // arrives after the next iteration began, which must not move it.
    const lastAt = new Date(T0 + 30_000).toISOString();
    const traj = buildTrajectory([
      ev('task.iteration.started', 0, { iter: 2 }),
      ev('task.started', 1, gen()),
      ev('task.toolcall', 30, gen({ toolName: 'powershell', toolCallId: 'k', toolPayload: '{"command":"go test ./..."}' })),
      ev('task.iteration.started', 600, { iter: 3 }),
      ev('task.started', 601, gen({ invocationId: 'inv-next' })),
      ev('task.interrupted', 90, gen({ reason: 'Forge.Api stopped while this run was in progress', lastEventAt: lastAt })),
      // The resumed session reports the dead call again; it stays closed.
      ev('task.toolresult', 2600, gen({ invocationId: 'inv-next', toolCallId: 'k', error: 'GitHub.Copilot.ToolExecutionCompleteError' })),
    ]);
    const [it2, it3] = traj.turns;
    const run = it2.groups.find((g) => g.invocationId === 'inv-gen')!;
    expect(run.interrupted).toEqual({ at: T0 + 90_000, lastEventAt: T0 + 30_000, reason: 'Forge.Api stopped while this run was in progress' });
    expect([run.finished, run.endedAt]).toEqual([true, T0 + 90_000]);
    const call = traj.records.find((r) => r.toolCallId === 'k')!;
    expect([call.status, call.cutOff, call.endedAt]).toEqual(['error', 'Forge.Api stopped while this run was in progress', T0 + 90_000]);
    // The Forge row sits in iteration 2, and iteration 3 keeps its own span.
    const row = it2.groups.flatMap((g) => g.steps.flatMap((s) => s.records)).find((r) => r.title === 'interrupted')!;
    expect([row.status, row.preview.startsWith('Forge.Api stopped')]).toEqual(['error', true]);
    expect(it3.startedAt).toBe(T0 + 600_000);
    expect(it3.groups.flatMap((g) => g.steps.flatMap((s) => s.records)).some((r) => r.title === 'interrupted')).toBe(false);
  });
});
