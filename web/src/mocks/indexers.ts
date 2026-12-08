import { http, HttpResponse } from 'msw';
import type {
  DefinitionImportResult,
  ImportDefinitionsRequest,
  Indexer,
  IndexerCreateRequest,
  IndexerDefinition,
  IndexerSettings,
  IndexerUpdateRequest,
} from '../api/mediaman.schemas';
import { mockSettings } from './settings';

const problem = (body: Record<string, unknown> & { status: number }) =>
  HttpResponse.json(body, { status: body.status, headers: { 'Content-Type': 'application/problem+json' } });

const forbidden = () =>
  problem({
    title: "You don't have access to this.",
    status: 403,
    code: 'auth.forbidden',
    detail: "Your account doesn't have the 'indexers.manage' permission this needs.",
    action: 'Ask an admin to give your role this permission.',
  });

const invalid = (errors: Record<string, string[]>) =>
  problem({ title: 'Check the indexer.', status: 400, code: 'indexers.invalid', errors });

const notFound = () =>
  problem({
    title: 'Indexer not found.',
    status: 404,
    code: 'indexers.not_found',
    detail: "The indexer isn't there any more.",
    action: 'Reload the page.',
  });

/** An indexer as the store keeps it: secrets by name, never returned. */
type Stored = Omit<Indexer, 'secretsSet'> & { secrets: Record<string, string> };

const lacks = () => !mockSettings.account.permissions.includes('indexers.manage');
const secretNames = ['password', 'apikey', 'cookie'];
const isHttp = (url: string) => /^https?:\/\/\S+$/.test(url);

/** A private site with a login form: a note, a username, a password, a select and a checkbox. */
export const mockHtmlDefinition: IndexerDefinition = {
  id: '01920000-0000-7000-8000-000000000901',
  key: 'examplehtml',
  name: 'Example HTML',
  version: '1',
  sourceUrl: 'https://indexers.prowlarr.com/master/11/package.zip',
  settings: [
    { name: 'info', type: 'info', label: 'About', default: '<b>Sign up</b> &amp; verify at example.org first.' },
    { name: 'info_flaresolverr', type: 'info_flaresolverr' },
    { name: 'username', type: 'text', label: 'Username' },
    { name: 'password', type: 'password', label: 'Password' },
    { name: 'sort', type: 'select', label: 'Sort by', default: 'seeders', options: { seeders: 'Seeders', date: 'Date' } },
    { name: 'freeleech', type: 'checkbox', label: 'Only freeleech', default: 'false' },
    { name: 'category', type: 'select', label: 'Category', options: { all: 'All', movies: 'Movies' } },
  ],
};

/** A public JSON site with no settings. */
export const mockJsonDefinition: IndexerDefinition = {
  id: '01920000-0000-7000-8000-000000000902',
  key: 'examplejson',
  name: 'Example JSON',
  version: '1',
  sourceUrl: 'https://indexers.prowlarr.com/master/11/package.zip',
  settings: [],
};

export const mockIndexer: Indexer = {
  id: '01920000-0000-7000-8000-000000000951',
  name: 'Example JSON',
  type: 'cardigann',
  definitionId: mockJsonDefinition.id,
  definitionKey: mockJsonDefinition.key,
  enabled: true,
  useFlareSolverr: false,
  settings: {},
  secretsSet: [],
  health: { status: 'unknown', checkedAt: '2026-10-06T12:00:00Z' },
};

/**
 * Settings → Indexers with the server's rules: importing adds `mockHtmlDefinition` (a URL containing `down` answers
 * 502), secrets are write-only (`secretsSet`), testing makes an indexer healthy, and `/settings/indexers` takes an
 * http(s) address or empty. `reset` restores `mockJsonDefinition`, `mockIndexer` and no FlareSolverr address.
 */
export function createIndexersStore() {
  let definitions: IndexerDefinition[] = [];
  let indexers: Stored[] = [];
  let flareSolverrUrl: string | undefined;
  let next = 960;

  const reset = () => {
    definitions = [mockJsonDefinition];
    indexers = [{ ...mockIndexer, secrets: {} }];
    flareSolverrUrl = undefined;
    next = 960;
  };
  reset();

  const shown = ({ secrets, ...indexer }: Stored): Indexer => ({
    ...indexer,
    secretsSet: Object.keys(secrets).filter((name) => secrets[name] !== ''),
  });
  const split = (settings: Record<string, string>) => {
    const plain: Record<string, string> = {};
    const secrets: Record<string, string> = {};
    for (const [name, value] of Object.entries(settings)) (secretNames.includes(name) ? secrets : plain)[name] = value;
    return { plain, secrets };
  };

  const handlers = [
    http.get('*/indexer-definitions', () => (lacks() ? forbidden() : HttpResponse.json({ items: definitions }))),
    http.post('*/indexer-definitions/import', async ({ request }) => {
      if (lacks()) return forbidden();
      const { url } = (await request.json()) as ImportDefinitionsRequest;
      if (url !== undefined && !isHttp(url)) return problem({ title: 'Check the URL.', status: 400, code: 'bad_request', errors: { url: ['Enter an http(s) address.'] } });
      if (url?.includes('down') === true) {
        return problem({
          title: "The definitions couldn't be downloaded.",
          status: 502,
          code: 'indexers.source_unavailable',
          action: 'Check the address, or try again later.',
        });
      }
      const added = definitions.includes(mockHtmlDefinition) ? 0 : 1;
      if (added === 1) definitions = [...definitions, mockHtmlDefinition];
      const result: DefinitionImportResult = {
        sourceUrl: url ?? mockHtmlDefinition.sourceUrl,
        added,
        updated: 0,
        unchanged: definitions.length - added,
        skipped: [{ key: 'broken', reason: 'It has no search paths.' }],
      };
      return HttpResponse.json(result);
    }),
    http.get('*/indexers', () => (lacks() ? forbidden() : HttpResponse.json({ items: indexers.map(shown) }))),
    http.post('*/indexers', async ({ request }) => {
      if (lacks()) return forbidden();
      const body = (await request.json()) as IndexerCreateRequest;
      const definition = definitions.find((d) => d.id === body.definitionId);
      const errors: Record<string, string[]> = {};
      if (body.name.trim() === '') errors.name = ['Give the indexer a name.'];
      if (body.type === 'torznab' && !isHttp(body.settings?.url ?? '')) errors['settings.url'] = ['Enter the feed URL.'];
      if (body.type !== 'torznab' && definition === undefined) errors.definitionId = ['Choose a definition.'];
      if (Object.keys(errors).length > 0) return invalid(errors);
      const { plain, secrets } = split(body.settings ?? {});
      const added: Stored = {
        id: `01920000-0000-7000-8000-${String(next++).padStart(12, '0')}`,
        name: body.name,
        type: body.type ?? 'cardigann',
        definitionId: definition?.id,
        definitionKey: definition?.key,
        enabled: body.enabled ?? true,
        useFlareSolverr: body.useFlareSolverr ?? false,
        settings: plain,
        secrets,
        health: { status: 'unknown', checkedAt: '2026-10-06T12:00:00Z' },
      };
      indexers = [...indexers, added].sort((a, b) => a.name.localeCompare(b.name));
      return HttpResponse.json(shown(added), { status: 201 });
    }),
    http.patch('*/indexers/:indexerId', async ({ params, request }) => {
      if (lacks()) return forbidden();
      const indexer = indexers.find((i) => i.id === params.indexerId);
      if (indexer === undefined) return notFound();
      const body = (await request.json()) as IndexerUpdateRequest;
      if (body.name?.trim() === '') return invalid({ name: ['Give the indexer a name.'] });
      if (body.name !== undefined) indexer.name = body.name;
      if (body.enabled !== undefined) indexer.enabled = body.enabled;
      if (body.useFlareSolverr !== undefined) indexer.useFlareSolverr = body.useFlareSolverr;
      if (body.settings !== undefined) {
        const { plain, secrets } = split(body.settings);
        indexer.settings = plain;
        indexer.secrets = { ...indexer.secrets, ...secrets };
      }
      return HttpResponse.json(shown(indexer));
    }),
    http.delete('*/indexers/:indexerId', ({ params }) => {
      if (lacks()) return forbidden();
      if (!indexers.some((i) => i.id === params.indexerId)) return notFound();
      indexers = indexers.filter((i) => i.id !== params.indexerId);
      return new HttpResponse(null, { status: 204 });
    }),
    http.post('*/indexers/:indexerId/test', ({ params }) => {
      if (lacks()) return forbidden();
      const indexer = indexers.find((i) => i.id === params.indexerId);
      if (indexer === undefined) return notFound();
      indexer.health = {
        status: 'healthy',
        message: 'Signed in and found 50 releases.',
        checkedAt: '2026-10-06T12:05:00Z',
        lastSuccessAt: '2026-10-06T12:05:00Z',
      };
      return HttpResponse.json(shown(indexer));
    }),
    http.get('*/settings/indexers', () =>
      lacks() ? forbidden() : HttpResponse.json<IndexerSettings>(flareSolverrUrl === undefined ? {} : { flareSolverrUrl }),
    ),
    http.put('*/settings/indexers', async ({ request }) => {
      if (lacks()) return forbidden();
      const url = ((await request.json()) as IndexerSettings).flareSolverrUrl ?? '';
      if (url !== '' && !isHttp(url)) return invalid({ flareSolverrUrl: ['Enter an http(s) address, like http://localhost:8191.'] });
      flareSolverrUrl = url === '' ? undefined : url;
      return HttpResponse.json<IndexerSettings>(flareSolverrUrl === undefined ? {} : { flareSolverrUrl });
    }),
  ];

  return { handlers, reset };
}

export const mockIndexers = createIndexersStore();
