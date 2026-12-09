import { describe, expect, it } from 'vitest';
import { fmtDuration, fmtTokens, gradeTone, storyLink, type SwarmContext } from './swarmActivity';

const ctx = (over: Partial<SwarmContext>): SwarmContext => ({
  kind: 'stage', title: 't', storyId: 'harness:DSH-M5', storyTitle: 's', workstreamId: 'ws-1',
  repoId: 'opa', productId: 'harness', productName: 'harness', ...over,
});

describe('swarm activity helpers', () => {
  it('links a stage to its story view with the stage selected', () => {
    expect(storyLink(ctx({}))).toBe('/workstreams/harness%3ADSH-M5?mode=impl&master=open&sel=phase&selId=ws-1');
  });

  it('links a plan document to its story and a bare work item nowhere', () => {
    expect(storyLink(ctx({ kind: 'plan-doc', workstreamId: null }))).toBe('/workstreams/harness%3ADSH-M5');
    expect(storyLink(ctx({ kind: 'work-item', storyId: null }))).toBeNull();
  });

  it('formats durations and token counts compactly', () => {
    expect(fmtDuration(42)).toBe('42s');
    expect(fmtDuration(3 * 3600 + 5 * 60)).toBe('3h 5m');
    expect(fmtDuration(3 * 86400 + 2 * 3600)).toBe('3d 2h');
    expect(fmtTokens(950)).toBe('950');
    expect(fmtTokens(2_357_388)).toBe('2.4M');
  });

  it('colours grades by band and leaves ungraded agents neutral', () => {
    expect(gradeTone('A')).toBe('good');
    expect(gradeTone('F')).toBe('bad');
    expect(gradeTone('—')).toBe('none');
  });
});
