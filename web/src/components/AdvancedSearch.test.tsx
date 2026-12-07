import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import type { CreateDownloadRequest, RawReleaseSearchRequest } from '../api/mediaman.schemas';
import { mockIndexer } from '../mocks/indexers';
import { server } from '../mocks/node';
import { mockMovieReleases, mockShowReleases } from '../mocks/releases';
import { mockSettings } from '../mocks/settings';
import { renderApp } from '../test/renderApp';

function record<T>(path: string) {
  const bodies: T[] = [];
  server.events.on('request:start', ({ request }) => {
    if (request.method === 'POST' && new URL(request.url).pathname.endsWith(path)) {
      void request
        .clone()
        .json()
        .then((b) => bodies.push(b as T));
    }
  });
  return bodies;
}

async function openPage() {
  const user = userEvent.setup();
  renderApp('/advanced-search');
  await screen.findByRole('heading', { level: 1, name: 'Advanced search' });
  return user;
}

describe('Advanced search', () => {
  afterEach(() => {
    server.events.removeAllListeners();
  });

  it('sends the text, kind and chosen indexers, and lists the results with failed sources', async () => {
    const searches = record<RawReleaseSearchRequest>('/releases/search');
    const user = await openPage();
    await user.type(screen.getByRole('textbox', { name: /Search text/ }), 'The Office');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Kind' }), 'show');
    await user.click(await screen.findByRole('checkbox', { name: mockIndexer.name }));
    await user.click(screen.getByRole('button', { name: 'Search' }));

    const list = await screen.findByRole('list', { name: 'Releases' });
    const [pack] = mockShowReleases(1);
    if (pack === undefined) throw new Error('fixture needs a season 1 release');
    expect(within(list).getByText(pack.title)).toBeInTheDocument();
    expect(screen.getByText('1 source failed')).toBeInTheDocument();
    expect(searches).toEqual([{ query: 'The Office', kind: 'show', indexerIds: [mockIndexer.id] }]);
  });

  it('searches every indexer, with no checkboxes, for a user who can’t manage indexers', async () => {
    mockSettings.setPermissions(['library.view', 'downloads.create']);
    const searches = record<RawReleaseSearchRequest>('/releases/search');
    const user = await openPage();
    expect(await screen.findByText('Searches every enabled indexer.')).toBeInTheDocument();
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
    await user.type(screen.getByRole('textbox', { name: /Search text/ }), 'Arrival');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await screen.findByRole('list', { name: 'Releases' });
    expect(searches).toEqual([{ query: 'Arrival' }]);
  });

  it('asks the indexers again when Search is pressed with an unchanged request', async () => {
    const searches = record<RawReleaseSearchRequest>('/releases/search');
    const user = await openPage();
    await user.type(screen.getByRole('textbox', { name: /Search text/ }), 'Arrival');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await screen.findByRole('list', { name: 'Releases' });
    await waitFor(() => {
      expect(screen.getByRole('button', { name: 'Search' })).toBeEnabled();
    });
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await waitFor(() => {
      expect(searches).toEqual([{ query: 'Arrival' }, { query: 'Arrival' }]);
    });
  });

  it('drops a picked indexer that is no longer enabled', async () => {
    const searches = record<RawReleaseSearchRequest>('/releases/search');
    const user = userEvent.setup();
    const { queryClient } = renderApp('/advanced-search');
    await user.click(await screen.findByRole('checkbox', { name: mockIndexer.name }));
    server.use(http.get('*/indexers', () => HttpResponse.json({ items: [{ ...mockIndexer, enabled: false }] })));
    await queryClient.invalidateQueries();
    await waitFor(() => {
      expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
    });
    await user.type(screen.getByRole('textbox', { name: /Search text/ }), 'Arrival');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await screen.findByRole('list', { name: 'Releases' });
    expect(searches).toEqual([{ query: 'Arrival' }]);
  });

  it('re-ranks by chips without searching again, and Get starts the download', async () => {
    const searches = record<RawReleaseSearchRequest>('/releases/search');
    const downloads = record<CreateDownloadRequest>('/downloads');
    const user = await openPage();
    await user.type(screen.getByRole('textbox', { name: /Search text/ }), 'Arrival');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await screen.findByRole('list', { name: 'Releases' });

    const uhd = mockMovieReleases.find((r) => r.quality.resolution === '2160p');
    if (uhd === undefined) throw new Error('fixture needs a 2160p release');
    await user.click(within(screen.getByRole('group', { name: 'Resolution' })).getByRole('button', { name: '2160p' }));
    const first = within(screen.getByRole('list', { name: 'Releases' })).getAllByRole('button', { name: /^Get / })[0];
    if (first === undefined) throw new Error('expected a Get button');
    expect(first).toHaveAccessibleName(`Get ${uhd.title}`);
    expect(searches).toHaveLength(1);

    await user.click(first);
    expect(await screen.findByText(/Download started/)).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Follow it in Downloads' })).toBeInTheDocument();
    expect(downloads).toEqual([{ releaseId: uhd.id }]);
  });

  it('shows the server’s error on the search text field', async () => {
    const user = await openPage();
    await user.type(screen.getByRole('textbox', { name: /Search text/ }), '   ');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    expect(await screen.findByText('Type something to search for.')).toBeInTheDocument();
    expect(screen.queryByRole('list', { name: 'Releases' })).not.toBeInTheDocument();
  });

  it.each(['/search', '/settings/indexers'])('links from %s', async (path) => {
    renderApp(path);
    expect(await screen.findByRole('link', { name: 'Advanced search' })).toHaveAttribute(
      'href',
      expect.stringContaining('/advanced-search'),
    );
  });

  it('hides the link without downloads.create', async () => {
    mockSettings.setPermissions(['library.view']);
    renderApp('/search');
    await screen.findByRole('heading', { level: 1, name: 'Search' });
    await waitFor(() => {
      expect(screen.queryByRole('link', { name: 'Advanced search' })).not.toBeInTheDocument();
    });
  });
});
