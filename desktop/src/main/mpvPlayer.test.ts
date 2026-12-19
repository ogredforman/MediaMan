import { existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { contractPlay, describePlayerContract, settle } from '../fakes/playerContract.js';
import {
  ipcPathFor,
  mpvArgs,
  mpvAssetsIn,
  MpvPlayer,
  PlayerStartError,
  redactUrls,
  resolveMpvPath,
  windowIdOf,
  type MpvChild,
  type MpvConnection,
  type MpvPlayerOptions,
} from './mpvPlayer.js';
import type { PlayerEndReason, PlayerProgress, PlayerState } from './player.js';

/** A stand-in MPV process: answers IPC the way MPV does, and tests decide what it sends and when it exits. */
class FakeMpv {
  readonly spawned: { command: string; args: string[] }[] = [];
  readonly commands: unknown[][] = [];
  readonly signals: string[] = [];
  failSpawn: Error | undefined;
  /** Spawns that exited before MPV could start. */
  startFailures = 0;
  exitBeforeIpc = false;
  refuseConnects = 0;
  neverConnect = false;
  ignoreQuit = false;
  position = 0;
  private exitListener: ((code: number | null, error?: Error) => void) | undefined;
  private pendingExit: [number | null, Error | undefined] | undefined;
  private dataListener: ((chunk: string) => void) | undefined;
  closed = false;
  /** Set to make the MPV check refuse the path with this message. */
  refuseCheck: string | undefined;

  readonly options: Pick<MpvPlayerOptions, 'spawn' | 'checkExecutable' | 'connect' | 'ipcPath' | 'log'> = {
    checkExecutable: () => Promise.resolve(this.refuseCheck === undefined ? { ok: true } : { ok: false, message: this.refuseCheck }),
    spawn: (command, args) => {
      this.spawned.push({ command, args });
      this.exitListener = undefined;
      this.pendingExit = undefined;
      this.dataListener = undefined;
      this.closed = false;
      const child: MpvChild = {
        kill: (signal) => {
          this.signals.push(signal);
          this.exit(null);
        },
        onExit: (listener) => {
          this.exitListener = listener;
          if (this.pendingExit) this.exit(...this.pendingExit);
        },
      };
      if (this.failSpawn) {
        const error = this.failSpawn;
        this.failSpawn = undefined;
        this.startFailures++;
        this.exit(null, error);
      } else if (this.exitBeforeIpc) {
        this.exitBeforeIpc = false;
        this.startFailures++;
        this.exit(1);
      }
      return child;
    },
    connect: () => {
      if (this.neverConnect || this.refuseConnects-- > 0) return Promise.reject(new Error('ENOENT'));
      const connection: MpvConnection = {
        write: (data) => {
          for (const line of data.split('\n')) if (line) this.onCommand(JSON.parse(line) as { command: unknown[]; request_id?: number });
        },
        onData: (listener) => {
          this.dataListener = listener;
        },
        close: () => {
          this.closed = true;
        },
      };
      return Promise.resolve(connection);
    },
    ipcPath: (id) => `ipc-${id}`,
    log: () => undefined,
  };

  /** Sends raw IPC text, as MPV writes it. */
  sendRaw(text: string): void {
    this.dataListener?.(text);
  }

  send(message: object): void {
    this.sendRaw(`${JSON.stringify(message)}\n`);
  }

  /** Exits now, or as soon as the player listens for the exit. */
  exit(code: number | null, error?: Error): void {
    if (!this.exitListener) {
      this.pendingExit = [code, error];
      return;
    }
    const listener = this.exitListener;
    this.exitListener = undefined;
    this.pendingExit = undefined;
    listener(code, error);
  }

  private onCommand(message: { command: unknown[]; request_id?: number }): void {
    this.commands.push(message.command);
    const [name] = message.command;
    if (name === 'quit' && !this.ignoreQuit) {
      queueMicrotask(() => {
        this.send({ event: 'end-file', reason: 'quit' });
        this.exit(0);
      });
    } else if (name === 'loadfile') {
      // MPV ends the old file, after a last position from it, then starts the new one.
      queueMicrotask(() => {
        this.send({ event: 'property-change', id: 1, name: 'time-pos', data: 9999 });
        this.send({ event: 'end-file', reason: 'stop' });
        this.send({ event: 'start-file' });
      });
    } else if (name === 'get_property') {
      queueMicrotask(() => {
        this.send({ data: this.position, error: 'success', request_id: message.request_id });
      });
    }
  }
}

/** The IPC commands `IPlayer.command` sends. */
function isPlayerCommand([name, property]: unknown[]): boolean {
  return name === 'cycle' || name === 'seek' || name === 'frame-step' || name === 'frame-back-step' || (name === 'set_property' && (property === 'volume' || property === 'speed' || property === 'aid' || property === 'sid'));
}

function setUp(options: Partial<MpvPlayerOptions> = {}) {
  const mpv = new FakeMpv();
  const player = new MpvPlayer({ mpvPath: 'mpv', connectRetryMs: 1, connectTimeoutMs: 50, stopGraceMs: 20, ...mpv.options, ...options });
  const progress: PlayerProgress[] = [];
  const ended: [PlayerEndReason, string | undefined][] = [];
  const states: PlayerState[] = [];
  player.onProgress((p) => progress.push(p));
  player.onEnded((reason, detail) => ended.push([reason, detail]));
  player.onState((state) => states.push(state));
  return { mpv, player, progress, ended, states };
}

describePlayerContract('MpvPlayer', () => {
  const mpv = new FakeMpv();
  const player = new MpvPlayer({ mpvPath: 'mpv', connectRetryMs: 1, connectTimeoutMs: 50, stopGraceMs: 20, ...mpv.options });
  return {
    player,
    progress: async (p) => {
      mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: p.positionSeconds });
      mpv.send({ event: 'property-change', id: 2, name: 'duration', data: p.durationSeconds });
      mpv.send({ event: 'property-change', id: 3, name: 'pause', data: !p.paused });
      mpv.send({ event: 'property-change', id: 3, name: 'pause', data: p.paused });
      await settle();
    },
    state: async (change) => {
      const properties: [number, string, unknown][] = [
        [1, 'time-pos', change.positionSeconds],
        [2, 'duration', change.durationSeconds],
        [10, 'demuxer-cache-time', change.bufferedSeconds],
        [3, 'pause', change.paused],
        [9, 'paused-for-cache', change.buffering],
        [6, 'volume', change.volume],
        [7, 'mute', change.muted],
        [11, 'speed', change.speed],
      ];
      for (const [id, name, data] of properties) if (data !== undefined) mpv.send({ event: 'property-change', id, name, data });
      await settle();
    },
    commandsReceived: () => mpv.commands.filter(isPlayerCommand).length,
    end: async (reason, detail) => {
      mpv.send(reason === 'eof' ? { event: 'end-file', reason: 'eof' } : { event: 'end-file', reason: 'error', file_error: detail });
      mpv.exit(reason === 'eof' ? 0 : 2);
      await settle();
    },
    reachCredits: async () => {
      mpv.send({ event: 'property-change', id: 2, name: 'duration', data: 1380 });
      mpv.send({ event: 'property-change', id: 5, name: 'chapter-list', data: [{ title: 'Episode', time: 0 }, { title: 'Credits', time: 1290 }] });
      mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 1291 });
      await settle();
    },
    reachEnd: async () => {
      mpv.send({ event: 'property-change', id: 4, name: 'eof-reached', data: true });
      await settle();
    },
    failNextStart: () => {
      mpv.failSpawn = new Error('spawn mpv ENOENT');
    },
    launches: () => mpv.spawned.length - mpv.startFailures,
  };
});

describe('MpvPlayer', () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it('launches MPV with its IPC server, the title, the start position and the URL last', async () => {
    const { mpv, player } = setUp();

    await player.play({ ...contractPlay, startSeconds: 95.5 });

    expect(mpv.spawned).toEqual([
      {
        command: 'mpv',
        args: [
          `--input-ipc-server=ipc-${String(process.pid)}-1`,
          '--force-window=yes',
          '--osc=yes',
          '--osd-bar=yes',
          '--idle=no',
          '--keep-open=yes',
          '--force-media-title=Alien (1979)',
          '--start=95.5',
          '--',
          contractPlay.url,
        ],
      },
    ]);
    expect(mpv.commands).toEqual([
      ['observe_property', 1, 'time-pos'],
      ['observe_property', 2, 'duration'],
      ['observe_property', 3, 'pause'],
      ['observe_property', 4, 'eof-reached'],
      ['observe_property', 5, 'chapter-list'],
      ['observe_property', 6, 'volume'],
      ['observe_property', 7, 'mute'],
      ['observe_property', 8, 'track-list'],
      ['observe_property', 9, 'paused-for-cache'],
      ['observe_property', 10, 'demuxer-cache-time'],
      ['observe_property', 11, 'speed'],
    ]);
  });

  it('sends each command to MPV', async () => {
    const { mpv, player } = setUp();
    await player.play(contractPlay);

    player.command({ type: 'togglePause' });
    player.command({ type: 'seekTo', seconds: 600.5 });
    player.command({ type: 'seekBy', seconds: -10 });
    player.command({ type: 'setVolume', volume: 35 });
    player.command({ type: 'toggleMute' });
    player.command({ type: 'setSpeed', speed: 1.25 });
    player.command({ type: 'frameStep', direction: 'forward' });
    player.command({ type: 'frameStep', direction: 'back' });
    player.command({ type: 'selectAudio', trackId: 2 });
    player.command({ type: 'selectSubtitle', trackId: 3 });
    player.command({ type: 'selectSubtitle', trackId: null });

    expect(mpv.commands.filter(isPlayerCommand)).toEqual([
      ['cycle', 'pause'],
      ['seek', 600.5, 'absolute'],
      ['seek', -10, 'relative'],
      ['set_property', 'volume', 35],
      ['cycle', 'mute'],
      ['set_property', 'speed', 1.25],
      ['frame-step'],
      ['frame-back-step'],
      ['set_property', 'aid', 2],
      ['set_property', 'sid', 3],
      ['set_property', 'sid', 'no'],
    ]);
  });

  it('ignores commands while a replacing file is still loading', async () => {
    const { mpv, player } = setUp();
    await player.play(contractPlay);
    const replacing = player.play({ ...contractPlay, title: 'Aliens (1986)' });
    player.command({ type: 'seekBy', seconds: 30 });
    await replacing;
    await settle();
    player.command({ type: 'seekBy', seconds: 10 });

    // The replace's own subtitle reset, then only the seek sent after the new file loaded.
    expect(mpv.commands.filter(isPlayerCommand)).toEqual([['set_property', 'sid', 'auto'], ['seek', 10, 'relative']]);
  });

  it('turns subtitles off for the next file when its profile keeps them off', async () => {
    const { mpv, player } = setUp();
    await player.play(contractPlay);
    await player.play({ ...contractPlay, title: 'Aliens (1986)', subtitlesOff: true });

    expect(mpv.commands).toContainEqual(['set_property', 'sid', 'no']);
  });

  it('sends position changes at most every 250 ms, the latest when the wait ends', async () => {
    vi.useFakeTimers();
    const { mpv, player, states } = setUp();
    await player.play(contractPlay);
    const before = states.length;

    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 1 });
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 1.1 });
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 1.2 });
    vi.advanceTimersByTime(249);
    expect(states.slice(before).map((s) => s.positionSeconds)).toEqual([1]);
    vi.advanceTimersByTime(1);
    vi.advanceTimersByTime(250);
    mpv.send({ event: 'property-change', id: 7, name: 'mute', data: true });

    expect(states.slice(before).map((s) => [s.positionSeconds, s.muted])).toEqual([
      [1, false],
      [1.2, false],
      [1.2, true],
    ]);
  });

  it('reports the audio and subtitle tracks with the selected ones, leaving out video and malformed entries', async () => {
    const { mpv, player, states } = setUp();
    await player.play(contractPlay);

    mpv.send({
      event: 'property-change',
      id: 8,
      name: 'track-list',
      data: [
        { id: 1, type: 'video', selected: true },
        { id: 1, type: 'audio', lang: 'eng', title: 'Surround 5.1', selected: true },
        { id: 2, type: 'audio', lang: 'ger', selected: false },
        { id: 1, type: 'sub', lang: 'eng', forced: true, selected: false },
        { id: 2, type: 'sub', title: 'en', external: true, selected: true },
        { type: 'sub', lang: 'fre' },
        null,
      ],
    });

    expect(states.at(-1)).toMatchObject({
      audioTracks: [
        { id: 1, language: 'eng', title: 'Surround 5.1', forced: false, external: false, selected: true },
        { id: 2, language: 'ger', forced: false, external: false, selected: false },
      ],
      subtitleTracks: [
        { id: 1, language: 'eng', forced: true, external: false, selected: false },
        { id: 2, title: 'en', forced: false, external: true, selected: true },
      ],
    });
  });

  describe('the stored track choice', () => {
    const trackList = (data: unknown[]) => ({ event: 'property-change', id: 8, name: 'track-list', data });
    const embedded = [
      { id: 1, type: 'audio', lang: 'eng', selected: true },
      { id: 2, type: 'audio', lang: 'jpn', selected: false },
      { id: 1, type: 'sub', lang: 'eng', title: 'SDH', selected: false },
    ];
    const choice = {
      audio: { languageTags: ['ja', 'jpn'], forced: false, external: false },
      subtitle: { languageTags: ['en', 'eng'], forced: false, external: true },
    };
    const selections = (commands: unknown[][]) => commands.filter(([name, property]) => name === 'set_property' && (property === 'aid' || property === 'sid'));

    it('selects the matching tracks once the file has loaded and its external subtitles are in, and only once', async () => {
      const { mpv, player } = setUp();
      await player.play({ ...contractPlay, subtitles: [{ url: 'http://s/en.srt', language: 'en' }], trackChoice: choice });

      mpv.send(trackList(embedded));
      mpv.send({ event: 'file-loaded' });
      expect(selections(mpv.commands)).toEqual([]);

      mpv.send(trackList([...embedded, { id: 2, type: 'sub', lang: 'en', title: 'Show.en.srt', external: true, selected: false }]));
      expect(selections(mpv.commands)).toEqual([
        ['set_property', 'aid', 2],
        ['set_property', 'sid', 2],
      ]);

      // The viewer's later picks change the track list; the choice isn't applied over them.
      mpv.send(trackList(embedded));
      expect(selections(mpv.commands)).toHaveLength(2);
    });

    it('selects at file-loaded when the track list came first and no subtitle is added, keeping the defaults where nothing matches', async () => {
      const { mpv, player } = setUp();
      await player.play({ ...contractPlay, trackChoice: { ...choice, subtitle: { languageTags: ['de'], forced: false, external: false } } });

      mpv.send(trackList(embedded));
      mpv.send({ event: 'file-loaded' });

      expect(selections(mpv.commands)).toEqual([['set_property', 'aid', 2]]);
    });

    it('applies again to the next file loaded into the same MPV', async () => {
      const { mpv, player } = setUp();
      await player.play({ ...contractPlay, trackChoice: choice });
      mpv.send({ event: 'file-loaded' });
      mpv.send(trackList(embedded));
      await player.play({ ...contractPlay, title: 'Next', trackChoice: choice });
      await settle();
      mpv.send({ event: 'file-loaded' });
      mpv.send(trackList(embedded));

      expect(selections(mpv.commands).filter(([, property]) => property === 'aid')).toEqual([
        ['set_property', 'aid', 2],
        ['set_property', 'aid', 2],
      ]);
    });
  });

  it('reports the chapters, and keeps volume and mute for the next file in the same window', async () => {
    const { mpv, player, states } = setUp();
    await player.play(contractPlay);
    mpv.send({ event: 'property-change', id: 5, name: 'chapter-list', data: [{ title: 'Intro', time: 0 }, { time: 90 }] });
    mpv.send({ event: 'property-change', id: 6, name: 'volume', data: 40 });
    mpv.send({ event: 'property-change', id: 7, name: 'mute', data: true });
    mpv.send({ event: 'property-change', id: 11, name: 'speed', data: 1.5 });
    expect(states.at(-1)?.chapters).toEqual([{ title: 'Intro', time: 0 }, { time: 90 }]);

    await player.play({ ...contractPlay, title: 'Aliens (1986)', startSeconds: 120 });
    await settle();

    expect(states.at(-1)).toMatchObject({ title: 'Aliens (1986)', positionSeconds: 120, chapters: [], volume: 40, muted: true, speed: 1.5 });
  });

  it('adds the subtitles once the file has loaded, selecting the default one', async () => {
    const { mpv, player } = setUp();
    await player.play({
      ...contractPlay,
      subtitles: [
        { url: 'http://s/en.srt', language: 'en', title: 'English', isDefault: true },
        { url: 'http://s/fr.srt', language: 'fr' },
        { url: 'http://s/x.srt' },
      ],
    });

    mpv.send({ event: 'file-loaded' });

    expect(mpv.commands.filter(([name]) => name === 'sub-add')).toEqual([
      ['sub-add', 'http://s/en.srt', 'select', 'English', 'en'],
      ['sub-add', 'http://s/fr.srt', 'auto', 'fr', 'fr'],
      ['sub-add', 'http://s/x.srt', 'auto', 'External', ''],
    ]);
  });

  it('loads the next file into the running MPV with its launch options, unpaused, instead of spawning again', async () => {
    const { mpv, player, progress, ended } = setUp();
    await player.play(contractPlay);
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 1370 });
    mpv.send({ event: 'property-change', id: 3, name: 'pause', data: true });
    const before = mpv.commands.length;

    await player.play({
      url: 'http://127.0.0.1:8420/media-files/0190-b/stream?sig=y',
      startSeconds: 0,
      subtitles: [{ url: 'http://s/en.srt', language: 'en' }],
      title: 'Show S01E02 · Two',
      audioLanguages: ['de', 'ger'],
      episodes: { previous: 'Show S01E01 · One' },
    });

    expect(mpv.spawned).toHaveLength(1);
    expect(mpv.commands.slice(before, before + 7)).toEqual([
      ['set_property', 'pause', false],
      ['set_property', 'start', 'none'],
      ['set_property', 'force-media-title', 'Show S01E02 · Two'],
      ['set_property', 'alang', 'de,ger'],
      ['set_property', 'slang', ''],
      ['set_property', 'sid', 'auto'],
      ['loadfile', 'http://127.0.0.1:8420/media-files/0190-b/stream?sig=y', 'replace'],
    ]);
    expect(progress.at(-1)).toEqual({ positionSeconds: 1370, durationSeconds: 0, paused: true });
    expect(ended).toEqual([['quit', undefined]]);

    await settle();
    mpv.send({ event: 'file-loaded' });
    expect(mpv.commands.slice(before + 7)).toEqual([
      ['set_property', 'pause', false],
      ['sub-add', 'http://s/en.srt', 'auto', 'en', 'en'],
    ]);
  });

  it('starts the next file playing when the old one pauses at its end during the hand-over', async () => {
    const { mpv, player, states } = setUp();
    await player.play(contractPlay);
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 1379 });
    const replaced = player.play({ ...contractPlay, title: 'Two' });
    // MPV ran the unpause, then the old file reached its end and keep-open paused it, all before the new start-file.
    mpv.send({ event: 'property-change', id: 4, name: 'eof-reached', data: true });
    mpv.send({ event: 'property-change', id: 3, name: 'pause', data: true });
    const pausedAt = mpv.commands.length;
    await replaced;
    await settle();

    expect(states.at(-1)?.paused).toBe(true);
    expect(mpv.commands.slice(pausedAt)).toEqual([['set_property', 'pause', false]]);
    mpv.send({ event: 'property-change', id: 3, name: 'pause', data: false });
    expect(states.at(-1)).toMatchObject({ paused: false, title: 'Two' });
  });

  it('passes a resume point to the replaced file and keeps the new file going past the old one\'s end-file', async () => {
    const { mpv, player, progress, ended } = setUp();
    await player.play(contractPlay);
    await player.play({ ...contractPlay, startSeconds: 95 });
    await settle();
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 96 });

    expect(mpv.commands).toContainEqual(['set_property', 'start', '95']);
    expect(ended).toEqual([['quit', undefined]]);
    expect(progress.map((p) => p.positionSeconds)).not.toContain(9999);
    player.command({ type: 'togglePause' });
    expect(mpv.commands.at(-1)).toEqual(['cycle', 'pause']);
  });

  it('keeps the newest file when two replaces come before MPV starts either', async () => {
    const { mpv, player, ended } = setUp();
    await player.play(contractPlay);
    void player.play({ ...contractPlay, title: 'Two' });
    await player.play({ ...contractPlay, title: 'Three' });
    await settle();
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 7 });
    player.command({ type: 'toggleMute' });

    expect(ended).toEqual([['quit', undefined], ['quit', undefined]]);
    expect(mpv.closed).toBe(false);
    // One unpause per replace before its loadfile, and one more once the newest file starts.
    expect(mpv.commands.filter(([name, property]) => name === 'set_property' && property === 'pause')).toHaveLength(3);
    expect(mpv.commands.at(-1)).toEqual(['cycle', 'mute']);
  });

  it('spawns a new MPV once the current one has ended', async () => {
    const { mpv, player } = setUp();
    await player.play(contractPlay);
    mpv.send({ event: 'end-file', reason: 'error', file_error: 'loading failed' });
    mpv.exit(2);
    await settle();

    await player.play(contractPlay);

    expect(mpv.spawned).toHaveLength(2);
  });

  it('reports progress every 10 s', async () => {
    vi.useFakeTimers();
    const { mpv, player, progress } = setUp();
    await player.play(contractPlay);
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 42 });
    mpv.send({ event: 'property-change', id: 2, name: 'duration', data: 600 });

    vi.advanceTimersByTime(9_999);
    expect(progress).toEqual([]);
    vi.advanceTimersByTime(1);
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 52 });
    vi.advanceTimersByTime(10_000);

    expect(progress).toEqual([
      { positionSeconds: 42, durationSeconds: 600, paused: false },
      { positionSeconds: 52, durationSeconds: 600, paused: false },
    ]);
  });

  it('reports on pause and unpause, but not for an unchanged pause state', async () => {
    const { mpv, player, progress } = setUp();
    await player.play(contractPlay);
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 10 });

    mpv.send({ event: 'property-change', id: 3, name: 'pause', data: false });
    mpv.send({ event: 'property-change', id: 3, name: 'pause', data: true });
    mpv.send({ event: 'property-change', id: 3, name: 'pause', data: false });

    expect(progress.map((p) => p.paused)).toEqual([true, false]);
  });

  it('reports where a seek landed once playback restarts', async () => {
    const { mpv, player, progress } = setUp();
    await player.play(contractPlay);
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 10 });
    mpv.send({ event: 'playback-restart' }); // the first start isn't a seek

    mpv.position = 300;
    mpv.send({ event: 'seek' });
    mpv.send({ event: 'playback-restart' });
    await settle();

    expect(progress).toEqual([{ positionSeconds: 300, durationSeconds: 0, paused: false }]);
    expect(mpv.commands.filter(([name]) => name === 'get_property')).toEqual([['get_property', 'time-pos']]);
  });

  it('reads IPC lines split across chunks and several lines in one chunk, skipping replies and junk', async () => {
    const { mpv, player, progress } = setUp();
    await player.play(contractPlay);

    mpv.sendRaw('{"error":"success","request_id":0}\nnot json\n{"event":"property-change","id":1,"na');
    mpv.sendRaw('me":"time-pos","data":7}\n{"event":"property-change","id":3,"name":"pause","data":true}\n');

    expect(progress).toEqual([{ positionSeconds: 7, durationSeconds: 0, paused: true }]);
  });

  it('reports the last position when MPV quits, then ends', async () => {
    const { mpv, player, progress, ended } = setUp();
    await player.play(contractPlay);
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 61 });
    mpv.send({ event: 'property-change', id: 2, name: 'duration', data: 600 });

    mpv.send({ event: 'end-file', reason: 'quit' });
    mpv.exit(0);
    await settle();

    expect(progress).toEqual([{ positionSeconds: 61, durationSeconds: 600, paused: false }]);
    expect(ended).toEqual([['quit', undefined]]);
    expect(mpv.closed).toBe(true);
  });

  it('ends with an error when MPV exits abnormally without ending the file', async () => {
    const { mpv, player, ended } = setUp();
    await player.play(contractPlay);

    mpv.exit(3);
    await settle();

    expect(ended).toEqual([['error', 'MPV exited with code 3.']]);
  });

  it('reports the credits once, where the chapters put them, and only after the position gets there', async () => {
    const { mpv, player, progress } = setUp();
    const credits: number[] = [];
    player.onCredits(() => credits.push(progress.at(-1)?.positionSeconds ?? -1));
    await player.play(contractPlay);

    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 1300 });
    mpv.send({ event: 'property-change', id: 5, name: 'chapter-list', data: [{ title: 'Credits', time: 1290 }, { title: 'Stinger', time: 1340 }] });
    expect(credits).toEqual([]);

    mpv.send({ event: 'property-change', id: 5, name: 'chapter-list', data: [{ title: 'Episode', time: 0 }, { title: 'ED', time: 1290 }, { time: 'x' }, 'junk'] });
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 1310 });
    mpv.send({ event: 'property-change', id: 1, name: 'time-pos', data: 1320 });

    expect(credits).toEqual([1300]);
  });

  it('reports the end of the file each time playback gets back there, without ending', async () => {
    const { mpv, player, ended } = setUp();
    let reached = 0;
    player.onEndReached(() => reached++);
    await player.play(contractPlay);

    for (const data of [true, true, false, true]) mpv.send({ event: 'property-change', id: 4, name: 'eof-reached', data });

    expect(reached).toBe(2);
    expect(ended).toEqual([]);
  });

  it('retries the IPC connection until MPV has opened it', async () => {
    const { mpv, player } = setUp();
    mpv.refuseConnects = 3;

    await player.play(contractPlay);

    expect(mpv.commands).toContainEqual(['observe_property', 1, 'time-pos']);
  });

  it("rejects with the MPV path when MPV can't be spawned", async () => {
    const { mpv, player, ended } = setUp({ mpvPath: '/opt/mpv/mpv' });
    mpv.failSpawn = new Error('spawn /opt/mpv/mpv ENOENT');

    const play = player.play(contractPlay);

    await expect(play).rejects.toBeInstanceOf(PlayerStartError);
    await expect(play).rejects.toThrow(
      "MPV couldn't be started (spawn /opt/mpv/mpv ENOENT). Check that MPV is installed and that the MPV path (/opt/mpv/mpv) points at it.",
    );
    expect(ended).toEqual([]);
  });

  it('never spawns a path the MPV check refuses', async () => {
    const { mpv, player, ended } = setUp({ mpvPath: 'C:/Windows/notepad.exe' });
    mpv.refuseCheck = "C:/Windows/notepad.exe isn't MPV, so MediaMan won't run it.";

    const play = player.play(contractPlay);

    await expect(play).rejects.toBeInstanceOf(PlayerStartError);
    await expect(play).rejects.toThrow("C:/Windows/notepad.exe isn't MPV, so MediaMan won't run it.");
    expect(mpv.spawned).toEqual([]);
    expect(ended).toEqual([]);
  });

  it('rejects when MPV exits before its IPC answers', async () => {
    const { mpv, player } = setUp();
    mpv.exitBeforeIpc = true;

    await expect(player.play(contractPlay)).rejects.toThrow("MPV couldn't be started (it exited with code 1).");
  });

  it("kills MPV and rejects when its IPC doesn't answer in time", async () => {
    const { mpv, player, ended } = setUp();
    mpv.neverConnect = true;

    await expect(player.play(contractPlay)).rejects.toThrow(/didn't answer on ipc-.* within 0.05 s/);
    expect(mpv.signals).toEqual(['SIGKILL']);
    expect(ended).toEqual([]);
  });

  it('rejects as stopped, not as a start failure, when stopped while MPV is starting', async () => {
    const { mpv, player, ended } = setUp({ connectTimeoutMs: 1_000 });
    mpv.refuseConnects = 1_000;

    const play = player.play(contractPlay);
    await settle();
    await player.stop();

    await expect(play).rejects.toThrow('Playback was stopped before MPV started.');
    expect(ended).toEqual([]);
  });

  it("kills MPV when it doesn't quit within the grace period", async () => {
    const { mpv, player, ended } = setUp();
    await player.play(contractPlay);
    mpv.ignoreQuit = true;

    await player.stop();

    expect(mpv.commands).toContainEqual(['quit']);
    expect(mpv.signals).toEqual(['SIGKILL']);
    expect(ended).toEqual([['quit', undefined]]);
  });
});

describe('redactUrls', () => {
  it('drops the query string, where the stream signature is, from URLs MPV prints', () => {
    expect(redactUrls('Playing: http://127.0.0.1:8420/media-files/a/stream?exp=1&sig=SECRET')).toBe(
      'Playing: http://127.0.0.1:8420/media-files/a/stream?…',
    );
    expect(redactUrls('[sub] HTTPS://h/s.srt#x?sig=SECRET and http://h/b?sig=2 done')).toBe('[sub] HTTPS://h/s.srt?… and http://h/b?… done');
    expect(redactUrls('Exiting... (Quit)')).toBe('Exiting... (Quit)');
  });
});

describe('resolveMpvPath', () => {
  it('uses MEDIAMAN_MPV_PATH, or mpv from PATH', () => {
    expect(resolveMpvPath({ MEDIAMAN_MPV_PATH: ' /usr/local/bin/mpv ' })).toBe('/usr/local/bin/mpv');
    expect(resolveMpvPath({ MEDIAMAN_MPV_PATH: '  ' })).toBe('mpv');
    expect(resolveMpvPath({})).toBe('mpv');
  });
});

describe('ipcPathFor', () => {
  it('uses a named pipe on Windows and a socket in the temp directory elsewhere', () => {
    expect(ipcPathFor('win32', 'C:\\Temp', '12-1')).toBe('\\\\.\\pipe\\mediaman-mpv-12-1');
    expect(ipcPathFor('linux', '/tmp', '12-1')).toMatch(/^[/\\]tmp[/\\]mediaman-mpv-12-1\.sock$/);
  });
});

describe('mpvArgs', () => {
  it('leaves out the start position at 0, and keeps a URL starting with a dash after --', () => {
    expect(mpvArgs({ ...contractPlay, url: '-weird' }, 'p')).toEqual([
      '--input-ipc-server=p',
      '--force-window=yes',
      '--osc=yes',
      '--osd-bar=yes',
      '--idle=no',
      '--keep-open=yes',
      '--force-media-title=Alien (1979)',
      '--',
      '-weird',
    ]);
  });

  it('passes the language preferences as --alang and --slang, and leaves out empty ones', () => {
    const args = mpvArgs({ ...contractPlay, audioLanguages: ['de', 'ger', 'deu', 'en', 'eng'], subtitleLanguages: [] }, 'p');
    expect(args.slice(args.indexOf('--force-media-title=Alien (1979)') + 1)).toEqual(['--alang=de,ger,deu,en,eng', '--', contractPlay.url]);
  });

  it('starts with no subtitle track when subtitles are off, instead of --slang', () => {
    const args = mpvArgs({ ...contractPlay, subtitleLanguages: ['en', 'eng'], subtitlesOff: true }, 'p');
    expect(args.slice(args.indexOf('--force-media-title=Alien (1979)') + 1)).toEqual(['--sid=no', '--', contractPlay.url]);
  });

  it('draws into the window it is given instead of opening one, leaving the keyboard and controls to the app', () => {
    const handle = Buffer.alloc(8);
    handle.writeBigUInt64LE(0x2_0a3cn);
    const args = mpvArgs({ ...contractPlay, embedIn: handle }, 'p');

    expect(args.slice(0, 5)).toEqual(['--input-ipc-server=p', '--wid=133692', '--input-vo-keyboard=no', '--osc=no', '--osd-bar=no']);
    expect(args).not.toContain('--force-window=yes');
  });

  it('loads the MediaMan config after the launch options, and no script', () => {
    const args = mpvArgs(contractPlay, 'p', { config: 'conf' });
    expect(args.slice(args.indexOf('--force-media-title=Alien (1979)') + 1, args.indexOf('--'))).toEqual(['--include=conf']);
    expect(args.some((arg) => arg.startsWith('--script'))).toBe(false);
  });
});

describe('windowIdOf', () => {
  it('reads a 64-bit or a 32-bit handle as a decimal number', () => {
    const wide = Buffer.alloc(8);
    wide.writeBigUInt64LE(0x1_0000_0002n);
    const narrow = Buffer.alloc(4);
    narrow.writeUInt32LE(0x0040_0a3c);

    expect(windowIdOf(wide)).toBe('4294967298');
    expect(windowIdOf(narrow)).toBe('4196924');
  });
});

describe('mpvAssetsIn', () => {
  it('points at the config shipped in desktop/mpv', () => {
    const assets = mpvAssetsIn(fileURLToPath(new URL('../../', import.meta.url)));
    expect(existsSync(assets.config)).toBe(true);
  });
});
