import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { folderDialogOptions, openExistingFolder, pickedFolder } from './openFolder.js';

describe('openExistingFolder', () => {
  let dir: string;
  let opened: string[];
  const open = (folder: string) => {
    opened.push(folder);
    return Promise.resolve('');
  };

  beforeEach(() => {
    dir = mkdtempSync(path.join(tmpdir(), 'mediaman-open-'));
    opened = [];
  });
  afterEach(() => {
    rmSync(dir, { recursive: true, force: true });
  });

  it('opens an existing folder', async () => {
    const folder = path.join(dir, '.downloads');
    mkdirSync(folder);

    await expect(openExistingFolder(folder, open, 'linux')).resolves.toEqual({ outcome: 'opened' });
    expect(opened).toEqual([folder]);
  });

  it('never hands a file, a missing path, a relative path or a non-path to the OS', async () => {
    const file = path.join(dir, 'movie.exe');
    writeFileSync(file, 'x');

    for (const value of [file, path.join(dir, 'missing'), '.downloads', 42, undefined]) {
      const result = await openExistingFolder(value, open, 'win32');
      expect(result.outcome).toBe('refused');
    }
    expect(opened).toEqual([]);
    const missing = await openExistingFolder(path.join(dir, 'missing'), open, 'linux');
    expect(missing).toMatchObject({ message: expect.stringContaining("isn't a folder on this computer") as unknown });
  });

  it('refuses a macOS bundle directory, which Finder would launch', async () => {
    const bundle = path.join(dir, 'Setup.app');
    mkdirSync(bundle);

    const result = await openExistingFolder(bundle, open, 'darwin');

    expect(result).toMatchObject({ outcome: 'refused', message: expect.stringContaining(`Go to ${dir} in Finder`) as unknown });
    expect(result).not.toMatchObject({ message: expect.stringContaining("isn't a folder") as unknown });
    expect(opened).toEqual([]);
  });

  it("says what to do when the OS can't open the folder", async () => {
    const result = await openExistingFolder(dir, () => Promise.resolve('No file manager'), 'linux');

    expect(result).toEqual({
      outcome: 'refused',
      message: `MediaMan couldn't open ${dir} (No file manager). Open it in your file manager instead.`,
    });
  });
});

describe('folderDialogOptions', () => {
  it('picks a folder, starting at an absolute start path only', () => {
    const start = path.join(tmpdir(), 'Movies');
    expect(folderDialogOptions(start)).toMatchObject({ properties: ['openDirectory', 'createDirectory'], defaultPath: start });
    expect(folderDialogOptions('Movies')).not.toHaveProperty('defaultPath');
    expect(folderDialogOptions(42)).not.toHaveProperty('defaultPath');
    expect(folderDialogOptions(undefined)).not.toHaveProperty('defaultPath');
  });
});

describe('pickedFolder', () => {
  const folder = path.join(tmpdir(), 'Movies');

  it('answers the picked absolute folder', () => {
    expect(pickedFolder({ canceled: false, filePaths: [folder] })).toBe(folder);
  });

  it('answers null when cancelled, empty or not absolute', () => {
    expect(pickedFolder({ canceled: true, filePaths: [folder] })).toBeNull();
    expect(pickedFolder({ canceled: false, filePaths: [] })).toBeNull();
    expect(pickedFolder({ canceled: false, filePaths: ['Movies'] })).toBeNull();
  });
});
