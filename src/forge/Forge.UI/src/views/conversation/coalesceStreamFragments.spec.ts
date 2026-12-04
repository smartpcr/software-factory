// The conversation tab showed one row per streamed fragment, so a single
// agent reply ("Real Credential Manager works. Now trying the STORE-1
// feedback form on this lane with the driver.") was spread over a dozen
// rows. These cases use the fragments the 6.6-e2e generator really sent.

import { describe, expect, it } from 'vitest';
import type { TaskTranscriptEvent } from '@/realtime/useTaskLiveStore';
import { coalesceStreamFragments } from './filters';

let nextId = 1;
const evt = (kind: string, text: string | null, extra: Record<string, unknown> = {}): TaskTranscriptEvent => ({
  id: nextId++,
  workItemId: 'ws-6-6-e2e',
  kind,
  at: `2026-12-04T00:24:${String(nextId).padStart(2, '0')}Z`,
  payload: { invocationId: 'inv-1', role: 'generator', agentId: 'DC', crewId: 'crew-qa', text, ...extra },
});
const textOf = (e: TaskTranscriptEvent) => (e.payload as { text?: string }).text;

describe('coalesceStreamFragments', () => {
  it('shows a streamed reply as one row, using the closing full message instead of doubling it', () => {
    const fragments = ['I', ' have enough to design', '. Qu', 'ick API checks for s', 'haring, sqlite,', ' and', ' secret/', 'file before writing.'];
    const events = [
      ...fragments.map((t) => evt('task.token', t)),
      evt('task.token', fragments.join('')),
      evt('task.toolcall', null, { toolName: 'powershell', toolPayload: '{"command":"cd src"}' }),
    ];

    const out = coalesceStreamFragments(events);

    expect(out.map((e) => e.kind)).toEqual(['task.token', 'task.toolcall']);
    expect(textOf(out[0])).toBe('I have enough to design. Quick API checks for sharing, sqlite, and secret/file before writing.');
    expect(out[0].id).toBe(events[0].id);
    expect(out[0].at).toBe(events[0].at);
    expect((out[0].payload as { fragments?: number }).fragments).toBe(9);
    expect(out[1]).toBe(events[events.length - 1]);
  });

  it('joins a reply that is still streaming, before its full message arrives', () => {
    const out = coalesceStreamFragments([evt('task.token', 'Writ'), evt('task.token', 'ing the feature file.')]);
    expect(out).toHaveLength(1);
    expect(textOf(out[0])).toBe('Writing the feature file.');
  });

  it('keeps reasoning and the reply in separate rows, and trims the blank lines reasoning ends with', () => {
    const out = coalesceStreamFragments([
      evt('task.reasoning', 'ting cut off mid-run'),
      evt('task.reasoning', '.'),
      evt('task.reasoning', ' Then'),
      evt('task.reasoning', ' I\'ll write the code.'),
      evt('task.reasoning', '\n\n'),
      evt('task.token', 'Now the step definitions'),
      evt('task.token', '.'),
    ]);
    expect(out.map((e) => [e.kind, textOf(e)])).toEqual([
      ['task.reasoning', 'ting cut off mid-run. Then I\'ll write the code.'],
      ['task.token', 'Now the step definitions.'],
    ]);
  });

  it('starts a new row for the next reply, and for another agent or invocation', () => {
    const out = coalesceStreamFragments([
      evt('task.token', 'Done'), evt('task.token', '.'), evt('task.token', 'Done.'),
      evt('task.token', 'Next'), evt('task.token', ' step.'),
      evt('task.token', 'Scoring', { agentId: 'BH' }),
      evt('task.token', 'Retry', { invocationId: 'inv-2' }),
    ]);
    expect(out.map(textOf)).toEqual(['Done.', 'Next step.', 'Scoring', 'Retry']);
  });

  it('leaves every other event, and a lone fragment, untouched', () => {
    const events = [
      evt('task.iteration.started', null, { iter: 1 }),
      evt('story.agent-token', 'Plan ready.'),
      evt('task.toolresult', null, { toolName: 'view' }),
    ];
    const out = coalesceStreamFragments(events);
    expect(out).toHaveLength(3);
    out.forEach((e, i) => expect(e).toBe(events[i]));
  });
});