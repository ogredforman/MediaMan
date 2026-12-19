// Electron main process: one window showing the shared web UI (SPEC §10.1). In Local mode it starts the server first:
// the packaged app's own server, or `MEDIAMAN_SERVER_PATH` as a dev override. Where MPV is embedded it plays inside
// that window, under the player overlay (ADR 0011).
import path from 'node:path';
import { app, BrowserWindow, dialog, ipcMain, Menu, safeStorage, screen, shell } from 'electron';
import { registerBridge, type MpvChoice } from './bridge.js';
import { folderDialogOptions, openExistingFolder, pickedFolder } from './openFolder.js';
import { bundledTools } from './bundled.js';
import { DesktopSettings, executableOf, mpvPathFrom, mpvSettingFrom } from './desktopSettings.js';
import { secondLaunchAction, startLocalServer, stopOnQuit, type QuitStop } from './localServer.js';
import { checkMpvExecutable } from './mpvCheck.js';
import { mpvAssetsIn, MpvPlayer } from './mpvPlayer.js';
import { followedWindow, OverlayWindow } from './overlayWindow.js';
import { traceWindows } from './windowTrace.js';
import { PlayerHost } from './playerHost.js';
import {
  BUNDLED_SERVER_HINT,
  localServerBaseUrl,
  resolveServerCommand,
  resolveServerPort,
  ServerProcess,
  type IServerProcess,
} from './serverProcess.js';
import { safeStorageCipher, TokenStore } from './tokenStore.js';
import {
  applicationMenuTemplate,
  chromiumSwitches,
  devShortcut,
  embedsPlayer,
  isExternalWebLink,
  isSameOrigin,
  mainWindowOptions,
  overlayUrl,
  overlayWindowOptions,
  resolveUiUrl,
  serverUiUrl,
  windowIconPath,
} from './window.js';

// One MediaMan at a time: a second launch hands over to the running one (`second-instance` below) and exits, so two
// apps never share the profile and the server's port.
const primary = app.requestSingleInstanceLock();
if (!primary) app.exit(0);

// Chromium reads its switches at startup, before the app is ready.
if (primary) for (const name of chromiumSwitches(process.platform)) app.commandLine.appendSwitch(name);

// Only a packaged app has the server and MPV in its resources folder; unpackaged runs use the dev overrides or PATH.
const bundled = app.isPackaged ? bundledTools(process.resourcesPath, process.platform) : undefined;
const devServer = Boolean(process.env.MEDIAMAN_SERVER_PATH?.trim());
const serverPort = resolveServerPort(process.env);
const serverBaseUrl = localServerBaseUrl(serverPort);
// A packaged app shows the UI its own server serves (ADR 0009); MEDIAMAN_UI_URL still overrides it, and unpackaged
// runs use the Vite dev server.
const ownServerUi = bundled && !devServer ? serverUiUrl(serverBaseUrl) : undefined;
const uiUrl = resolveUiUrl(process.env, ownServerUi);
let server: IServerProcess | undefined;
let serverUrl: string | undefined;
let player: PlayerHost | undefined;
let mainWindow: BrowserWindow | undefined;
let overlay: OverlayWindow | undefined;
let overlayBrowserWindow: BrowserWindow | undefined;
// Dev-only geometry trace for PLAN 4.28; never in a packaged app.
const traceFile = !app.isPackaged && process.env.MEDIAMAN_TRACE_WINDOWS === '1' ? path.join(app.getPath('userData'), 'window-trace.log') : undefined;
/** The window opens once the server has started; a second launch before then waits for it. */
let started = false;
let quitting = false;
// app.relaunch() queues a new instance each call; repeated second launches during one quit want only one.
let relaunchQueued = false;
const preloadPath = path.join(import.meta.dirname, '..', 'preload', 'index.cjs');

/**
 * Parent for modal dialogs: the focused window, else the main window, so a dialog stays modal when focus is elsewhere.
 * A focused child window (the player overlay) hands over to its parent, so the dialog sits on the main window.
 */
function dialogParent(): BrowserWindow | undefined {
  const focused = BrowserWindow.getFocusedWindow();
  return focused?.getParentWindow() ?? focused ?? (mainWindow && !mainWindow.isDestroyed() ? mainWindow : undefined);
}

/** Keeps a window on the UI origin (other web links open in the system browser) and adds the dev shortcuts. */
function guardContents(contents: Electron.WebContents): void {
  contents.on('will-navigate', (event, target) => {
    if (isSameOrigin(target, uiUrl)) return;
    event.preventDefault();
    if (isExternalWebLink(target)) void shell.openExternal(target);
  });
  contents.setWindowOpenHandler(({ url }) => {
    if (isExternalWebLink(url)) void shell.openExternal(url);
    return { action: 'deny' };
  });

  // Without the default menu, DevTools and reload stay for unpackaged runs only. A runtime gate, not Debug-only code:
  // a packaged build never registers the handler.
  if (!app.isPackaged) {
    contents.on('before-input-event', (event, input) => {
      const action = devShortcut(input);
      if (action === undefined) return;
      event.preventDefault();
      if (action === 'devtools') contents.toggleDevTools();
      else contents.reload();
    });
  }
}

/** The player overlay over `main` (ADR 0011), on the web UI's `/player` page. */
function createOverlayWindow(main: BrowserWindow): BrowserWindow {
  const win = new BrowserWindow({ ...overlayWindowOptions(preloadPath, process.platform), parent: main });
  guardContents(win.webContents);
  overlayBrowserWindow = win;
  if (traceFile) traceWindows('overlay', win, main, screen, traceFile, () => win);
  const page = overlayUrl(uiUrl);
  win.loadURL(page.toString()).catch((err: unknown) => {
    console.error(`Could not load the player overlay at ${page.toString()}: ${err instanceof Error ? err.message : String(err)}.`);
  });
  return win;
}

function createMainWindow(): void {
  const win = new BrowserWindow(mainWindowOptions(preloadPath, process.platform, windowIconPath(app.getAppPath(), process.platform)));
  mainWindow = win;
  guardContents(win.webContents);
  if (traceFile) {
    traceWindows('main', win, win, screen, traceFile, () => overlayBrowserWindow);
    // MEDIAMAN_TRACE_DISPLAY=<n> opens the window on the n-th display (1-based), so the trace can run beside other work.
    const target = screen.getAllDisplays()[Number(process.env.MEDIAMAN_TRACE_DISPLAY ?? 0) - 1];
    if (target) win.setBounds({ x: target.workArea.x + 80, y: target.workArea.y + 80, width: 1280, height: 720 });
  }
  if (embedsPlayer(process.platform)) overlay = new OverlayWindow(followedWindow(win, screen), () => createOverlayWindow(win));
  win.on('closed', () => {
    mainWindow = undefined;
    overlay = undefined;
  });

  win.once('ready-to-show', () => {
    win.show();
  });
  win.loadURL(uiUrl.toString()).catch((err: unknown) => {
    const message = err instanceof Error ? err.message : String(err);
    const next =
      uiUrl === ownServerUi ? BUNDLED_SERVER_HINT : 'Start it with "npm run dev:mock -w web" or set MEDIAMAN_UI_URL.';
    console.error(`Could not load the web UI at ${uiUrl.toString()}: ${message}. ${next}`);
    win.show();
  });
}

/**
 * "Open MPV settings" (SPEC §7.4 step 6): the native picker for the MPV executable, saved for the next Play once
 * `checkMpvExecutable` says it is MPV. The picked file is never run here.
 */
async function chooseMpv(settings: DesktopSettings): Promise<MpvChoice> {
  const options: Electron.OpenDialogOptions = {
    title: 'Choose the MPV player',
    buttonLabel: 'Use this MPV',
    properties: ['openFile'],
    ...(process.platform === 'win32' ? { filters: [{ name: 'Programs', extensions: ['exe'] }] } : {}),
  };
  const parent = dialogParent();
  const result = parent ? await dialog.showOpenDialog(parent, options) : await dialog.showOpenDialog(options);
  const picked = result.filePaths[0];
  if (result.canceled || picked === undefined) return { outcome: 'cancelled' };
  const mpvPath = executableOf(picked, process.platform);
  const check = await checkMpvExecutable(mpvPath);
  if (!check.ok) return { outcome: 'refused', message: check.message };
  await settings.setMpvPath(mpvPath);
  return { outcome: 'picked', path: mpvPath };
}

void app.whenReady().then(async () => {
  if (!primary) return;
  const menu = applicationMenuTemplate(process.platform, app.name);
  Menu.setApplicationMenu(menu === null ? null : Menu.buildFromTemplate(menu));
  const tokens = new TokenStore(path.join(app.getPath('userData'), 'servers.json'), safeStorageCipher(safeStorage));
  const settings = new DesktopSettings(path.join(app.getPath('userData'), 'settings.json'));
  player = new PlayerHost(
    (mpvPath) => new MpvPlayer({ mpvPath, assets: bundled?.mpvAssets ?? mpvAssetsIn(app.getAppPath()) }),
    async () => mpvPathFrom(await settings.get(), process.env, bundled?.mpvPath),
    {
      // Only with an overlay to draw the controls; never taken from the UI.
      embedIn: () => (overlay && mainWindow && !mainWindow.isDestroyed() ? mainWindow.getNativeWindowHandle() : undefined),
    },
  );
  player.onState((state) => {
    overlay?.setState(state);
  });
  player.onActive((active) => {
    if (active) overlay?.show();
    else overlay?.hide();
  });
  registerBridge(ipcMain, {
    uiOrigin: uiUrl.origin,
    serverUrl: () => serverUrl,
    tokens,
    player,
    overlay: {
      contents: () => overlay?.contents(),
      toggleFullscreen: () => overlay?.toggleFullscreen(),
      minimize: () => overlay?.minimize(),
      toggleMaximize: () => overlay?.toggleMaximize(),
      close: () => overlay?.close(),
      resend: () => overlay?.resend(),
    },
    chooseMpv: () => chooseMpv(settings),
    mpvSetting: async () => mpvSettingFrom(await settings.get(), process.env, bundled?.mpvPath),
    useDefaultMpv: async () => {
      await settings.clearMpvPath();
      return mpvSettingFrom(await settings.get(), process.env, bundled?.mpvPath);
    },
    openFolder: (value) => openExistingFolder(value, (folder) => shell.openPath(folder), process.platform),
    chooseFolder: async (startPath) => {
      const parent = dialogParent();
      const options = folderDialogOptions(startPath);
      return pickedFolder(parent ? await dialog.showOpenDialog(parent, options) : await dialog.showOpenDialog(options));
    },
  });

  try {
    const local = await startLocalServer(
      resolveServerCommand(process.env, process.cwd(), bundled?.serverPath),
      (command) =>
        (server = new ServerProcess({
          command,
          port: serverPort,
          // A UI on the server's own origin needs no CORS.
          ...(uiUrl.origin === serverBaseUrl ? {} : { allowedOrigin: uiUrl.origin }),
          ...(devServer ? {} : { startFailureHint: BUNDLED_SERVER_HINT }),
        })),
    );
    serverUrl = local?.baseUrl;
  } catch (err) {
    const message = err instanceof Error ? err.message : String(err);
    dialog.showErrorBox("Can't start the MediaMan server", message);
    app.quit();
    return;
  }

  started = true;
  createMainWindow();
  app.on('activate', () => {
    if (BrowserWindow.getAllWindows().length === 0) createMainWindow();
  });
});

// app.exit(0) above doesn't stop this module, so a second launch must not register these.
if (primary) {
  app.on('second-instance', () => {
    const action = secondLaunchAction(quitting, mainWindow !== undefined && !mainWindow.isDestroyed());
    if (action === 'relaunch') {
      if (!relaunchQueued) {
        app.relaunch();
        relaunchQueued = true;
      }
    } else if (action === 'open') {
      // Not while the server is still starting: the window opens after it.
      if (started) createMainWindow();
    } else if (mainWindow) {
      if (mainWindow.isMinimized()) mainWindow.restore();
      mainWindow.show();
      mainWindow.focus();
    }
  });

  app.on('window-all-closed', () => {
    if (process.platform !== 'darwin') app.quit();
  });

  // Stop MPV and the server this app started before exiting; quitting again once they have stopped goes through.
  const stopParts = stopOnQuit(
    () => {
      const stops: QuitStop[] = [];
      const host = player;
      if (host) stops.push({ name: 'MPV', stop: () => host.stop() });
      const running = server;
      if (running) stops.push({ name: 'the MediaMan server', stop: () => running.stop() });
      return stops;
    },
    () => {
      app.quit();
    },
  );
  app.on('before-quit', (event) => {
    quitting = true;
    stopParts(event);
  });
}
