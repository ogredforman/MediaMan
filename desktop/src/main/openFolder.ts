// Opens a folder in the OS file manager for the UI (e.g. a library's download folder). Only an existing directory is
// ever handed to the OS, never a file, so nothing downloaded can run (SPEC §5).
import { stat } from 'node:fs/promises';
import path from 'node:path';

export type OpenFolderResult = { outcome: 'opened' } | { outcome: 'refused'; message: string };

/** `open` is `shell.openPath`: resolves to an error message, or '' once opened. */
export async function openExistingFolder(
  value: unknown,
  open: (folder: string) => Promise<string>,
  platform: NodeJS.Platform,
): Promise<OpenFolderResult> {
  if (typeof value !== 'string' || !path.isAbsolute(value)) {
    return { outcome: 'refused', message: 'MediaMan can only open a folder given by its full path.' };
  }
  const notAFolder: OpenFolderResult = {
    outcome: 'refused',
    message: `MediaMan can't open ${value}: it isn't a folder on this computer. If the server runs on another computer, open the folder there.`,
  };
  const info = await stat(value).catch(() => undefined);
  if (!info?.isDirectory()) return notAFolder;
  // Finder launches bundle directories (Foo.app) instead of showing them.
  if (platform === 'darwin' && path.extname(value) !== '') {
    return {
      outcome: 'refused',
      message: `MediaMan won't open ${value}: Finder may run a folder with an extension as an app. Go to ${path.dirname(value)} in Finder instead.`,
    };
  }
  const error = await open(value);
  if (error !== '') return { outcome: 'refused', message: `MediaMan couldn't open ${value} (${error}). Open it in your file manager instead.` };
  return { outcome: 'opened' };
}

/** The native folder dialog for "Browse…": starts at `startPath` only when it is an absolute path. */
export function folderDialogOptions(startPath: unknown): Electron.OpenDialogOptions {
  return {
    title: 'Choose a folder',
    buttonLabel: 'Use this folder',
    properties: ['openDirectory', 'createDirectory'],
    ...(typeof startPath === 'string' && path.isAbsolute(startPath) ? { defaultPath: startPath } : {}),
  };
}

/** The folder the dialog picked, or null when it was cancelled or gave no absolute path. */
export function pickedFolder(result: { canceled: boolean; filePaths: string[] }): string | null {
  const picked = result.filePaths[0];
  return result.canceled || picked === undefined || !path.isAbsolute(picked) ? null : picked;
}
