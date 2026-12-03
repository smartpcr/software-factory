import { describe, expect, it } from 'vitest';
import { contextGrewPastThreshold, type IterationPromptGrowth } from './useTaskLiveStore';

const row = (iter: number, input: number, context: number | null): IterationPromptGrowth => ({
  iter,
  generatorInputTokens: input,
  generatorOutputTokens: 0,
  evaluatorInputTokens: 0,
  evaluatorOutputTokens: 0,
  generatorContextTokens: context,
});

const gen = (g: IterationPromptGrowth) => g.generatorContextTokens;

describe('contextGrewPastThreshold', () => {
  it('ignores a busy run whose context did not grow', () => {
    // harness:DSH-M4 stage 2.7 iterations 13 -> 14: input +706K, context 63K -> 117K.
    expect(contextGrewPastThreshold([row(13, 2_344_470, 63_398), row(14, 3_050_522, 117_442)], gen, 200_000)).toBe(false);
  });

  it('warns when the context grows past the threshold', () => {
    expect(contextGrewPastThreshold([row(1, 1_000, 50_000), row(2, 1_000, 260_000)], gen, 200_000)).toBe(true);
  });

  it('never warns without two known context sizes', () => {
    expect(contextGrewPastThreshold([row(1, 1_000, 400_000)], gen, 200_000)).toBe(false);
    expect(contextGrewPastThreshold([row(1, 1_000, null), row(2, 1_000, 400_000)], gen, 200_000)).toBe(false);
    expect(contextGrewPastThreshold([row(1, 1_000, 0), row(2, 1_000, 400_000)], gen, 200_000)).toBe(false);
  });
});
