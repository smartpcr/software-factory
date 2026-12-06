// Wheel zoom and Shift+wheel pan on the trajectory's timing overview.

import { describe, expect, it } from 'vitest';
import { focusView, panRange, zoomRange } from './TrajectoryOverview';

const full = { from: 0, to: 600_000 };

describe('overview zoom and pan', () => {
  it('zooms around the pointer, so the time under it stays put', () => {
    const v = zoomRange(full, full, 0.25, 0.8)!;
    expect(v.to - v.from).toBe(480_000);
    expect(v.from + 0.25 * (v.to - v.from)).toBe(150_000);
  });

  it('shows the whole run again once zooming out reaches it, and never zooms past one second', () => {
    expect(zoomRange({ from: 100_000, to: 580_000 }, full, 0.5, 1.25)).toBeNull();
    const tight = zoomRange({ from: 10_000, to: 11_100 }, full, 0.5, 0.8)!;
    expect(tight.to - tight.from).toBe(1000);
  });

  it('zooms onto a focused interval with a margin each side, inside the run', () => {
    expect(focusView({ from: 100_000, to: 200_000 }, full)).toEqual({ from: 95_000, to: 205_000 });
    expect(focusView({ from: 0, to: 100_000 }, full)).toEqual({ from: 0, to: 110_000 });
    expect(focusView({ from: 50_000, to: 50_200 }, full)).toEqual({ from: 49_600, to: 50_600 });
    expect(focusView({ from: 0, to: 590_000 }, full)).toBeNull();
  });

  it('pans without leaving the run', () => {
    expect(panRange({ from: 100_000, to: 200_000 }, full, 50_000)).toEqual({ from: 150_000, to: 250_000 });
    expect(panRange({ from: 100_000, to: 200_000 }, full, -500_000)).toEqual({ from: 0, to: 100_000 });
    expect(panRange({ from: 450_000, to: 550_000 }, full, 500_000)).toEqual({ from: 500_000, to: 600_000 });
  });
});