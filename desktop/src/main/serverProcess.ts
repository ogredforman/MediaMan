// The local MediaMan server the desktop app spawns in Local mode (SPEC §10.1, §10.3).
import { spawn } from 'node:child_process';
import path from 'node:path';
import { createInterface } from 'node:readline';

export interface IServerProcess {
  start(): Promise<{ baseUrl: string }>;
  stop(): Promise<void>;
}

/** The server's default port (`ServerOptions.DefaultPort`). */
export const DEFAULT_SERVER_PORT = 8420;

export interface ServerCommand {
  command: string;
  args: string[];
}

/** A spawned server, narrowed so tests can stand in for a real child process. */
export interface ServerChild {
  /** SIGTERM asks the server to exit (closing its stdin, which also works on Windows); SIGKILL ends it. */
  kill(signal: 'SIGTERM' | 'SIGKILL'): void;
  /** Called once, when the process exits or fails to start. */
  onExit(listener: (code: number | null, error?: Error) => void): void;
}

export type SpawnServer = (command: ServerCommand, env: NodeJS.ProcessEnv, log: (line: string) => void) => ServerChild;

export interface ServerProcessOptions {
  command: ServerCommand;
  port?: number;
  env?: NodeJS.ProcessEnv;
  /** The web UI's origin, which the spawned server lets call its API (CORS, `MediaMan:AllowedOrigins`). */
  allowedOrigin?: string;
  /** What to try when the server stops before it is ready; defaults to checking `MEDIAMAN_SERVER_PATH`. */
  startFailureHint?: string;
  healthTimeoutMs?: number;
  pollIntervalMs?: number;
  stopGraceMs?: number;
  spawn?: SpawnServer;
  fetch?: typeof fetch;
  log?: (line: string) => void;
}

/**
 * Starts the one line the server writes when it refuses to start (`DatabaseMigrator.FatalPrefix`), such as a database
 * it couldn't upgrade; the rest of the line says what happened and what to do.
 */
export const SERVER_FATAL_PREFIX = 'MEDIAMAN-FATAL: ';

/** Says what to try when the packaged app's own server stops before it is ready. */
export const BUNDLED_SERVER_HINT = 'Restart MediaMan, and reinstall it if this keeps happening.';

/**
 * The server build to run: `MEDIAMAN_SERVER_PATH` (a dev override) wins, else the packaged app's bundled server. A
 * `.dll` runs under `dotnet`, anything else is run directly. Neither means the desktop app doesn't start a server
 * (in development one runs on its own). A relative `MEDIAMAN_SERVER_PATH` is taken from where
 * `npm` was run (`INIT_CWD`), not `desktop/`, where `npm start -w desktop` runs.
 */
export function resolveServerCommand(
  env: Readonly<Record<string, string | undefined>>,
  cwd: string = process.cwd(),
  bundledServer?: string,
): ServerCommand | undefined {
  const raw = env.MEDIAMAN_SERVER_PATH?.trim();
  if (!raw) return bundledServer === undefined ? undefined : { command: bundledServer, args: [] };
  const serverPath = path.isAbsolute(raw) ? raw : path.resolve(cwd, env.INIT_CWD?.trim() ?? '', raw);
  return serverPath.toLowerCase().endsWith('.dll')
    ? { command: 'dotnet', args: [serverPath] }
    : { command: serverPath, args: [] };
}

/** `MEDIAMAN_SERVER_PORT`, or the server's default port. */
export function resolveServerPort(env: Readonly<Record<string, string | undefined>>): number {
  const raw = env.MEDIAMAN_SERVER_PORT?.trim();
  if (!raw) return DEFAULT_SERVER_PORT;
  const port = Number(raw);
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    throw new Error(`MEDIAMAN_SERVER_PORT "${raw}" is not a port. Set it to a number from 1 to 65535, or unset it to use ${String(DEFAULT_SERVER_PORT)}.`);
  }
  return port;
}

/** The address of the server this app starts on loopback at `port`. */
export function localServerBaseUrl(port: number): string {
  return `http://127.0.0.1:${String(port)}`;
}

/**
 * Starts the server on loopback and resolves once `GET /health` answers. If a MediaMan server already answers on the
 * port, it is used as is and left running on stop, since this app didn't start it.
 */
export class ServerProcess implements IServerProcess {
  private readonly port: number;
  private readonly baseUrl: string;
  private readonly healthTimeoutMs: number;
  private readonly pollIntervalMs: number;
  private readonly stopGraceMs: number;
  private readonly spawnServer: SpawnServer;
  private readonly fetchFn: typeof fetch;
  private readonly log: (line: string) => void;
  private readonly startFailureHint: string;
  private starting: Promise<{ baseUrl: string }> | undefined;
  private child: ServerChild | undefined;
  private exit: Promise<void> | undefined;
  private exited = false;

  constructor(private readonly options: ServerProcessOptions) {
    this.port = options.port ?? DEFAULT_SERVER_PORT;
    this.baseUrl = localServerBaseUrl(this.port);
    this.healthTimeoutMs = options.healthTimeoutMs ?? 30_000;
    this.pollIntervalMs = options.pollIntervalMs ?? 250;
    this.stopGraceMs = options.stopGraceMs ?? 5_000;
    this.spawnServer = options.spawn ?? spawnServerChild;
    this.fetchFn = options.fetch ?? fetch;
    this.startFailureHint =
      options.startFailureHint ?? 'Check the server output, and that MEDIAMAN_SERVER_PATH points at a working server build.';
    this.log =
      options.log ??
      ((line) => {
        console.log(`[server] ${line}`);
      });
  }

  start(): Promise<{ baseUrl: string }> {
    this.starting ??= this.run().catch((err: unknown) => {
      this.starting = undefined;
      throw err;
    });
    return this.starting;
  }

  async stop(): Promise<void> {
    this.starting = undefined;
    const child = this.child;
    const exit = this.exit;
    this.child = undefined;
    if (!child || !exit || this.exited) return;

    child.kill('SIGTERM');
    if (await settlesWithin(exit, this.stopGraceMs)) return;
    this.log(`The server didn't exit within ${String(this.stopGraceMs / 1000)} s; killing it.`);
    child.kill('SIGKILL');
    // Never hold the app's quit for good on a process that won't report its end.
    if (!(await settlesWithin(exit, this.stopGraceMs))) this.log("The server still hasn't reported its exit; quitting anyway.");
  }

  private async run(): Promise<{ baseUrl: string }> {
    if (await this.isHealthy()) {
      this.log(`Using the MediaMan server already running at ${this.baseUrl}.`);
      return { baseUrl: this.baseUrl };
    }

    let exitDetail: string | undefined;
    let fatal: string | undefined;
    this.exited = false;
    const env: NodeJS.ProcessEnv = {
      ...(this.options.env ?? process.env),
      MediaMan__Server__Port: String(this.port),
      // The server stops when this app closes its stdin, or dies (PLAN 3.5.15).
      MediaMan__Server__StopWhenStdinCloses: 'true',
    };
    if (this.options.allowedOrigin) env.MediaMan__AllowedOrigins__0 = this.options.allowedOrigin;
    const child = this.spawnServer(this.options.command, env, (line) => {
      if (line.startsWith(SERVER_FATAL_PREFIX)) fatal = line.slice(SERVER_FATAL_PREFIX.length).trim();
      this.log(line);
    });
    this.child = child;
    this.exit = new Promise<void>((resolve) => {
      child.onExit((code, error) => {
        this.exited = true;
        exitDetail = error ? error.message : `exit code ${code === null ? 'unknown' : String(code)}`;
        resolve();
      });
    });

    const deadline = Date.now() + this.healthTimeoutMs;
    for (;;) {
      if (this.hasExited()) {
        this.child = undefined;
        // The server's own explanation, when it gave one, already says what to do.
        throw new Error(
          fatal ?? `The MediaMan server stopped before it was ready (${exitDetail ?? 'no detail'}). ${this.startFailureHint}`,
        );
      }
      if (await this.isHealthy()) return { baseUrl: this.baseUrl };
      if (Date.now() >= deadline) {
        await this.stop();
        throw new Error(
          `The MediaMan server didn't answer at ${this.baseUrl}/health within ${String(this.healthTimeoutMs / 1000)} s. Check the server output, or free port ${String(this.port)} (MEDIAMAN_SERVER_PORT picks another).`,
        );
      }
      await delay(this.pollIntervalMs);
    }
  }

  // A method, so the start loop sees the flag the exit listener sets.
  private hasExited(): boolean {
    return this.exited;
  }

  private async isHealthy(): Promise<boolean> {
    try {
      const response = await this.fetchFn(`${this.baseUrl}/health`, { signal: AbortSignal.timeout(2_000) });
      if (!response.ok) return false;
      const body = (await response.json()) as { status?: unknown } | null;
      return body?.status === 'healthy';
    } catch {
      return false;
    }
  }
}

/** Spawns the server with its output logged line by line and stdin held open as the stop request. */
export function spawnServerChild(command: ServerCommand, env: NodeJS.ProcessEnv, log: (line: string) => void): ServerChild {
  // stdin stays open and unwritten: closing it is the request to stop, and it closes on its own if this app dies.
  const child = spawn(command.command, command.args, { env, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
  child.stdin.on('error', () => {
    // The server is already gone; there is nothing to tell it.
  });
  // Whole lines, however the output is chunked, so a MEDIAMAN-FATAL line arrives in one piece.
  for (const stream of [child.stdout, child.stderr]) {
    createInterface({ input: stream, crlfDelay: Infinity }).on('line', (line) => {
      if (line.trim()) log(line);
    });
  }
  return {
    kill: (signal) => {
      if (signal === 'SIGTERM') {
        child.stdin.end();
        // On Windows SIGTERM is an instant kill with no clean shutdown, so closing stdin is the whole request there.
        if (process.platform === 'win32') return;
      }
      child.kill(signal);
    },
    onExit: (listener) => {
      let done = false;
      const finish = (code: number | null): void => {
        if (!done) listener(code);
        done = true;
      };
      // 'close' comes after the output has been read, so a last MEDIAMAN-FATAL line is seen before the exit. A process
      // the server started (ffprobe) can hold copies of the output pipes open, so 'exit' plus a moment ends the wait.
      child.once('close', finish);
      child.once('exit', (code) => {
        setTimeout(() => {
          finish(code);
        }, CLOSE_AFTER_EXIT_MS).unref();
      });
      child.once('error', (error) => {
        if (!done) listener(null, error);
        done = true;
      });
    },
  };
}

/** How long after the server exits to wait for its output pipes to close. */
const CLOSE_AFTER_EXIT_MS = 1_000;

function delay(ms: number): Promise<void> {
  return new Promise((resolve) => {
    setTimeout(resolve, ms);
  });
}

async function settlesWithin(promise: Promise<void>, ms: number): Promise<boolean> {
  let timer: NodeJS.Timeout | undefined;
  const timeout = new Promise<false>((resolve) => {
    timer = setTimeout(() => {
      resolve(false);
    }, ms);
  });
  try {
    return await Promise.race([promise.then(() => true as const), timeout]);
  } finally {
    clearTimeout(timer);
  }
}
