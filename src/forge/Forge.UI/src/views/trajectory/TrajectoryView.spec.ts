// What the Trajectory view leaves out until the reader asks for it.

import { describe, expect, it } from 'vitest';
import { DEFAULT_HIDDEN_KINDS } from './TrajectoryView';

describe('TrajectoryView defaults', () => {
  it('hides worktree ticks and nothing else', () => {
    expect(DEFAULT_HIDDEN_KINDS).toEqual(['worktree']);
  });
});