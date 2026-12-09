import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import type { CreateDownloadRequest, ReleaseSearchRequest } from '../api/mediaman.schemas';
import { mockDownloads } from '../mocks/downloads';
import { server } from '../mocks/node';
import { mockQuality } from '../mocks/quality';
import { mockMovieReleases } from '../mocks/releases';
import { mockSettings } from '../mocks/settings';
import { renderApp } from '../test/renderApp';
import { rankReleases } from '../lib/releaseRanking';

const movie = '/catalog?ref=tmdb%3Amovie%2F10688';
const show = '/catalog?ref=tmdb%3Atv%2F2996';

function recordSearches() {
  const bodies: ReleaseSearchRequest[] = [];
  server.events.on('request:start', ({ request }) => {
    if (request.method === 'POST' && request.url.endsWith('/catalog/releases')) {
      void request
        .clone()
        .json()
        .then((b) => bodies.push(b as ReleaseSearchRequest));
    }
  });
  return bodies;
}

const releaseNames = () =>
  within(screen.getByRole('list', { name: 'Releases' }))
    .getAllByRole('listitem')
    .filter((li) => li.parentElement?.getAttribute('aria-label') === 'Releases')
    .map((li) => li.querySelector('span')?.textContent);

async function openGet(path: string) {
  const user = userEvent.setup();
  renderApp(path);
  await user.click(await screen.findByRole('button', { name: 'Get' }));
  return { user, dialog: await screen.findByRole('dialog') };
}

describe('Get dialog', () => {
  afterEach(() => {
    server.events.removeAllListeners();
  });

  it('hides Get without downloads.create', async () => {
    mockSettings.setPermissions(['library.view']);
    renderApp(movie);
    expect(await screen.findByRole('heading', { level: 1, name: 'The Arrival' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Get' })).not.toBeInTheDocument();
  });

  it("shows a movie's releases with quality, size, seeders, indexer, failed sources and dangerous flags", async () => {
    const { user, dialog } = await openGet(movie);

    expect(await within(dialog).findByRole('list', { name: 'Releases' })).toBeInTheDocument();
    expect(releaseNames()).toEqual(mockMovieReleases.map((r) => r.title));
    const first = within(dialog).getByText('The.Arrival.1996.1080p.BluRay.x264-GRP').closest('li');
    expect(first).not.toBeNull();
    const row = within(first as HTMLElement);
    expect(row.getByText('High bitrate')).toBeInTheDocument();
    expect(row.getByText('8.6 GB · 120 seeders · Public Tracker')).toBeInTheDocument();

    const danger = within(dialog).getByText('The.Arrival.1996.720p.WEB.exe').closest('li') as HTMLElement;
    expect(within(danger).getByText('Dangerous file type')).toBeInTheDocument();
    expect(within(danger).getByRole('button', { name: /^Get / })).toBeDisabled();

    await user.click(within(dialog).getByText('1 source failed'));
    expect(within(dialog).getByText(/Slow Site: Slow Site didn't answer within 15 seconds/)).toBeVisible();
  });

  it('re-ranks as chips change without searching again', async () => {
    const searches = recordSearches();
    const { user, dialog } = await openGet(movie);
    await within(dialog).findByRole('list', { name: 'Releases' });
    expect(releaseNames()[0]).toBe('The.Arrival.1996.1080p.BluRay.x264-GRP');

    const resolution = within(dialog).getByRole('group', {
      name: 'Resolution',
    });
    await user.click(within(resolution).getByRole('button', { name: '2160p' }));
    expect(within(resolution).getByRole('button', { name: '2160p' })).toHaveAttribute('aria-pressed', 'true');
    expect(releaseNames()[0]).toBe('The.Arrival.1996.2160p.UHD.BluRay.HDR.x265-GRP');

    // Codec options come from the results.
    const codec = within(dialog).getByRole('group', { name: 'Codec' });
    expect(
      within(codec)
        .getAllByRole('button')
        .map((b) => b.textContent),
    ).toEqual(['x264', 'x265']);
    await user.click(within(resolution).getByRole('button', { name: '2160p' }));
    expect(releaseNames()[0]).toBe('The.Arrival.1996.1080p.BluRay.x264-GRP');
    expect(searches).toHaveLength(1);
  });

  it('searches a chosen season and episodes, and prioritizes first episodes of a pack', async () => {
    const searches = recordSearches();
    const bodies: CreateDownloadRequest[] = [];
    server.events.on('request:start', ({ request }) => {
      if (request.method === 'POST' && new URL(request.url).pathname.endsWith('/downloads')) {
        void request
          .clone()
          .json()
          .then((b) => bodies.push(b as CreateDownloadRequest));
      }
    });
    const { user, dialog } = await openGet(show);
    await within(dialog).findByRole('list', { name: 'Releases' });
    expect(searches[0]).toEqual({ titleRef: 'tmdb:tv/2996', season: 1 });
    expect(releaseNames()).toEqual(['The.Office.UK.S01.1080p.WEB.x264-GRP']);

    await user.selectOptions(within(dialog).getByRole('combobox', { name: 'Season' }), 'Series Two');
    await within(dialog).findByText('The.Office.UK.S02.1080p.WEB.x264-GRP');
    await user.click(within(dialog).getByRole('checkbox', { name: 'Episode 1' }));
    await within(dialog).findByText('The.Office.UK.S02E01.720p.HDTV.x264-GRP');
    await waitFor(() => {
      expect(searches.at(-1)).toEqual({
        titleRef: 'tmdb:tv/2996',
        season: 2,
        episodes: [1],
      });
    });
    expect(
      within(dialog).queryByRole('checkbox', {
        name: 'Prioritize first episodes',
      }),
    ).not.toBeInTheDocument();

    await user.click(within(dialog).getByRole('checkbox', { name: 'Whole season' }));
    await user.click(
      await within(dialog).findByRole('checkbox', {
        name: 'Prioritize first episodes',
      }),
    );
    await user.click(
      within(dialog).getByRole('button', {
        name: 'Get The.Office.UK.S02.1080p.WEB.x264-GRP',
      }),
    );
    expect(
      await within(dialog).findByText(/Download started: The.Office.UK.S02.1080p.WEB.x264-GRP/),
    ).toBeInTheDocument();
    expect(bodies).toEqual([{ releaseId: 'rel-s2-pack', prioritizeFirstEpisodes: true }]);
  });

  it('closes on Cancel, over the desktop title bar too, and gives focus back to Get', async () => {
    const { user, dialog } = await openGet(movie);
    // In the desktop app the header drags the window and would take the click unless the overlay opts out.
    expect(dialog.closest('.no-drag')).not.toBeNull();
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Get' })).toHaveFocus();
  });

  it('starts a download and links to Downloads', async () => {
    const { user, dialog } = await openGet(movie);
    await user.click(
      await within(dialog).findByRole('button', {
        name: 'Get The.Arrival.1996.1080p.BluRay.x264-GRP',
      }),
    );
    await user.click(
      await within(dialog).findByRole('link', {
        name: 'Follow it in Downloads',
      }),
    );
    expect(await screen.findByText('The.Arrival.1996.1080p.BluRay.x264-GRP')).toBeInTheDocument();
  });

  it("says why a download can't start", async () => {
    mockDownloads.setVpn({ state: 'blocked', mode: 'interface' });
    const { user, dialog } = await openGet(movie);
    await user.click(
      await within(dialog).findByRole('button', {
        name: 'Get The.Arrival.1996.1080p.BluRay.x264-GRP',
      }),
    );
    expect(await within(dialog).findByText("Torrents can't start yet.")).toBeInTheDocument();
    expect(
      within(dialog).getByText('Check the VPN in Settings → Torrents and VPN, then try again.'),
    ).toBeInTheDocument();
    expect(within(dialog).queryByRole('button', { name: 'Search again' })).not.toBeInTheDocument();
  });

  it('offers to search again when a result has expired', async () => {
    const searches = recordSearches();
    server.use(
      http.post(
        '*/downloads',
        () =>
          HttpResponse.json(
            {
              title: 'That release has expired.',
              status: 404,
              code: 'releases.not_found',
              action: 'Search again to see current releases.',
            },
            { status: 404 },
          ),
        { once: true },
      ),
    );
    const { user, dialog } = await openGet(movie);
    const get = { name: 'Get The.Arrival.1996.1080p.BluRay.x264-GRP' };
    await user.click(await within(dialog).findByRole('button', get));
    expect(await within(dialog).findByText('That release has expired.')).toBeInTheDocument();
    // Hold the fresh search open; returning nothing then falls through to the default handler.
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    server.use(
      http.post(
        '*/catalog/releases',
        async () => {
          await gate;
        },
        { once: true },
      ),
    );
    await user.click(within(dialog).getByRole('button', { name: 'Search again' }));
    await waitFor(() => {
      expect(searches).toHaveLength(2);
    });
    // The expired rows stay up during the refetch but can't be clicked.
    expect(within(dialog).getByRole('button', get)).toBeDisabled();
    release();
    await waitFor(() => {
      expect(within(dialog).getByRole('button', get)).toBeEnabled();
    });
    expect(within(dialog).queryByText('That release has expired.')).not.toBeInTheDocument();
    await user.click(await within(dialog).findByRole('button', get));
    expect(await within(dialog).findByRole('link', { name: 'Follow it in Downloads' })).toBeInTheDocument();
  });

  it('says what went wrong with the search and tries again', async () => {
    let fail = true;
    server.use(
      http.post('*/catalog/releases', () =>
        fail
          ? HttpResponse.json(
              {
                title: "The catalog didn't answer.",
                status: 503,
                code: 'metadata.unavailable',
                action: 'Try again in a moment.',
              },
              { status: 503 },
            )
          : HttpResponse.json({ items: mockMovieReleases, failedSources: [] }),
      ),
    );
    const { user, dialog } = await openGet(movie);
    expect(await within(dialog).findByText("The catalog didn't answer.")).toBeInTheDocument();
    fail = false;
    await user.click(within(dialog).getByRole('button', { name: 'Try again' }));
    expect(await within(dialog).findByRole('list', { name: 'Releases' })).toBeInTheDocument();
    expect(within(dialog).queryByText(/sources? failed/)).not.toBeInTheDocument();
  });

  describe('quality chips', () => {
    it("pre-fills the chips from the user's last choice", async () => {
      mockQuality.lastFilter = { resolutions: ['2160p'] };
      const { dialog } = await openGet(movie);
      const resolution = await within(dialog).findByRole('group', { name: 'Resolution' });
      await waitFor(() => {
        expect(within(resolution).getByRole('button', { name: '2160p' })).toHaveAttribute('aria-pressed', 'true');
      });
      expect(releaseNames()[0]).toBe('The.Arrival.1996.2160p.UHD.BluRay.HDR.x265-GRP');
    });

    it('picks a saved profile into the chips', async () => {
      mockQuality.addProfile('4K HDR', { resolutions: ['2160p'], dynamicRanges: ['hdr'] });
      const { user, dialog } = await openGet(movie);
      await user.selectOptions(await within(dialog).findByRole('combobox', { name: 'Saved profile' }), '4K HDR');
      const range = within(dialog).getByRole('group', { name: 'Dynamic range' });
      expect(within(range).getByRole('button', { name: 'HDR' })).toHaveAttribute('aria-pressed', 'true');
      expect(releaseNames()[0]).toBe('The.Arrival.1996.2160p.UHD.BluRay.HDR.x265-GRP');
    });

    it('saves the chips as a profile, and says when the name is taken', async () => {
      mockQuality.addProfile('Small', {});
      const { user, dialog } = await openGet(movie);
      const resolution = await within(dialog).findByRole('group', { name: 'Resolution' });
      await user.click(within(resolution).getByRole('button', { name: '1080p' }));

      await user.click(within(dialog).getByRole('button', { name: 'Save as profile' }));
      await user.type(within(dialog).getByRole('textbox', { name: 'Profile name' }), 'small');
      await user.click(within(dialog).getByRole('button', { name: 'Save profile' }));
      expect(await within(dialog).findByRole('alert')).toHaveTextContent("You already have a profile called 'small'");

      await user.clear(within(dialog).getByRole('textbox', { name: 'Profile name' }));
      await user.type(within(dialog).getByRole('textbox', { name: 'Profile name' }), 'Full HD');
      await user.click(within(dialog).getByRole('button', { name: 'Save profile' }));
      expect(await within(dialog).findByRole('option', { name: 'Full HD' })).toBeInTheDocument();
      expect(mockQuality.profiles.find((p) => p.name === 'Full HD')?.filter).toEqual({ resolutions: ['1080p'] });
    });

    it('remembers the chips on each Get', async () => {
      const { user, dialog } = await openGet(movie);
      const resolution = await within(dialog).findByRole('group', { name: 'Resolution' });
      await user.click(within(resolution).getByRole('button', { name: '2160p' }));
      await user.click(
        within(dialog).getByRole('button', { name: 'Get The.Arrival.1996.2160p.UHD.BluRay.HDR.x265-GRP' }),
      );
      await waitFor(() => {
        expect(mockQuality.lastFilter).toEqual({ resolutions: ['2160p'] });
      });
    });
  });
});

describe('rankReleases', () => {
  it('ranks by chip matches (case-insensitive, any language), then seeders', () => {
    const ranked = rankReleases(mockMovieReleases, {
      codecs: ['X265'],
      languages: ['en', 'fr'],
    });
    expect(ranked.map((r) => r.id)).toEqual(['rel-movie-2160', 'rel-movie-1080', 'rel-movie-exe']);
  });
});
