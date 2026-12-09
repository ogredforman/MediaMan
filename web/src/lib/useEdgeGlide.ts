import { useEffect, useRef, type PointerEvent } from 'react';

/** The outer share of a row, on each side, where hovering the mouse glides it. */
const edgeZone = 0.2;
/** The glide's top speed, in px per ms, reached at the row's very edge. */
const maxGlide = 1.2;

/**
 * How fast a row glides with the mouse at `x` px across a row `width` px wide, in px per ms: 0 in the middle, rising
 * with the square of the depth into an edge zone, negative on the left (towards the start) and positive on the right.
 */
export function edgeSpeed(x: number, width: number): number {
  const zone = width * edgeZone;
  if (zone <= 0) return 0;
  const depth = Math.min(1, Math.max(0, x < width / 2 ? (zone - x) / zone : (x - (width - zone)) / zone));
  return (x < width / 2 ? -1 : 1) * maxGlide * depth * depth;
}

/** Whether `el` is already at the end a glide at `speed` heads for (or doesn't overflow). */
const atEnd = (el: HTMLElement, speed: number) =>
  // The 1 px allows for fractional scrollLeft under display scaling.
  speed < 0 ? el.scrollLeft <= 0 : el.scrollLeft >= el.scrollWidth - el.clientWidth - 1;

// jsdom has no matchMedia function.
const reducedMotion = () =>
  typeof window.matchMedia === 'function' && window.matchMedia('(prefers-reduced-motion: reduce)').matches;

/**
 * Glides a list (spread the result on it) while the mouse hovers near its edges, until it reaches that end. Snapping is
 * off during the glide (mandatory snap would pull each small step back) and back on when it stops, so the row settles
 * on a card.
 */
export function useEdgeGlide() {
  const list = useRef<HTMLUListElement>(null);
  const glide = useRef({ speed: 0, frame: 0, last: 0 });

  const stop = () => {
    const state = glide.current;
    state.speed = 0;
    if (state.frame !== 0) cancelAnimationFrame(state.frame);
    state.frame = 0;
    if (list.current !== null) list.current.style.scrollSnapType = '';
  };

  const step = (now: number) => {
    const state = glide.current;
    const el = list.current;
    if (el === null || state.speed === 0 || atEnd(el, state.speed)) {
      stop();
      return;
    }
    el.scrollLeft += state.speed * Math.min(now - state.last, 50);
    state.last = now;
    state.frame = requestAnimationFrame(step);
  };

  useEffect(() => {
    const state = glide.current;
    return () => {
      cancelAnimationFrame(state.frame);
    };
  }, []);

  const onPointerMove = (event: PointerEvent<HTMLUListElement>) => {
    if (event.pointerType !== 'mouse' || reducedMotion()) return;
    const rect = event.currentTarget.getBoundingClientRect();
    const state = glide.current;
    state.speed = edgeSpeed(event.clientX - rect.left, rect.width);
    if (state.speed === 0) {
      stop();
    } else if (state.frame === 0 && !atEnd(event.currentTarget, state.speed)) {
      event.currentTarget.style.scrollSnapType = 'none';
      state.last = performance.now();
      state.frame = requestAnimationFrame(step);
    }
  };

  return { ref: list, onPointerMove, onPointerLeave: stop };
}
