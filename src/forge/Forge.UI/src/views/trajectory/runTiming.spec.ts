// A generator turn's time summary (Forge's task.turn-summary) on the
// trajectory: it fills the run's timing and reaches back to the run's start,
// so a turn whose tool calls and tokens were evicted still draws as one run of
// work with its split, not as an empty gap (harness:DSH-M4 stage 8.7).

import { describe, expect, it } from 'vitest';
import type { TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';
import { buildTrajectory, timingOf } from './trajectoryModel';
import { runTitle } from './TrajectoryOverview';

let id = 1;
const T0 = Date.parse('2026-12-05T04:00:00Z');
const ev = (kind: string, sec: number, payload: Record<string, unknown> = {}): TaskTranscriptEvent => ({
  id: id++, workItemId: 'ws-8-7', kind, at: new Date(T0 + sec * 1000).toISOString(), payload,
});
const gen = { invocationId: 'inv-gen', role: 'generator', agentId: 'DC', crewId: 'crew-qa' };
const summary = {
  ...gen, iter: 1, durationMs: 1_800_000, toolCalls: 160, toolMs: 852_000, modelMs: 948_000,
  longest: [{ tool: 'powershell', ms: 174_000, input: '{"command":"go test ./internal/boot/..."}' }],
};

describe('a turn summary on the trajectory', () => {
  it('reads the summary and reaches back to the run start when only the skeleton survives', () => {
    const traj = buildTrajectory([
      ev('task.iteration.started', 0, { iter: 1 }),
      ev('task.prompt', 1, { agentId: 'DC', role: 'generator', userPrompt: 'do it', iter: 1 }),
      // Every tool call and token of the turn was evicted; only its summary is left.
      ev('task.turn-summary', 1801, summary),
      ev('task.iteration.scored', 1900, { iter: 1, score: 84 }),
    ]);
    const g = traj.turns[0].groups.find((x) => x.role === 'generator')!;
    expect(g.timing).toEqual({
      durationMs: 1_800_000, toolCalls: 160, toolMs: 852_000, modelMs: 948_000,
      longest: [{ tool: 'powershell', ms: 174_000, input: '{"command":"go test ./internal/boot/..."}' }],
    });
    expect(g.startedAt).toBe(T0 + 1000);
    expect(g.endedAt).toBe(T0 + 1_801_000);
    // The summary draws no row of its own.
    expect(traj.records.some((r) => r.events.some((e) => e.kind === 'task.turn-summary'))).toBe(false);
  });

  it('says where the run went, and how much of it is loaded', () => {
    const traj = buildTrajectory([
      ev('task.iteration.started', 0, { iter: 1 }),
      ev('task.started', 1, gen),
      ev('task.toolcall', 10, { ...gen, toolName: 'powershell', toolPayload: '{"command":"go test ./..."}' }),
      ev('task.toolresult', 184, { ...gen, toolPayload: '{"content":"ok"}' }),
      ev('task.finished', 1801, gen),
      ev('task.turn-summary', 1801, summary),
    ]);
    const g = traj.turns[0].groups.find((x) => x.role === 'generator')!;
    const loaded = g.steps.flatMap((s) => s.records);
    const title = runTitle('Generator', g, loaded);
    expect(title).toContain('Generator run');
    expect(title).toContain('160 tool calls');
    expect(title).toContain('(47%)');
    expect(title).toContain('(53%)');
    expect(title).toContain('go test ./internal/boot/...');
    expect(title).toContain('1 of its 160 tool calls are loaded here');
  });

  it('says when a run has no summary, and ignores a summary without a duration', () => {
    const traj = buildTrajectory([
      ev('task.iteration.started', 0, { iter: 1 }),
      ev('task.started', 1, gen),
      ev('task.finished', 61, gen),
    ]);
    const g = traj.turns[0].groups.find((x) => x.role === 'generator')!;
    expect(runTitle('Generator', g, [])).toContain('no time summary for this run');
    expect(timingOf({ toolCalls: 3 })).toBeNull();
  });
});
