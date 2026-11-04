import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http } from 'msw';
import { describe, expect, it } from 'vitest';
import { getGetAccountQueryKey } from '../api/mediaman';
import type { CreateDownloadRequest } from '../api/mediaman.schemas';
import { mockDownloadList, mockDownloads } from '../mocks/downloads';
import { createEventStream } from '../mocks/handlers';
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
});
