import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { delay, http, HttpResponse } from 'msw';
import { beforeEach, describe, expect, it } from 'vitest';
import { getGetAccountQueryKey } from '../api/mediaman';
import type { CreateDownloadRequest } from '../api/mediaman.schemas';
import { mockDownloadList, mockDownloads } from '../mocks/downloads';
import { createEventStream } from '../mocks/handlers';
import { mockLibraries, mockLibrary } from '../mocks/libraries';
import { server } from '../mocks/node';
import { mockSettings } from '../mocks/settings';
import { renderApp } from '../test/renderApp';

const list = (name: string) => screen.findByRole('list', { name });
const row = async (section: string, name: string) => within(await list(section)).findByRole('listitem', { name });

/** Records every `POST /downloads` body, then lets the mock store answer. */
function recordCreates() {
  const sent: CreateDownloadRequest[] = [];
  server.use(
    http.post('*/downloads', async ({ request }) => {
      sent.push((await request.clone().json()) as CreateDownloadRequest);
      return undefined;
    }),
  );
  return sent;
}

/** Records every `DELETE /downloads/{id}` URL, then lets the mock store answer. */
function recordRemoves() {
  const sent: URL[] = [];
  server.use(
    http.delete('*/downloads/:downloadId', ({ request }) => {
      sent.push(new URL(request.url));
      return undefined;
    }),
  );
  return sent;
}

describe('DownloadsPage', () => {
  beforeEach(() => {
    mockLibraries.add({
      ...mockLibrary,
      id: '01920000-0000-7000-8000-0000000000aa',
      name: 'Managed',
      kind: 'managed',
      rootPaths: ['/srv/library'],
      downloadPath: '/srv/torrents',
    });
  });

  it('opens from the nav and groups downloads into active, seeding and completed', async () => {
    const user = userEvent.setup();
    renderApp();
    await user.click(await screen.findByRole('link', { name: 'Downloads' }));

    expect(await screen.findByRole('heading', { level: 1, name: 'Downloads' })).toBeInTheDocument();
    const dune = await row('Active', 'Dune.2021.2160p.WEB-DL');
    expect(dune).toHaveTextContent('Downloading · 42%');
    expect(dune).toHaveTextContent('of 21.5 GB');
    expect(dune).toHaveTextContent('12 peers');
    expect(within(dune).getByRole('progressbar')).toHaveAttribute('aria-valuenow', '42');
    expect(await row('Seeding', 'The.Office.S01.1080p.BluRay')).toHaveTextContent('ratio 0.60');
    expect(await row('Completed', 'Arrival.2016.1080p.WEB-DL')).toHaveTextContent('Completed · 100%');
  });

  it('adds a download by magnet link', async () => {
    const user = userEvent.setup();
    const sent = recordCreates();
    renderApp('/downloads');
    const magnet = `magnet:?xt=urn:btih:${'ab'.repeat(20)}`;

    await user.type(await screen.findByRole('textbox', { name: 'Magnet link' }), magnet);
    await user.click(screen.getByRole('button', { name: 'Add' }));

    expect(await row('Active', 'Magnet link')).toHaveTextContent('Getting torrent details');
    expect(sent).toEqual([{ magnet }]);
    expect(screen.getByRole('textbox', { name: 'Magnet link' })).toHaveValue('');
  });

  it('adds a download from a .torrent file, sent as base64', async () => {
    const user = userEvent.setup();
    const sent = recordCreates();
    renderApp('/downloads');

    const file = new File(['d4:infod4:name3:abcee'], 'show.torrent', { type: 'application/x-bittorrent' });
    await user.upload(await screen.findByLabelText('Choose a .torrent file'), file);

    expect(await row('Active', 'Uploaded torrent')).toHaveTextContent('Queued');
    expect(sent).toEqual([{ torrentFile: btoa('d4:infod4:name3:abcee') }]);
  });

  it('says when a .torrent file cannot be read and what to do', async () => {
    const user = userEvent.setup();
    const sent = recordCreates();
    renderApp('/downloads');

    const file = new File(['x'], 'gone.torrent', { type: 'application/x-bittorrent' });
    file.arrayBuffer = () => Promise.reject(new Error('file moved'));
    await user.upload(await screen.findByLabelText('Choose a .torrent file'), file);

    expect(await screen.findByRole('alert')).toHaveTextContent("Couldn't read that .torrent file. Choose it again");
    expect(sent).toEqual([]);
  });

  it('says why a download could not start and what to do', async () => {
    const user = userEvent.setup();
    mockDownloads.setVpn({ state: 'blocked', reason: 'interface', mode: 'interface' });
    renderApp('/downloads');

    await user.type(await screen.findByRole('textbox', { name: 'Magnet link' }), `magnet:?xt=urn:btih:${'cd'.repeat(20)}`);
    await user.click(screen.getByRole('button', { name: 'Add' }));

    const form = screen.getByRole('form', { name: 'Add a download' });
    const alert = await within(form).findByRole('alert');
    expect(alert).toHaveTextContent("Torrents can't start yet.");
    expect(alert).toHaveTextContent('Check the VPN in Settings → Torrents and VPN, then try again.');
  });

  it('confirms a remove, keeping the files unless asked to delete them', async () => {
    const user = userEvent.setup();
    const sent = recordRemoves();
    renderApp('/downloads');

    await user.click(within(await row('Seeding', 'The.Office.S01.1080p.BluRay')).getByRole('button', { name: 'Remove' }));
    const dialog = screen.getByRole('dialog', { name: 'Remove The.Office.S01.1080p.BluRay?' });
    expect(dialog).toHaveTextContent('It stops seeding. Its downloaded files stay in the download folder.');
    await user.click(within(dialog).getByRole('button', { name: 'Remove' }));

    expect(await screen.findByText('Nothing seeding.')).toBeInTheDocument();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(sent.map((url) => url.searchParams.get('deleteData'))).toEqual(['false']);
  });

  it('names the data lost when deleting files too', async () => {
    const user = userEvent.setup();
    const sent = recordRemoves();
    renderApp('/downloads');

    await user.click(within(await row('Active', 'Dune.2021.2160p.WEB-DL')).getByRole('button', { name: 'Remove' }));
    const dialog = screen.getByRole('dialog', { name: 'Remove Dune.2021.2160p.WEB-DL?' });
    await user.click(within(dialog).getByRole('checkbox', { name: 'Also delete the downloaded files' }));
    expect(dialog).toHaveTextContent(
      "It stops downloading, and its 9.0 GB of downloaded files are deleted from the download folder. This can't be undone.",
    );
    await user.click(within(dialog).getByRole('button', { name: 'Remove and delete files' }));

    expect(await screen.findByText('Nothing downloading.')).toBeInTheDocument();
    expect(sent.map((url) => url.searchParams.get('deleteData'))).toEqual(['true']);
  });

  it('follows download events live', async () => {
    const stream = createEventStream();
    server.use(stream.handler);
    renderApp('/downloads');
    await row('Active', 'Dune.2021.2160p.WEB-DL');
    await expect.poll(() => stream.connections).toBe(1);

    const [dune] = mockDownloadList;
    if (dune === undefined) throw new Error('mockDownloadList is empty');
    stream.send('download.updated', { ...dune, state: 'seeding', progress: 1, downloadedBytes: dune.totalBytes });
    expect(await row('Seeding', 'Dune.2021.2160p.WEB-DL')).toBeInTheDocument();
    expect(await screen.findByText('Nothing downloading.')).toBeInTheDocument();

    stream.send('download.removed', { id: dune.id });
    await expect.poll(() => screen.queryByRole('listitem', { name: 'Dune.2021.2160p.WEB-DL' })).toBeNull();
  });

  it('hides Remove without downloads.manage', async () => {
    mockSettings.setPermissions(['downloads.create']);
    renderApp('/downloads');
    await row('Active', 'Dune.2021.2160p.WEB-DL');
    expect(screen.queryByRole('button', { name: 'Remove' })).not.toBeInTheDocument();
  });

  it('hides the add form without downloads.create', async () => {
    mockSettings.setPermissions([]);
    const { queryClient } = renderApp('/downloads');
    await waitFor(() => { expect(queryClient.getQueryData(getGetAccountQueryKey())).toBeDefined(); });
    await row('Active', 'Dune.2021.2160p.WEB-DL');
    expect(screen.queryByRole('form', { name: 'Add a download' })).not.toBeInTheDocument();
  });

  it('hides the Downloads link without downloads.create', async () => {
    mockSettings.setPermissions([]);
    const { queryClient } = renderApp();
    await waitFor(() => { expect(queryClient.getQueryData(getGetAccountQueryKey())).toBeDefined(); });
    expect(screen.getByRole('link', { name: 'Movies' })).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Downloads' })).not.toBeInTheDocument();
  });

  it('waits for the libraries before offering the add form or the setup panel', async () => {
    server.use(http.get('*/libraries', () => delay('infinite')));
    renderApp('/downloads');

    expect(await screen.findByText('Checking your libraries…')).toBeInTheDocument();
    expect(screen.queryByRole('form', { name: 'Add a download' })).not.toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Set up where downloads go' })).not.toBeInTheDocument();
  });

  it('offers the import whenever downloads await a library, not only after setting one up', async () => {
    renderApp('/downloads');
    const offer = await screen.findByRole('region', { name: 'Import earlier downloads' });
    expect(offer).toHaveTextContent('into Managed?');
    expect(screen.getByRole('form', { name: 'Add a download' })).toBeInTheDocument();
  });

  it('offers no import when no download awaits a library', async () => {
    server.use(http.get('*/downloads', () => HttpResponse.json({ items: mockDownloadList.map((d) => ({ ...d, awaitingLibrary: false })) })));
    renderApp('/downloads');
    await row('Active', 'Dune.2021.2160p.WEB-DL');
    expect(screen.queryByRole('region', { name: 'Import earlier downloads' })).not.toBeInTheDocument();
  });

  it('offers no import without library.manage', async () => {
    mockSettings.setPermissions(['downloads.create']);
    const { queryClient } = renderApp('/downloads');
    await waitFor(() => { expect(queryClient.getQueryData(getGetAccountQueryKey())).toBeDefined(); });
    await row('Active', 'Dune.2021.2160p.WEB-DL');
    expect(screen.queryByRole('region', { name: 'Import earlier downloads' })).not.toBeInTheDocument();
  });

  it('says why the libraries could not load and what to do', async () => {
    server.use(http.get('*/libraries', () => new HttpResponse(null, { status: 500 })));
    renderApp('/downloads');

    expect(await screen.findByRole('alert')).toHaveTextContent('Try again. If it keeps happening, check the server logs.');
    expect(screen.queryByRole('form', { name: 'Add a download' })).not.toBeInTheDocument();
  });

  it('keeps the add form when a later libraries refetch fails', async () => {
    const { queryClient } = renderApp('/downloads');
    expect(await screen.findByRole('form', { name: 'Add a download' })).toBeInTheDocument();

    let failed = false;
    server.use(
      http.get('*/libraries', () => {
        failed = true;
        return new HttpResponse(null, { status: 500 });
      }),
    );
    await act(async () => {
      await queryClient.refetchQueries();
      await new Promise((resolve) => setTimeout(resolve, 0)); // TanStack Query notifies observers on a timer tick
    });

    expect(failed).toBe(true);
    expect(screen.getByRole('form', { name: 'Add a download' })).toBeInTheDocument();
    expect(screen.queryByText('Try again. If it keeps happening, check the server logs.')).not.toBeInTheDocument();
  });
});

describe('DownloadsPage without a Managed library', () => {
  const setup = () => screen.findByRole('region', { name: 'Set up where downloads go' });

  it('sets one up in place of the add form, then offers the add form', async () => {
    const user = userEvent.setup();
    renderApp('/downloads');

    const panel = await setup();
    expect(within(panel).getByText(/Downloads need a Managed library/)).toBeInTheDocument();
    expect(screen.queryByRole('form', { name: 'Add a download' })).not.toBeInTheDocument();
    expect(within(panel).queryByRole('combobox', { name: 'Type' })).not.toBeInTheDocument();
    expect(within(panel).queryByRole('button', { name: 'Cancel' })).not.toBeInTheDocument();

    await user.type(within(panel).getByRole('textbox', { name: 'Folder 1' }), '/srv/library');
    await user.type(within(panel).getByRole('textbox', { name: 'Download folder' }), '/srv/torrents');
    await user.click(within(panel).getByRole('button', { name: 'Add library' }));

    expect(await screen.findByRole('form', { name: 'Add a download' })).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Set up where downloads go' })).not.toBeInTheDocument();
  });

  const createManaged = async (user: ReturnType<typeof userEvent.setup>) => {
    const panel = await setup();
    await user.type(within(panel).getByRole('textbox', { name: 'Folder 1' }), '/srv/library');
    await user.type(within(panel).getByRole('textbox', { name: 'Download folder' }), '/srv/torrents');
    await user.click(within(panel).getByRole('button', { name: 'Add library' }));
    return screen.findByRole('region', { name: 'Import earlier downloads' });
  };

  it('offers to import only the downloads awaiting a library, once', async () => {
    const user = userEvent.setup();
    renderApp('/downloads');
    const awaiting = mockDownloadList.filter((d) => d.awaitingLibrary).length;
    expect(awaiting).toBeLessThan(mockDownloadList.length);

    const offer = await createManaged(user);
    expect(offer).toHaveTextContent(`${String(awaiting)} downloads sit in the data folder`);
    await user.click(within(offer).getByRole('button', { name: 'Import' }));

    expect(await screen.findByText(new RegExp(`^${String(awaiting)} downloads go into`))).toHaveAttribute('role', 'status');
    expect(screen.queryByRole('region', { name: 'Import earlier downloads' })).not.toBeInTheDocument();
  });

  it('leaves the downloads where they are on Not now', async () => {
    const user = userEvent.setup();
    renderApp('/downloads');

    const offer = await createManaged(user);
    await user.click(within(offer).getByRole('button', { name: 'Not now' }));
    expect(screen.queryByRole('region', { name: 'Import earlier downloads' })).not.toBeInTheDocument();
  });

  it('says why the import failed and what to do', async () => {
    const user = userEvent.setup();
    server.use(
      http.post('*/libraries/:libraryId/adopt-downloads', () =>
        HttpResponse.json(
          {
            title: 'Not a Managed library.',
            status: 409,
            code: 'library.not_managed',
            action: 'Pick a Managed library, or add one in Settings → Libraries.',
          },
          { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
        ),
      ),
    );
    renderApp('/downloads');

    const offer = await createManaged(user);
    await user.click(within(offer).getByRole('button', { name: 'Import' }));
    expect(await within(offer).findByText(/Pick a Managed library/)).toBeInTheDocument();
  });

  it('offers nothing when there are no downloads yet', async () => {
    const user = userEvent.setup();
    server.use(http.get('*/downloads', () => HttpResponse.json({ items: [] })));
    renderApp('/downloads');

    const panel = await setup();
    await user.type(within(panel).getByRole('textbox', { name: 'Folder 1' }), '/srv/library');
    await user.type(within(panel).getByRole('textbox', { name: 'Download folder' }), '/srv/torrents');
    await user.click(within(panel).getByRole('button', { name: 'Add library' }));

    expect(await screen.findByRole('form', { name: 'Add a download' })).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Import earlier downloads' })).not.toBeInTheDocument();
  });

  it("shows the server's answer on the field it concerns", async () => {
    const user = userEvent.setup();
    server.use(
      http.post('*/libraries', () =>
        HttpResponse.json(
          {
            title: 'Some library details need fixing.',
            status: 400,
            code: 'library.invalid',
            action: 'Fix the highlighted fields, then save.',
            errors: { downloadPath: ["The download folder can't be inside a library's folder."] },
          },
          { status: 400, headers: { 'Content-Type': 'application/problem+json' } },
        ),
      ),
    );
    renderApp('/downloads');

    const panel = await setup();
    await user.type(within(panel).getByRole('textbox', { name: 'Folder 1' }), '/srv/library');
    await user.type(within(panel).getByRole('textbox', { name: 'Download folder' }), '/srv/library/dl');
    await user.click(within(panel).getByRole('button', { name: 'Add library' }));

    expect(await within(panel).findByText("The download folder can't be inside a library's folder.")).toBeInTheDocument();
    expect(screen.queryByRole('form', { name: 'Add a download' })).not.toBeInTheDocument();
  });

  it('asks for an admin without library.manage', async () => {
    mockSettings.setPermissions(['downloads.create']);
    renderApp('/downloads');

    const panel = await setup();
    expect(within(panel).getByRole('status')).toHaveTextContent('Ask an admin to add a Managed library');
    expect(within(panel).queryByRole('textbox')).not.toBeInTheDocument();
  });
});
