import { http, HttpResponse } from 'msw';
import type {
  RawReleaseSearchRequest,
  Release,
  ReleaseSearchRequest,
  ReleaseSearchResult,
} from '../api/mediaman.schemas';
import { mockCatalog } from './attention';

const gb = 1024 ** 3;
const indexers = {
  one: {
    indexerId: '01920000-0000-7000-8000-000000000901',
    indexerName: 'Public Tracker',
  },
  two: {
    indexerId: '01920000-0000-7000-8000-000000000902',
    indexerName: 'Private Site',
  },
};

const release = (id: string, overrides: Partial<Release> & Pick<Release, 'title'>): Release => ({
  id,
  ...indexers.one,
  sizeBytes: 2 * gb,
  seeders: 10,
  leechers: 1,
  quality: { dynamicRange: 'sdr', languages: [] },
  chipMatches: 0,
  dangerous: false,
  ...overrides,
});

/** A movie's results, ranked by seeders as the server does with no chips: the 1080p x264 one leads. */
export const mockMovieReleases: Release[] = [
  release('rel-movie-1080', {
    title: 'The.Arrival.1996.1080p.BluRay.x264-GRP',
    sizeBytes: 8 * gb,
    seeders: 120,
    quality: {
      resolution: '1080p',
      dynamicRange: 'sdr',
      bitrateTier: 'high',
      codec: 'x264',
      source: 'BluRay',
      audio: 'DTS',
      languages: ['en'],
    },
  }),
  release('rel-movie-2160', {
    ...indexers.two,
    title: 'The.Arrival.1996.2160p.UHD.BluRay.HDR.x265-GRP',
    sizeBytes: 20 * gb,
    seeders: 40,
    quality: {
      resolution: '2160p',
      dynamicRange: 'hdr',
      bitrateTier: 'max',
      codec: 'x265',
      source: 'BluRay',
      languages: ['en'],
    },
  }),
  release('rel-movie-exe', {
    title: 'The.Arrival.1996.720p.WEB.exe',
    sizeBytes: gb,
    seeders: 5,
    quality: {
      resolution: '720p',
      dynamicRange: 'sdr',
      bitrateTier: 'low',
      source: 'WEB',
      languages: [],
    },
    dangerous: true,
  }),
];

/** A show season's results: the season pack and one episode. */
export const mockShowReleases = (season: number): Release[] => [
  release(`rel-s${String(season)}-pack`, {
    title: `The.Office.UK.S0${String(season)}.1080p.WEB.x264-GRP`,
    sizeBytes: 6 * gb,
    seeders: 30,
    season,
    quality: {
      resolution: '1080p',
      dynamicRange: 'sdr',
      bitrateTier: 'medium',
      codec: 'x264',
      source: 'WEB',
      languages: ['en'],
    },
  }),
  release(`rel-s${String(season)}-e1`, {
    title: `The.Office.UK.S0${String(season)}E01.720p.HDTV.x264-GRP`,
    sizeBytes: gb / 2,
    seeders: 8,
    season,
    episodes: [1],
    quality: {
      resolution: '720p',
      dynamicRange: 'sdr',
      bitrateTier: 'medium',
      codec: 'x264',
      source: 'HDTV',
      languages: ['en'],
    },
  }),
];

export const mockFailedSource = {
  indexerId: '01920000-0000-7000-8000-000000000903',
  name: 'Slow Site',
  reason: "Slow Site didn't answer within 15 seconds. Check the site is up, then search again.",
};

/** The name of a result `POST /catalog/releases` hands out, for `POST /downloads` with a `releaseId`; else undefined. */
export const mockReleaseName = (id: string) =>
  [...mockMovieReleases, ...[0, 1, 2].flatMap(mockShowReleases)].find((r) => r.id === id)?.title;

const invalid = (errors: Record<string, string[]>) =>
  HttpResponse.json(
    {
      title: "That search can't be run.",
      status: 400,
      code: 'releases.invalid',
      detail: 'One or more fields are invalid; each one says why.',
      action: 'Fix the highlighted fields, then try again.',
      errors,
    },
    { status: 400, headers: { 'Content-Type': 'application/problem+json' } },
  );

/**
 * `POST /catalog/releases` with the server's season rules: movies get `mockMovieReleases`, a show's season gets
 * `mockShowReleases` (only the chosen episodes and the pack when `episodes` is set), and every search lists
 * `mockFailedSource`. `POST /releases/search`: a blank query is `releases.invalid`, a show search gets season 1, else
 * the movie results. Stateless.
 */
export const releaseHandlers = [
  http.post('*/catalog/releases', async ({ request }) => {
    const body = (await request.json()) as ReleaseSearchRequest;
    const title = mockCatalog.find((c) => c.titleRef === body.titleRef);
    if (title?.kind === 'movie' && body.season !== undefined)
      return invalid({ season: ["A movie doesn't have seasons."] });
    if (title?.kind === 'show' && body.season === undefined)
      return invalid({ season: ['Choose a season of the show.'] });
    const chosen = body.episodes ?? [];
    const items =
      title?.kind === 'show'
        ? mockShowReleases(body.season ?? 1).filter((r) =>
            chosen.length === 0
              ? r.episodes === undefined
              : r.episodes === undefined || r.episodes.some((e) => chosen.includes(e)),
          )
        : mockMovieReleases;
    return HttpResponse.json<ReleaseSearchResult>({
      items,
      failedSources: [mockFailedSource],
    });
  }),
  // Advanced search: a blank query is invalid; shows get season 1's results, anything else the movie's.
  http.post('*/releases/search', async ({ request }) => {
    const body = (await request.json()) as RawReleaseSearchRequest;
    if (body.query.trim() === '') return invalid({ query: ['Type something to search for.'] });
    return HttpResponse.json<ReleaseSearchResult>({
      items: body.kind === 'show' ? mockShowReleases(1) : mockMovieReleases,
      failedSources: [mockFailedSource],
    });
  }),
];
