// Preload: the narrow bridge between the web UI and the main process. CommonJS because sandboxed preloads must be.
// Add desktop-only features here deliberately; never expose ipcRenderer or Node APIs wholesale.
import { contextBridge, ipcRenderer } from 'electron';

// Keep in sync with bridgeChannels in src/main/bridge.ts; a sandboxed preload can't import local modules.
const channels = {
  serverUrl: 'mediaman:server-url',
  tokensGet: 'mediaman:tokens-get',
  tokensSet: 'mediaman:tokens-set',
  tokensClear: 'mediaman:tokens-clear',
  playerPlay: 'mediaman:player-play',
  playerStop: 'mediaman:player-stop',
  playerUpNext: 'mediaman:player-up-next',
  playerNotice: 'mediaman:player-notice',
  playerChooseMpv: 'mediaman:player-choose-mpv',
  playerMpvSetting: 'mediaman:player-mpv-setting',
  playerUseDefaultMpv: 'mediaman:player-use-default-mpv',
  playerCommand: 'mediaman:player-command',
  playerOverlay: 'mediaman:player-overlay',
  playerEvent: 'mediaman:player-event',
  playerState: 'mediaman:player-state',
  foldersOpen: 'mediaman:folders-open',
  foldersChoose: 'mediaman:folders-choose',
} as const;

contextBridge.exposeInMainWorld('mediamanDesktop', {
  isDesktop: true,
  platform: process.platform,
  server: {
    /** The server's base URL, or null when the UI reaches the API on its own origin. */
    baseUrl: (): Promise<string | null> => ipcRenderer.invoke(channels.serverUrl) as Promise<string | null>,
  },
  /** The current server's sign-in tokens, kept encrypted by the main process. */
  tokens: {
    get: (): Promise<unknown> => ipcRenderer.invoke(channels.tokensGet),
    set: (tokens: unknown): Promise<void> => ipcRenderer.invoke(channels.tokensSet, tokens) as Promise<void>,
    clear: (): Promise<void> => ipcRenderer.invoke(channels.tokensClear) as Promise<void>,
  },
  /** Opens an existing folder in the OS file manager: `{ outcome: 'opened' }` or `'refused'` with a message. */
  folders: {
    open: (path: string): Promise<unknown> => ipcRenderer.invoke(channels.foldersOpen, path),
    /** The native folder dialog, at `startPath` if given: the picked absolute folder, or null when cancelled. */
    choose: (startPath?: string): Promise<string | null> => ipcRenderer.invoke(channels.foldersChoose, startPath) as Promise<string | null>,
  },
  /** MPV, one launch at a time. Events carry the `launchId` passed to `play`. */
  player: {
    play: (launchId: string, options: unknown): Promise<unknown> => ipcRenderer.invoke(channels.playerPlay, launchId, options),
    stop: (): Promise<void> => ipcRenderer.invoke(channels.playerStop) as Promise<void>,
    /** Offers the "Up next" countdown in the player overlay, if `launchId` is still what plays. */
    upNext: (launchId: string, offer: unknown): Promise<void> => ipcRenderer.invoke(channels.playerUpNext, launchId, offer) as Promise<void>,
    /** Shows a message over the playback (e.g. a lost server), if `launchId` is still what plays. */
    notice: (launchId: string, text: string): Promise<void> => ipcRenderer.invoke(channels.playerNotice, launchId, text) as Promise<void>,
    /** The native picker for the MPV executable: `{ outcome: 'picked', path }`, `'cancelled'`, or `'refused'` with a message when the file isn't MPV. */
    chooseMpv: (): Promise<unknown> => ipcRenderer.invoke(channels.playerChooseMpv),
    /** The MPV the next Play uses and where it comes from (`picked`, `environment` or `default`). */
    mpvSetting: (): Promise<unknown> => ipcRenderer.invoke(channels.playerMpvSetting),
    /** Forgets the picked MPV; resolves to the setting now in use. */
    useDefaultMpv: (): Promise<unknown> => ipcRenderer.invoke(channels.playerUseDefaultMpv),
    onEvent: (callback: (event: unknown) => void): (() => void) => {
      const listener = (_: unknown, event: unknown) => {
        callback(event);
      };
      ipcRenderer.on(channels.playerEvent, listener);
      return () => {
        ipcRenderer.removeListener(channels.playerEvent, listener);
      };
    },
    /** Overlay window only (refused from any other): acts on the file that plays, e.g. `{ type: 'togglePause' }`. */
    command: (command: unknown): Promise<void> => ipcRenderer.invoke(channels.playerCommand, command) as Promise<void>,
    /** Overlay window only (refused from any other): `ready`, `back`, `toggleFullscreen`, or `upNext` with a choice. */
    overlay: (action: unknown): Promise<void> => ipcRenderer.invoke(channels.playerOverlay, action) as Promise<void>,
    /** Overlay window only (no other receives it): the whole overlay state on every change. */
    onState: (callback: (state: unknown) => void): (() => void) => {
      const listener = (_: unknown, state: unknown) => {
        callback(state);
      };
      ipcRenderer.on(channels.playerState, listener);
      return () => {
        ipcRenderer.removeListener(channels.playerState, listener);
      };
    },
  },
});
