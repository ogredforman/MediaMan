// The server the desktop app starts in Local mode and stops when it quits (SPEC §10.1, §10.3). Kept free of runtime
// Electron imports so the lifecycle can be tested through `IServerProcess` with `FakeServerProcess`.
import type { IServerProcess, ServerCommand } from './serverProcess.js';

export interface LocalServer {
  server: IServerProcess;
  baseUrl: string;
}

/**
 * Starts the server `command` names (`resolveServerCommand`): the dev override or the packaged app's own server.
 * No command means no server to start (in development one runs on its own). A failed start rejects with the server's
 * message, which says what to try.
 */
export async function startLocalServer(
  command: ServerCommand | undefined,
  create: (command: ServerCommand) => IServerProcess,
): Promise<LocalServer | undefined> {
  if (!command) return undefined;
  const server = create(command);
  const { baseUrl } = await server.start();
  return { server, baseUrl };
}

/** The part of Electron's `before-quit` event this needs. */
export interface QuitEvent {
  preventDefault(): void;
}

/** Something to stop before the app exits: MPV, the server. Each `stop` ends with a kill after its grace period. */
export interface QuitStop {
  /** Names it in the log, e.g. "the MediaMan server". */
  name: string;
  stop(): Promise<void>;
}

/**
 * A `before-quit` handler that holds the first quit until everything `stops` names has stopped (side by side, so MPV
 * and the server don't outlive the app), then calls `quit` again; that and any later quit go through. With nothing to
 * stop every quit goes through.
 */
export function stopOnQuit(
  stops: () => QuitStop[],
  quit: () => void,
  log: (message: string) => void = console.error,
): (event: QuitEvent) => void {
  let stopping = false;
  return (event) => {
    if (stopping) return;
    const running = stops();
    if (running.length === 0) return;
    event.preventDefault();
    stopping = true;
    void Promise.all(
      running.map((part) =>
        part.stop().catch((err: unknown) => {
          log(`Could not stop ${part.name}: ${err instanceof Error ? err.message : String(err)}`);
        }),
      ),
    ).finally(quit);
  };
}

/** What a running app does when MediaMan is launched again (it holds the single-instance lock). */
export type SecondLaunchAction = 'focus' | 'open' | 'relaunch';

/**
 * Show the window there is, open one when there's none (macOS keeps running without), and when this app is already
 * quitting, start afresh once it has exited, so a relaunch during a slow close still opens MediaMan.
 */
export function secondLaunchAction(quitting: boolean, hasWindow: boolean): SecondLaunchAction {
  if (quitting) return 'relaunch';
  return hasWindow ? 'focus' : 'open';
}
