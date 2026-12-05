import { http, HttpResponse } from 'msw';
import type {
  BitrateTierInput,
  BitrateTierRow,
  QualityFilter,
  QualityProfile,
  QualityProfileInput,
} from '../api/mediaman.schemas';
import { mockSettings } from './settings';

const problem = (body: Record<string, unknown> & { status: number }) =>
  HttpResponse.json(body, { status: body.status, headers: { 'Content-Type': 'application/problem+json' } });

const invalid = (errors: Record<string, string[]>) =>
  problem({
    title: 'Check your choices.',
    status: 400,
    code: 'quality.invalid',
    detail: "Some choices aren't valid.",
    action: 'Fix the highlighted fields, then save.',
    errors,
  });

const notFound = () =>
  problem({
    title: 'Profile not found.',
    status: 404,
    code: 'quality.not_found',
    detail: 'You have no quality profile with this id; it may have been deleted.',
    action: 'Reload your profiles and pick one from the list.',
  });

/** The SPEC §8 tier table. */
export const mockTierDefaults: BitrateTierRow[] = [
  { resolution: '720p', medium: 0.7, high: 1.5, max: 3 },
  { resolution: '1080p', medium: 1.5, high: 4, max: 10 },
  { resolution: '1440p', medium: 2.5, high: 6, max: 14 },
  { resolution: '2160p', medium: 4, high: 10, max: 25 },
];

const maxProfiles = 50;

/**
 * The tier table (`settings.manage`, rows in order with 0 < medium < high < max ≤ 1000), the user's saved profiles
 * (names unique ignoring case, at most 50) and the last-used chips, with the server's rules; `reset` after each test.
 */
function createMockQuality() {
  let tiers = mockTierDefaults;
  let profiles: QualityProfile[] = [];
  let lastFilter: QualityFilter = {};
  let nextId = 1;

  const lacks = () =>
    problem({
      title: "You don't have access to this.",
      status: 403,
      code: 'auth.forbidden',
      detail: "Your account doesn't have the 'settings.manage' permission this needs.",
      action: 'Ask an admin to give your role this permission.',
    });
  const canManage = () => mockSettings.account.permissions.includes('settings.manage');
  const tierSettings = () => ({ rows: tiers, defaults: mockTierDefaults });

  const nameProblem = (input: QualityProfileInput, id?: string) => {
    const name = input.name.trim();
    if (name === '' || name.length > 60) return `Give the profile a name of up to 60 characters.`;
    if (profiles.some((p) => p.id !== id && p.name.toLowerCase() === name.toLowerCase()))
      return `You already have a profile called '${name}'. Pick another name, or edit that one.`;
    return undefined;
  };

  const add = (name: string, filter: QualityFilter): QualityProfile => {
    const profile = { id: `01920000-0000-7000-8000-${String(nextId++).padStart(12, '0')}`, name, filter };
    profiles = [...profiles, profile];
    return profile;
  };

  return {
    reset() {
      tiers = mockTierDefaults;
      profiles = [];
      lastFilter = {};
      nextId = 1;
    },
    /** Seeds a saved profile, as if the user had saved it. */
    addProfile(name: string, filter: QualityFilter): QualityProfile {
      return add(name, filter);
    },
    get profiles() {
      return profiles;
    },
    get lastFilter() {
      return lastFilter;
    },
    set lastFilter(filter: QualityFilter) {
      lastFilter = filter;
    },
    handlers: [
      http.get('*/settings/quality/tiers', () => (canManage() ? HttpResponse.json(tierSettings()) : lacks())),
      http.put('*/settings/quality/tiers', async ({ request }) => {
        if (!canManage()) return lacks();
        const { rows } = (await request.json()) as BitrateTierInput;
        const errors: Record<string, string[]> = {};
        mockTierDefaults.forEach((d, i) => {
          const row = rows[i];
          if (row?.resolution !== d.resolution) errors[`rows.${d.resolution}`] = [`Send one row for ${d.resolution}.`];
          else if (!(row.medium > 0 && row.medium < row.high && row.high < row.max && row.max <= 1000))
            errors[`rows.${d.resolution}`] = [
              'Each tier must start above the one before: 0 < Medium < High < Max, and Max at most 1000 GB per hour.',
            ];
        });
        if (Object.keys(errors).length > 0) return invalid(errors);
        tiers = rows;
        return HttpResponse.json(tierSettings());
      }),
      http.get('*/quality/profiles', () =>
        HttpResponse.json({ items: [...profiles].sort((a, b) => a.name.localeCompare(b.name)) }),
      ),
      http.post('*/quality/profiles', async ({ request }) => {
        const input = (await request.json()) as QualityProfileInput;
        if (profiles.length >= maxProfiles)
          return problem({
            title: 'Too many profiles.',
            status: 409,
            code: 'quality.profile_limit',
            detail: `You already have ${String(maxProfiles)} saved quality profiles.`,
            action: 'Delete one you no longer use, then save again.',
          });
        const name = nameProblem(input);
        if (name !== undefined) return invalid({ name: [name] });
        return HttpResponse.json(add(input.name.trim(), input.filter ?? {}), { status: 201 });
      }),
      http.put('*/quality/profiles/:id', async ({ request, params }) => {
        const input = (await request.json()) as QualityProfileInput;
        const existing = profiles.find((p) => p.id === params.id);
        if (existing === undefined) return notFound();
        const name = nameProblem(input, existing.id);
        if (name !== undefined) return invalid({ name: [name] });
        const saved = { ...existing, name: input.name.trim(), filter: input.filter ?? {} };
        profiles = profiles.map((p) => (p.id === saved.id ? saved : p));
        return HttpResponse.json(saved);
      }),
      http.delete('*/quality/profiles/:id', ({ params }) => {
        if (!profiles.some((p) => p.id === params.id)) return notFound();
        profiles = profiles.filter((p) => p.id !== params.id);
        return new HttpResponse(null, { status: 204 });
      }),
      http.get('*/quality/last-filter', () => HttpResponse.json(lastFilter)),
      http.put('*/quality/last-filter', async ({ request }) => {
        lastFilter = (await request.json()) as QualityFilter;
        return HttpResponse.json(lastFilter);
      }),
    ],
  };
}

export const mockQuality = createMockQuality();
