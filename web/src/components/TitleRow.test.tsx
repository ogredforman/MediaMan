import { screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderApp } from '../test/renderApp';
import { edgeSpeed } from '../lib/useEdgeGlide';

describe('edgeSpeed', () => {
  it.each([
    ['the middle', 500, 0],
    ["the right zone's inner edge", 800, 0],
    ["the left zone's inner edge", 200, 0],
    ['the right edge', 1000, 1.2],
    ['the left edge', 0, -1.2],
    ['halfway into the right zone', 900, 0.3],
    ['halfway into the left zone', 100, -0.3],
  ])('at %s of a 1000 px row is %f px/ms', (_, x, speed) => {
    expect(edgeSpeed(x, 1000)).toBeCloseTo(speed);
  });

  it('is 0 for a row with no width', () => {
    expect(edgeSpeed(0, 0)).toBe(0);
  });
});

describe('TitleRow hover glide', () => {
  let frames: FrameRequestCallback[];
  const runFrame = (now: number) => {
    const pending = frames.splice(0);
    for (const frame of pending) frame(now);
  };

  beforeEach(() => {
    frames = [];
    vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => frames.push(callback));
    vi.stubGlobal('cancelAnimationFrame', () => {
      frames.length = 0;
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  /** The Recently Added row, 1000 px wide showing 3000 px of cards (jsdom lays nothing out). */
  const findRow = async () => {
    renderApp('/');
    const list = await screen.findByRole('list', { name: 'Recently Added' });
    list.getBoundingClientRect = () => DOMRect.fromRect({ x: 0, y: 0, width: 1000, height: 300 });
    Object.defineProperty(list, 'scrollWidth', { value: 3000 });
    Object.defineProperty(list, 'clientWidth', { value: 1000 });
    return list;
  };

  it('glides towards the edge the mouse hovers near, and stops when it leaves', async () => {
    const user = userEvent.setup();
    const list = await findRow();

    await user.pointer({ target: list, coords: { clientX: 990, clientY: 100 } });
    expect(list.style.scrollSnapType).toBe('none');
    const start = performance.now();
    runFrame(start + 16);
    runFrame(start + 32);
    expect(list.scrollLeft).toBeGreaterThan(0);

    await user.pointer({ target: list, coords: { clientX: 500, clientY: 100 } });
    expect(frames).toHaveLength(0);
    expect(list.style.scrollSnapType).toBe('');
    const stopped = list.scrollLeft;

    await user.pointer({ target: list, coords: { clientX: 5, clientY: 100 } });
    runFrame(start + 64);
    runFrame(start + 80);
    expect(list.scrollLeft).toBeLessThan(stopped);

    await user.unhover(list);
    expect(frames).toHaveLength(0);
  });

  it('stops at the end of the row while the mouse stays in the edge zone', async () => {
    const user = userEvent.setup();
    const list = await findRow();
    list.scrollLeft = 1990;

    await user.pointer({ target: list, coords: { clientX: 990, clientY: 100 } });
    const start = performance.now();
    runFrame(start + 16);
    list.scrollLeft = 2000; // jsdom doesn't clamp scrollLeft; a browser would
    runFrame(start + 32);

    expect(frames).toHaveLength(0);
    expect(list.style.scrollSnapType).toBe('');
  });

  it('does not restart the glide while the mouse rests in the edge zone at that end', async () => {
    const user = userEvent.setup();
    const list = await findRow();
    list.scrollLeft = 2000;

    await user.pointer({ target: list, coords: { clientX: 990, clientY: 100 } });
    await user.pointer({ target: list, coords: { clientX: 991, clientY: 100 } });
    expect(frames).toHaveLength(0);
    expect(list.style.scrollSnapType).toBe('');

    await user.pointer({ target: list, coords: { clientX: 5, clientY: 100 } });
    expect(frames).toHaveLength(1);
    expect(list.style.scrollSnapType).toBe('none');
  });

  it('does not glide with reduced motion, and keeps the scrollbar', async () => {
    vi.stubGlobal('matchMedia', (query: string) => ({ matches: query === '(prefers-reduced-motion: reduce)' }));
    const user = userEvent.setup();
    const list = await findRow();

    await user.pointer({ target: list, coords: { clientX: 990, clientY: 100 } });

    expect(frames).toHaveLength(0);
    expect(list.scrollLeft).toBe(0);
    expect(list.style.scrollSnapType).toBe('');
    // The scrollbar is hidden only under motion-safe; jsdom applies no CSS, so check the classes.
    expect(list.className).toContain('[scrollbar-width:thin]');
    expect(list.className).toContain('motion-safe:[scrollbar-width:none]');
    expect(list.className.split(' ')).not.toContain('[scrollbar-width:none]');
  });
});
