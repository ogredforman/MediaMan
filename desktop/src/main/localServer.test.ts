import { describe, expect, it, vi } from 'vitest';
import { FakeServerProcess } from '../fakes/fakeServerProcess.js';
import { secondLaunchAction, startLocalServer, stopOnQuit, type QuitEvent } from './localServer.js';
import type { ServerCommand } from './serverProcess.js';

const bundled: ServerCommand = { command: '/install/resources/server/MediaMan.Server', args: [] };

function quitEvent(): QuitEvent & { prevented: number } {
  const event = {
    prevented: 0,
    preventDefault() {
      event.prevented++;
    },
  };
  return event;
}

async function settled(): Promise<void> {
  await new Promise((resolve) => setTimeout(resolve, 0));
}

describe('startLocalServer', () => {
  it('starts the server the command names and returns its URL', async () => {
    const fake = new FakeServerProcess('http://127.0.0.1:8420');
    const created: ServerCommand[] = [];

    const local = await startLocalServer(bundled, (command) => {
      created.push(command);
      return fake;
    });

    expect(created).toEqual([bundled]);
    expect(local).toEqual({ server: fake, baseUrl: 'http://127.0.0.1:8420' });
    expect(fake.running).toBe(true);
  });

  it('starts nothing without a command', async () => {
    const create = vi.fn(() => new FakeServerProcess());

    expect(await startLocalServer(undefined, create)).toBeUndefined();
    expect(create).not.toHaveBeenCalled();
  });

  it("rejects with the server's message when it can't start", async () => {
    const fake = new FakeServerProcess();
    fake.failNextStart(new Error('The MediaMan server stopped before it was ready (exit code 1). Restart MediaMan.'));

    await expect(startLocalServer(bundled, () => fake)).rejects.toThrow('Restart MediaMan.');
    expect(fake.running).toBe(false);
  });
});

describe('stopOnQuit', () => {
  it('holds the first quit until MPV and the server stopped, then quits once more and lets that through', async () => {
    const fake = new FakeServerProcess();
    await fake.start();
    const stopPlayer = vi.fn(() => Promise.resolve());
    const quit = vi.fn();
    const onQuit = stopOnQuit(
      () => [
        { name: 'MPV', stop: stopPlayer },
        { name: 'the MediaMan server', stop: () => fake.stop() },
      ],
      quit,
    );

    const first = quitEvent();
    onQuit(first);
    expect(first.prevented).toBe(1);
    expect(quit).not.toHaveBeenCalled();
    await settled();
    expect(stopPlayer).toHaveBeenCalledTimes(1);
    expect(fake.stopCalls).toBe(1);
    expect(fake.running).toBe(false);
    expect(quit).toHaveBeenCalledTimes(1);

    const second = quitEvent();
    onQuit(second);
    expect(second.prevented).toBe(0);
    expect(fake.stopCalls).toBe(1);
  });

  it('waits for the slowest part before quitting', async () => {
    let finishPlayer = (): void => undefined;
    const player = new Promise<void>((resolve) => {
      finishPlayer = resolve;
    });
    const fake = new FakeServerProcess();
    await fake.start();
    const quit = vi.fn();

    stopOnQuit(() => [{ name: 'MPV', stop: () => player }, { name: 'the MediaMan server', stop: () => fake.stop() }], quit)(quitEvent());
    await settled();
    expect(fake.running).toBe(false);
    expect(quit).not.toHaveBeenCalled();

    finishPlayer();
    await settled();
    expect(quit).toHaveBeenCalledTimes(1);
  });

  it('quits even when stopping fails, and says what failed', async () => {
    const failing = new FakeServerProcess();
    failing.stop = () => Promise.reject(new Error('access denied'));
    const quit = vi.fn();
    const log = vi.fn();

    stopOnQuit(() => [{ name: 'the MediaMan server', stop: () => failing.stop() }], quit, log)(quitEvent());
    await settled();

    expect(log).toHaveBeenCalledWith('Could not stop the MediaMan server: access denied');
    expect(quit).toHaveBeenCalledTimes(1);
  });

  it('lets every quit through with nothing to stop', () => {
    const quit = vi.fn();
    const event = quitEvent();

    stopOnQuit(() => [], quit)(event);

    expect(event.prevented).toBe(0);
    expect(quit).not.toHaveBeenCalled();
  });
});

describe('secondLaunchAction', () => {
  it('shows the running window, or opens one when there is none', () => {
    expect(secondLaunchAction(false, true)).toBe('focus');
    expect(secondLaunchAction(false, false)).toBe('open');
  });

  it('starts afresh once a quitting app has exited', () => {
    expect(secondLaunchAction(true, true)).toBe('relaunch');
    expect(secondLaunchAction(true, false)).toBe('relaunch');
  });
});
