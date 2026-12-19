// Dev-only window trace (PLAN 4.28): one line per focus, blur, show, hide, resize, move and fullscreen event of the main
// window and the player overlay, with both windows' bounds and the display's bounds and work area. Runs only in an
// unpackaged app with MEDIAMAN_TRACE_WINDOWS=1; the log goes to <userData>/window-trace.log. Logs geometry only.
import fs from 'node:fs';
import path from 'node:path';
import type { BrowserWindow, Screen } from 'electron';

const events = ['focus', 'blur', 'show', 'hide', 'resize', 'move', 'restore', 'minimize', 'enter-full-screen', 'leave-full-screen'] as const;

const box = (r: Electron.Rectangle): string => `${String(r.x)},${String(r.y)} ${String(r.width)}x${String(r.height)}`;

export function traceWindows(
  name: string,
  win: BrowserWindow,
  main: BrowserWindow,
  screen: Screen,
  file: string,
  overlay: () => BrowserWindow | undefined,
): void {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const line = (event: string): void => {
    if (win.isDestroyed() || main.isDestroyed()) return;
    const display = screen.getDisplayMatching(main.getBounds());
    const ov = overlay();
    const parts = [
      new Date().toISOString().slice(11, 23),
      `${name}:${event}`,
      `main[b=${box(main.getBounds())} c=${box(main.getContentBounds())} fs=${String(main.isFullScreen())} focused=${String(main.isFocused())}]`,
      ov && !ov.isDestroyed()
        ? `overlay[b=${box(ov.getBounds())} vis=${String(ov.isVisible())} focused=${String(ov.isFocused())}]`
        : 'overlay[none]',
      `display[b=${box(display.bounds)} work=${box(display.workArea)}]`,
    ];
    fs.appendFileSync(file, `${parts.join(' ')}\n`);
  };
  for (const event of events) win.on(event as 'focus', () => { line(event); });
}
