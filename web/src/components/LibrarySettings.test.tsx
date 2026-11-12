import { screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import type { LibraryCreateRequest, LibraryUpdateRequest } from '../api/mediaman.schemas';
import type { DesktopOpenFolderResult, MediamanDesktop } from '../lib/desktop';
import { mockLibrary } from '../mocks/handlers';
import { mockLibraries } from '../mocks/libraries';
import { server } from '../mocks/node';
import { createFakeDesktopPlayer } from '../test/fakeDesktopPlayer';
import { fakeFolders } from '../test/fakeFolders';
import { renderApp } from '../test/renderApp';

function libraryList() {
  return screen.findByRole('list', { name: 'Library list' });
}

async function card(name: string) {
  return within(await libraryList()).findByRole('listitem', { name });
}

describe('LibrarySettings', () => {
  it('opens from the Settings link and lists each library with its folders and scan state', async () => {
    const user = userEvent.setup();
    mockLibraries.setScan(mockLibrary.id, { state: 'running', phase: 'matching', startedAt: '2026-10-06T12:00:00Z' });
    renderApp();
    await user.click(await screen.findByRole('link', { name: 'Settings' }));

    expect(await screen.findByRole('heading', { name: 'Libraries' })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Settings' })).toHaveClass('active');
    const media = await card('Media');
    expect(within(media).getByText('External · Movies and shows · No scheduled full scans')).toBeInTheDocument();
    expect(within(within(media).getByRole('list', { name: 'Folders in Media' })).getByText('/media')).toBeInTheDocument();
    expect(within(media).getByText('Media: matching titles…')).toBeInTheDocument();
    expect(within(media).getByRole('button', { name: 'Scan Media' })).toBeDisabled();
  });

  it('adds a library with several folders and the default scan interval', async () => {
    const user = userEvent.setup();
    let sent: LibraryCreateRequest | undefined;
    server.use(
      http.post('*/libraries', async ({ request }) => {
        sent = (await request.clone().json()) as LibraryCreateRequest;
        return undefined; // On to the store's handler.
      }),
    );
    renderApp('/settings/libraries');
    await libraryList();

    await user.click(screen.getByRole('button', { name: 'Add library' }));
    expect(screen.getByRole('heading', { name: 'Add a library' })).toHaveFocus();
    await user.type(screen.getByRole('textbox', { name: 'Folder 1' }), '/mnt/films');
    await user.click(screen.getByRole('button', { name: 'Add another folder' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 2' }), '/mnt/more-films/');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Contains' }), 'Movies');
    expect(screen.getByRole('combobox', { name: 'Full scan' })).toHaveDisplayValue('Every 6 hours');
    await user.click(screen.getByRole('button', { name: 'Add library' }));

    const films = await card('films');
    expect(within(films).getByText('External · Movies · Full scan every 6 hours')).toBeInTheDocument();
    expect(within(films).getByText('/mnt/more-films')).toBeInTheDocument();
    expect(within(films).getByText('films: scan queued')).toBeInTheDocument();
    expect(sent).toEqual({ contentType: 'movies', rootPaths: ['/mnt/films', '/mnt/more-films/'], scanIntervalMinutes: 360 });
  });

  it('shows each folder error under its folder and keeps it there when an earlier folder is removed', async () => {
    const user = userEvent.setup();
    renderApp('/settings/libraries');
    await libraryList();

    await user.click(screen.getByRole('button', { name: 'Add library' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 1' }), 'relative/path');
    await user.click(screen.getByRole('button', { name: 'Add another folder' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 2' }), '/media/movies');
    await user.click(screen.getByRole('button', { name: 'Add library' }));

    const first = await screen.findByText(/Enter the full path to the folder/);
    const second = screen.getByText(/This folder overlaps the library 'Media'/);
    // Each message sits with its own input.
    expect(first.parentElement).toContainElement(screen.getByRole('textbox', { name: 'Folder 1' }));
    expect(second.parentElement).toContainElement(screen.getByRole('textbox', { name: 'Folder 2' }));
    // Errors shown on their folders don't also raise the form-level message.
    expect(screen.queryByText(/Fix the highlighted fields/)).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Remove folder 1' }));
    expect(screen.queryByText(/Enter the full path to the folder/)).not.toBeInTheDocument();
    const moved = screen.getByText(/This folder overlaps the library 'Media'/);
    expect(moved.parentElement).toContainElement(screen.getByRole('textbox', { name: 'Folder 1' }));

    // Editing the folder clears its error; the server checks it again on save.
    await user.clear(screen.getByRole('textbox', { name: 'Folder 1' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 1' }), '/srv/shows');
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Add library' }));
    expect(await card('shows')).toBeInTheDocument();
  });

  it('still answers Save when a validation problem names no field the form shows', async () => {
    const user = userEvent.setup();
    server.use(
      http.post('*/libraries', () =>
        HttpResponse.json(
          {
            title: 'Some library details need fixing.',
            status: 400,
            code: 'library.invalid',
            action: 'Fix the highlighted fields, then save.',
            errors: { owner: ['Only the Superadmin can add libraries here.'] },
          },
          { status: 400, headers: { 'Content-Type': 'application/problem+json' } },
        ),
      ),
    );
    renderApp('/settings/libraries');
    await libraryList();

    await user.click(screen.getByRole('button', { name: 'Add library' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 1' }), '/srv/films');
    await user.click(screen.getByRole('button', { name: 'Add library' }));
    expect(await screen.findByRole('alert')).toHaveTextContent(
      'Some library details need fixing. Fix the highlighted fields, then save.',
    );
  });

  it('checks for empty folders before asking the server', async () => {
    const user = userEvent.setup();
    renderApp('/settings/libraries');
    await libraryList();

    await user.click(screen.getByRole('button', { name: 'Add library' }));
    await user.click(screen.getByRole('button', { name: 'Add library' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Enter the folder that holds your media.');
    expect(screen.getByRole('heading', { name: 'Add a library' })).toBeInTheDocument();
  });

  it('edits a library, sending only what changed', async () => {
    const user = userEvent.setup();
    const sent: LibraryUpdateRequest[] = [];
    server.use(
      http.patch('*/libraries/:libraryId', async ({ request }) => {
        sent.push((await request.clone().json()) as LibraryUpdateRequest);
        return undefined; // On to the store's handler.
      }),
    );
    renderApp('/settings/libraries');
    await user.click(within(await card('Media')).getByRole('button', { name: 'Edit Media' }));

    expect(screen.getByRole('heading', { name: 'Edit Media' })).toHaveFocus();
    const name = screen.getByRole('textbox', { name: 'Name' });
    await user.clear(name);
    await user.type(name, 'Family media');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Full scan' }), 'Every day');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    const edited = await card('Family media');
    expect(within(edited).getByText('External · Movies and shows · Full scan every day')).toBeInTheDocument();
    expect(sent).toEqual([{ name: 'Family media', scanIntervalMinutes: 1440 }]);
  });

  it('adds a Managed library with one folder, and its card shows the download folder MediaMan picked', async () => {
    const user = userEvent.setup();
    let sent: LibraryCreateRequest | undefined;
    server.use(
      http.post('*/libraries', async ({ request }) => {
        sent = (await request.clone().json()) as LibraryCreateRequest;
        return undefined; // On to the store's handler.
      }),
    );
    renderApp('/settings/libraries');
    await libraryList();

    await user.click(screen.getByRole('button', { name: 'Add library' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 1' }), '/srv/a');
    await user.click(screen.getByRole('button', { name: 'Add another folder' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 2' }), '/srv/b');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Type' }), 'Managed');
    expect(screen.queryByRole('textbox', { name: 'Folder 2' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Add another folder' })).not.toBeInTheDocument();
    expect(screen.getByText(/may add, rename and move files in it/)).toBeInTheDocument();
    expect(screen.queryByRole('textbox', { name: 'Download folder' })).not.toBeInTheDocument();
    expect(screen.getByText(/a \.downloads folder MediaMan makes inside this folder/)).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Add library' }));

    const managed = await card('a');
    expect(within(managed).getByText('Managed · Movies and shows · Full scan every 6 hours')).toBeInTheDocument();
    expect(within(managed).getByText('/srv/a/.downloads')).toBeInTheDocument();
    expect(sent).toEqual({ kind: 'managed', contentType: 'mixed', rootPaths: ['/srv/a'], scanIntervalMinutes: 360 });

    await user.click(within(managed).getByRole('button', { name: 'Edit a' }));
    expect(screen.getByText('Torrents download and seed in /srv/a/.downloads.')).toBeInTheDocument();
    expect(screen.queryByRole('textbox', { name: 'Download folder' })).not.toBeInTheDocument();
  });

  it('creates a folder for a new Managed library when asked, with no path to type', async () => {
    const user = userEvent.setup();
    let sent: LibraryCreateRequest | undefined;
    server.use(
      http.post('*/libraries', async ({ request }) => {
        sent = (await request.clone().json()) as LibraryCreateRequest;
        return undefined; // On to the store's handler.
      }),
    );
    renderApp('/settings/libraries');
    await libraryList();

    await user.click(screen.getByRole('button', { name: 'Add library' }));
    expect(screen.queryByRole('checkbox', { name: /Create a folder for me/ })).not.toBeInTheDocument();
    await user.selectOptions(screen.getByRole('combobox', { name: 'Type' }), 'Managed');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Contains' }), 'Movies');
    await user.click(screen.getByRole('checkbox', { name: /Create a folder for me/ }));
    expect(screen.queryByRole('textbox', { name: 'Folder 1' })).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Add library' }));

    const managed = await card('Movies');
    expect(within(managed).getByText('/videos/MediaMan/Movies')).toBeInTheDocument();
    expect(sent).toEqual({ kind: 'managed', contentType: 'movies', scanIntervalMinutes: 360 });
  });

  it("browses the server's folders for one folder row, from the start places when the typed path can't be read", async () => {
    server.use(fakeFolders);
    const user = userEvent.setup();
    renderApp('/settings/libraries');
    await libraryList();
    await user.click(screen.getByRole('button', { name: 'Add library' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 1' }), '/mnt/films');
    await user.click(screen.getByRole('button', { name: 'Add another folder' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 2' }), '/nope');

    await user.click(screen.getByRole('button', { name: 'Browse for folder 2' }));
    const dialog = await screen.findByRole('dialog', { name: 'Choose a folder' });
    await user.click(await within(dialog).findByRole('button', { name: 'Home' }));
    expect(within(dialog).queryByRole('alert')).not.toBeInTheDocument();
    // A folder browsed into that can't be read still says so.
    await user.click(await within(dialog).findByRole('button', { name: 'Locked' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent("MediaMan can't read that folder.");
    await user.click(within(dialog).getByRole('button', { name: 'Back to the start places' }));
    await user.click(await within(dialog).findByRole('button', { name: 'Home' }));
    await user.click(await within(dialog).findByRole('button', { name: 'Videos' }));
    await user.click(await within(dialog).findByRole('button', { name: 'Up' }));
    await within(dialog).findByRole('button', { name: 'Videos' });
    await user.click(within(dialog).getByRole('button', { name: 'Use this folder' }));

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.getByRole('textbox', { name: 'Folder 1' })).toHaveValue('/mnt/films');
    expect(screen.getByRole('textbox', { name: 'Folder 2' })).toHaveValue('/home/owner');
  });

  it('still says an unreadable folder browsed into can\'t be read when it is the typed path', async () => {
    server.use(fakeFolders);
    const user = userEvent.setup();
    renderApp('/settings/libraries');
    await libraryList();
    await user.click(screen.getByRole('button', { name: 'Add library' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 1' }), '/home/owner/Locked');

    await user.click(screen.getByRole('button', { name: 'Browse for folder 1' }));
    const dialog = await screen.findByRole('dialog', { name: 'Choose a folder' });
    await user.click(await within(dialog).findByRole('button', { name: 'Home' }));
    expect(within(dialog).queryByRole('alert')).not.toBeInTheDocument();
    await user.click(await within(dialog).findByRole('button', { name: 'Locked' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent("MediaMan can't read that folder.");
  });

  describe('Open download folder', () => {
    afterEach(() => {
      delete window.mediamanDesktop;
    });

    function installDesktop(answer: DesktopOpenFolderResult) {
      const opened: string[] = [];
      const bridge: MediamanDesktop = {
        isDesktop: true,
        platform: 'linux',
        server: { baseUrl: () => Promise.resolve(null) },
        tokens: { get: () => Promise.resolve(null), set: () => Promise.resolve(), clear: () => Promise.resolve() },
        player: createFakeDesktopPlayer(),
        folders: {
          open: (path) => {
            opened.push(path);
            return Promise.resolve(answer);
          },
        },
      };
      window.mediamanDesktop = bridge;
      return opened;
    }

    async function addManaged(user: ReturnType<typeof userEvent.setup>) {
      renderApp('/settings/libraries');
      await libraryList();
      await user.click(screen.getByRole('button', { name: 'Add library' }));
      await user.type(screen.getByRole('textbox', { name: 'Folder 1' }), '/srv/a');
      await user.selectOptions(screen.getByRole('combobox', { name: 'Type' }), 'Managed');
      await user.click(screen.getByRole('button', { name: 'Add library' }));
      return card('a');
    }

    it("opens a Managed library's download folder through the desktop app", async () => {
      const user = userEvent.setup();
      const opened = installDesktop({ outcome: 'opened' });
      const managed = await addManaged(user);

      await user.click(within(managed).getByRole('button', { name: 'Open download folder' }));

      expect(opened).toEqual(['/srv/a/.downloads']);
      expect(within(managed).queryByRole('alert')).not.toBeInTheDocument();
      expect(within(await card('Media')).queryByRole('button', { name: 'Open download folder' })).not.toBeInTheDocument();
    });

    it("says what to do when the desktop app can't open it", async () => {
      const user = userEvent.setup();
      const message = "MediaMan can't open /srv/a/.downloads: it isn't a folder on this computer. If the server runs on another computer, open the folder there.";
      installDesktop({ outcome: 'refused', message });
      const managed = await addManaged(user);

      await user.click(within(managed).getByRole('button', { name: 'Open download folder' }));

      expect(await within(managed).findByRole('alert')).toHaveTextContent(message);
    });

    it('has no Open download folder button in a browser', async () => {
      const user = userEvent.setup();
      const managed = await addManaged(user);

      expect(within(managed).getByText('/srv/a/.downloads')).toBeInTheDocument();
      expect(within(managed).queryByRole('button', { name: 'Open download folder' })).not.toBeInTheDocument();
    });
  });

  it("says what to do when a library's folders can't change during its scan", async () => {
    const user = userEvent.setup();
    mockLibraries.setScan(mockLibrary.id, { state: 'running', phase: 'scanning', startedAt: '2026-10-06T12:00:00Z' });
    renderApp('/settings/libraries');
    await user.click(within(await card('Media')).getByRole('button', { name: 'Edit Media' }));

    await user.click(screen.getByRole('button', { name: 'Add another folder' }));
    await user.type(screen.getByRole('textbox', { name: 'Folder 2' }), '/srv/more');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'The library is being scanned. Wait for the scan to finish, then try again.',
    );
    expect(screen.getByRole('heading', { name: 'Edit Media' })).toBeInTheDocument();
  });

  it('deletes a library only after a confirmation that says the files stay on disk', async () => {
    const user = userEvent.setup();
    renderApp('/settings/libraries');
    const media = await card('Media');

    await user.click(within(media).getByRole('button', { name: 'Delete Media' }));
    expect(within(media).getByText(/Your files stay on disk; nothing in these folders is deleted or changed\./)).toBeInTheDocument();
    await user.click(within(media).getByRole('button', { name: 'Keep library' }));
    expect(within(media).getByRole('button', { name: 'Delete Media' })).toBeInTheDocument();

    await user.click(within(media).getByRole('button', { name: 'Delete Media' }));
    await user.click(within(media).getByRole('button', { name: 'Delete library' }));
    expect(await screen.findByText('No libraries yet. Add one to start building your collection.')).toBeInTheDocument();
  });

  it("explains a delete the account isn't allowed to make", async () => {
    const user = userEvent.setup();
    server.use(
      http.delete('*/libraries/:libraryId', () =>
        HttpResponse.json(
          {
            title: "You don't have access to this.",
            status: 403,
            code: 'auth.forbidden',
            detail: "Your account doesn't have the 'server.control' permission this needs.",
            action: 'Ask an admin to give your role this permission.',
          },
          { status: 403, headers: { 'Content-Type': 'application/problem+json' } },
        ),
      ),
    );
    renderApp('/settings/libraries');
    const media = await card('Media');

    await user.click(within(media).getByRole('button', { name: 'Delete Media' }));
    await user.click(within(media).getByRole('button', { name: 'Delete library' }));

    expect(await within(media).findByRole('alert')).toHaveTextContent(
      "You don't have access to this. Ask an admin to give your role this permission.",
    );
    expect(await card('Media')).toBeInTheDocument();
  });
});
