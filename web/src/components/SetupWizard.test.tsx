import { screen, waitFor, within } from '@testing-library/react';
import userEvent, { type UserEvent } from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import type { ImportDefinitionsRequest, SetupRequest, VpnSettingsRequest } from '../api/mediaman.schemas';
import type { MediamanDesktop } from '../lib/desktop';
import { mockTokens } from '../mocks/handlers';
import { server } from '../mocks/node';
import { mockProfiles } from '../mocks/profiles';
import { clearTokens, storedTokens, storeTokens } from '../lib/session';
import { createFakeDesktopPlayer } from '../test/fakeDesktopPlayer';
import { fakeFolders } from '../test/fakeFolders';
import { renderApp } from '../test/renderApp';

const problem = (body: Record<string, unknown> & { status: number }) =>
  HttpResponse.json(body, { status: body.status, headers: { 'Content-Type': 'application/problem+json' } });

const setupRequired = () =>
  problem({ title: 'MediaMan is not set up yet.', status: 423, code: 'setup.required', action: 'Run the setup wizard.' });

async function fillAccount(user: UserEvent, password = 'correct horse battery') {
  await user.type(await screen.findByLabelText('Username'), 'owner');
  await user.type(screen.getByLabelText('Password'), password);
  await user.type(screen.getByLabelText('Confirm password'), password);
  await user.click(screen.getByRole('button', { name: 'Next' }));
}

async function reachLibraryStep(user: UserEvent) {
  await fillAccount(user);
  await user.click(await screen.findByLabelText(/My home network/));
  await user.click(screen.getByRole('button', { name: 'Next' }));
  await screen.findByRole('heading', { name: 'Add your first library' });
}

describe('setup wizard', () => {
  it('sends an un-set-up server to the wizard, which shows the logo', async () => {
    server.use(http.get('*/profiles', setupRequired));
    const { router } = renderApp('/movies');

    expect(await screen.findByRole('heading', { name: 'Create the owner account' })).toBeInTheDocument();
    expect(screen.getByRole('img', { name: 'MediaMan logo' })).toHaveAttribute('src', expect.stringContaining('logo'));
    expect(router.state.location.pathname).toBe('/setup');
  });

  it('drops a left-over session and shows the wizard, rather than looping back to Home', async () => {
    storeTokens(mockTokens('stale'));
    server.use(http.get('*/profiles', setupRequired));
    const { router } = renderApp('/');

    expect(await screen.findByRole('heading', { name: 'Create the owner account' })).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/setup');
    expect(storedTokens()).toBeUndefined();
  });

  it("clears a field's error when it's edited, and focuses each new step's heading", async () => {
    const user = userEvent.setup();
    renderApp('/setup');

    await user.click(await screen.findByRole('button', { name: 'Next' }));
    expect(screen.getByText('Enter a username.')).toBeInTheDocument();
    await user.type(screen.getByLabelText('Username'), 'o');
    expect(screen.queryByText('Enter a username.')).not.toBeInTheDocument();

    await user.type(screen.getByLabelText('Password'), 'correct horse battery');
    await user.type(screen.getByLabelText('Confirm password'), 'correct horse battery');
    await user.click(screen.getByRole('button', { name: 'Next' }));
    expect(await screen.findByRole('heading', { name: 'Choose who can connect' })).toHaveFocus();
  });

  it('sends a sign-in attempt on an un-set-up server to the wizard', async () => {
    server.use(http.post('*/auth/login', setupRequired));
    const user = userEvent.setup();
    renderApp('/sign-in');

    await user.type(await screen.findByLabelText('Username'), 'owner');
    await user.type(screen.getByLabelText('Password'), 'anything');
    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(await screen.findByRole('heading', { name: 'Create the owner account' })).toBeInTheDocument();
  });

  it("walks one step per screen, then signs the owner in, asks who's watching and lands on Home", async () => {
    let sent: SetupRequest | undefined;
    server.use(
      http.post('*/setup', async ({ request }) => {
        sent = (await request.json()) as SetupRequest;
        mockProfiles.clearPick();
        return HttpResponse.json({
          accessToken: 'access-setup',
          accessTokenExpiresAt: new Date(Date.now() + 15 * 60_000).toISOString(),
          refreshToken: 'refresh-setup',
          refreshTokenExpiresAt: new Date(Date.now() + 30 * 86_400_000).toISOString(),
        });
      }),
    );
    const user = userEvent.setup();
    const { router } = renderApp('/setup');

    expect(await screen.findByText('Step 1 of 5')).toBeInTheDocument();
    await fillAccount(user);
    expect(await screen.findByText('Step 2 of 5')).toBeInTheDocument();
    expect(screen.getByRole('radio', { name: /This computer only/ })).toBeChecked();
    await user.click(screen.getByRole('button', { name: 'Next' }));

    expect(await screen.findByText('Step 3 of 5')).toBeInTheDocument();
    await user.type(screen.getByLabelText('Folder path'), '/mnt/media/movies');
    await user.selectOptions(screen.getByLabelText('Contains'), 'movies');
    await user.click(screen.getByRole('button', { name: 'Finish setup' }));

    expect(await screen.findByText('Step 4 of 5')).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Protect torrents with a VPN' })).toHaveFocus();
    await user.click(await screen.findByRole('button', { name: 'Skip for now' }));
    expect(await screen.findByText('Step 5 of 5')).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Find torrents with indexers' })).toHaveFocus();
    await user.click(screen.getByRole('button', { name: 'Skip for now' }));

    expect(await screen.findByRole('heading', { name: "Who's watching?" })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'owner' }));
    await waitFor(() => { expect(router.state.location.pathname).toBe('/'); });
    expect(await screen.findByRole('heading', { name: 'Home' })).toBeInTheDocument();
    expect(storedTokens()?.accessToken).toBe('access-setup');
    expect(sent).toEqual({
      username: 'owner',
      password: 'correct horse battery',
      passwordPolicy: { requirePasswords: true, strongPasswords: false },
      mode: 'local',
      library: { path: '/mnt/media/movies', contentType: 'movies' },
    });
  });

  it('creates a folder for the first library when asked, with no path to type', async () => {
    let sent: SetupRequest | undefined;
    server.use(
      http.post('*/setup', async ({ request }) => {
        sent = (await request.clone().json()) as SetupRequest;
        return undefined; // On to the default handler.
      }),
    );
    const user = userEvent.setup();
    renderApp('/setup');
    await reachLibraryStep(user);

    await user.click(screen.getByRole('button', { name: 'Finish setup' }));
    expect(await screen.findByText('Enter the full path to a media folder.')).toBeInTheDocument();
    await user.click(screen.getByRole('checkbox', { name: /Create a folder for me/ }));
    expect(screen.queryByLabelText('Folder path')).not.toBeInTheDocument();
    expect(screen.queryByText('Enter the full path to a media folder.')).not.toBeInTheDocument();
    expect(screen.getByText(/This is a Managed library/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Finish setup' }));

    expect(await screen.findByText('Step 4 of 5')).toBeInTheDocument();
    expect(sent?.library).toEqual({ contentType: 'mixed' });
  });

  it('saves a VPN interface on the optional last step, then goes on', async () => {
    let sent: VpnSettingsRequest | undefined;
    server.use(
      http.put('*/settings/vpn', async ({ request }) => {
        sent = (await request.clone().json()) as VpnSettingsRequest;
        return undefined; // On to the store's handler.
      }),
    );
    const user = userEvent.setup();
    renderApp('/setup');
    await fillAccount(user);
    await user.click(await screen.findByRole('button', { name: 'Next' }));
    await user.type(await screen.findByLabelText('Folder path'), '/mnt/media');
    await user.click(screen.getByRole('button', { name: 'Finish setup' }));

    await user.selectOptions(await screen.findByLabelText('Network interface'), 'Mullvad WireGuard (10.64.12.7)');
    await user.click(screen.getByRole('button', { name: 'Save VPN path' }));

    expect(await screen.findByRole('heading', { name: 'Find torrents with indexers' })).toBeInTheDocument();
    expect(sent).toEqual({ mode: 'interface', interfaceId: 'mullvad' });
    await user.click(screen.getByRole('button', { name: 'Skip for now' }));
    expect(await screen.findByRole('heading', { name: "Who's watching?" })).toBeInTheDocument();
  });

  it('imports the community indexer definitions in one click on the optional last step, then goes on', async () => {
    let sent: ImportDefinitionsRequest | undefined;
    server.use(
      http.post('*/indexer-definitions/import', async ({ request }) => {
        sent = (await request.clone().json()) as ImportDefinitionsRequest;
        return undefined; // On to the store's handler.
      }),
    );
    const user = userEvent.setup();
    renderApp('/setup');
    await reachLibraryStep(user);
    await user.type(screen.getByLabelText('Folder path'), '/mnt/media');
    await user.click(screen.getByRole('button', { name: 'Finish setup' }));
    await user.click(await screen.findByRole('button', { name: 'Skip for now' }));

    await user.click(await screen.findByRole('button', { name: 'Import community definitions' }));

    expect(await screen.findByRole('heading', { name: "Who's watching?" })).toBeInTheDocument();
    expect(sent).toEqual({});
  });

  it("says why the indexer import failed, offers a retry and still lets setup finish", async () => {
    let calls = 0;
    server.use(
      http.post('*/indexer-definitions/import', () => {
        calls += 1;
        return problem({
          title: "The definitions couldn't be downloaded.",
          status: 502,
          code: 'indexers.source_unavailable',
          action: 'Check your internet connection, or skip and import later in Settings → Indexers.',
        });
      }),
    );
    const user = userEvent.setup();
    renderApp('/setup');
    await reachLibraryStep(user);
    await user.type(screen.getByLabelText('Folder path'), '/mnt/media');
    await user.click(screen.getByRole('button', { name: 'Finish setup' }));
    await user.click(await screen.findByRole('button', { name: 'Skip for now' }));
    await user.click(await screen.findByRole('button', { name: 'Import community definitions' }));

    expect(await screen.findByRole('alert')).toHaveTextContent("The definitions couldn't be downloaded.");
    expect(screen.getByRole('heading', { name: 'Find torrents with indexers' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    await waitFor(() => { expect(calls).toBe(2); });
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeEnabled();
    await user.click(screen.getByRole('button', { name: 'Skip for now' }));
    expect(await screen.findByRole('heading', { name: "Who's watching?" })).toBeInTheDocument();
  });

  it("checks the account step before moving on", async () => {
    const user = userEvent.setup();
    renderApp('/setup');

    await user.click(await screen.findByRole('button', { name: 'Next' }));
    expect(screen.getByText('Enter a username.')).toBeInTheDocument();
    expect(screen.getByText('Enter a password.')).toBeInTheDocument();
    expect(screen.getByText('At least 8 characters.')).toBeInTheDocument();

    await user.type(screen.getByLabelText('Password'), 'short');
    await user.click(screen.getByRole('button', { name: 'Next' }));
    expect(screen.getByText('Use a password of at least 8 characters.')).toBeInTheDocument();
    await user.clear(screen.getByLabelText('Password'));

    await user.type(screen.getByLabelText('Username'), 'owner');
    await user.type(screen.getByLabelText('Password'), 'correct horse battery');
    await user.type(screen.getByLabelText('Confirm password'), 'correct horse batter');
    await user.click(screen.getByRole('button', { name: 'Next' }));

    expect(screen.getByText("The passwords don't match. Type the same password twice.")).toBeInTheDocument();
    expect(screen.getByText('Step 1 of 5')).toBeInTheDocument();
  });

  it('sends a sign-in on an un-set-up server to the wizard before anything is typed', async () => {
    server.use(http.get('*/auth/sign-in-options', setupRequired));
    renderApp('/sign-in');

    expect(await screen.findByRole('heading', { name: 'Create the owner account' })).toBeInTheDocument();
  });

  it('lets the owner turn passwords off and have none, then sign in by picking the account', async () => {
    let sent: SetupRequest | undefined;
    server.use(
      http.post('*/setup', async ({ request }) => {
        sent = (await request.clone().json()) as SetupRequest;
        return undefined; // on to the mock setup, which records the policy
      }),
    );
    const user = userEvent.setup();
    const { router } = renderApp('/setup');

    await user.type(await screen.findByLabelText('Username'), 'owner');
    await user.click(screen.getByRole('checkbox', { name: /Require passwords/ }));
    expect(screen.getByText('Optional. If you set one: at least 8 characters.')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Next' }));
    await user.click(await screen.findByRole('button', { name: 'Next' }));
    await user.type(await screen.findByLabelText('Folder path'), '/mnt/media');
    await user.click(screen.getByRole('button', { name: 'Finish setup' }));
    await user.click(await screen.findByRole('button', { name: 'Skip for now' }));
    await user.click(await screen.findByRole('button', { name: 'Skip for now' }));

    expect(await screen.findByRole('heading', { name: "Who's watching?" })).toBeInTheDocument();
    expect(sent).toEqual({
      username: 'owner',
      passwordPolicy: { requirePasswords: false, strongPasswords: false },
      mode: 'local',
      library: { path: '/mnt/media', contentType: 'mixed' },
    });

    clearTokens();
    await router.navigate({ to: '/sign-in' });
    expect(await screen.findByText('Pick your account.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'owner' })).toBeInTheDocument();
  });

  it('states and checks the strong-password rule', async () => {
    const user = userEvent.setup();
    renderApp('/setup');

    await user.click(await screen.findByRole('checkbox', { name: /Strong passwords/ }));
    expect(
      screen.getByText('At least 12 characters, mixing at least 3 of: uppercase letters, lowercase letters, digits and symbols.'),
    ).toBeInTheDocument();
    await user.type(screen.getByLabelText('Username'), 'owner');
    await user.type(screen.getByLabelText('Password'), 'correct horse battery');
    await user.type(screen.getByLabelText('Confirm password'), 'correct horse battery');
    await user.click(screen.getByRole('button', { name: 'Next' }));
    expect(screen.getByText('Mix at least 3 of: uppercase letters, lowercase letters, digits and symbols.')).toBeInTheDocument();

    await user.clear(screen.getByLabelText('Password'));
    await user.clear(screen.getByLabelText('Confirm password'));
    await user.type(screen.getByLabelText('Password'), 'Correct horse battery');
    await user.type(screen.getByLabelText('Confirm password'), 'Correct horse battery');
    await user.click(screen.getByRole('button', { name: 'Next' }));
    expect(await screen.findByRole('heading', { name: 'Choose who can connect' })).toBeInTheDocument();
  });

  it("shows an unreadable path on the library step, and keeps the user's choices", async () => {
    server.use(
      http.post('*/setup', () =>
        problem({
          title: 'Some setup fields need fixing.',
          status: 400,
          code: 'setup.invalid',
          errors: { 'library.path': ["MediaMan can't read that folder. Check the path and its permissions."] },
        }),
      ),
    );
    const user = userEvent.setup();
    renderApp('/setup');
    await reachLibraryStep(user);

    await user.type(screen.getByLabelText('Folder path'), '/nope');
    await user.click(screen.getByRole('button', { name: 'Finish setup' }));

    expect(await screen.findByText("MediaMan can't read that folder. Check the path and its permissions.")).toBeInTheDocument();
    expect(screen.getByText('Step 3 of 5')).toBeInTheDocument();
    expect(storedTokens()).toBeUndefined();

    await user.click(screen.getByRole('button', { name: 'Back' }));
    expect(screen.getByRole('radio', { name: /My home network/ })).toBeChecked();
  });

  it('returns to the first step with an error', async () => {
    server.use(
      http.post('*/setup', () =>
        problem({
          title: 'Some setup fields need fixing.',
          status: 400,
          code: 'setup.invalid',
          errors: { username: ['Enter a username of 1 to 64 characters.'], 'library.path': ['Enter a full path.'] },
        }),
      ),
    );
    const user = userEvent.setup();
    renderApp('/setup');
    await reachLibraryStep(user);

    await user.type(screen.getByLabelText('Folder path'), 'relative');
    await user.click(screen.getByRole('button', { name: 'Finish setup' }));

    expect(await screen.findByText('Enter a username of 1 to 64 characters.')).toBeInTheDocument();
    expect(screen.getByText('Step 1 of 5')).toBeInTheDocument();
  });

  it('says when setup already ran and links to sign-in', async () => {
    server.use(
      http.post('*/setup', () =>
        problem({ title: 'MediaMan is already set up.', status: 409, code: 'setup.complete', action: 'Sign in instead.' }),
      ),
    );
    const user = userEvent.setup();
    renderApp('/setup');
    await reachLibraryStep(user);

    await user.type(screen.getByLabelText('Folder path'), '/mnt/media');
    await user.click(screen.getByRole('button', { name: 'Finish setup' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('MediaMan is already set up. Sign in instead.');
    expect(screen.getByRole('link', { name: 'Go to sign in' })).toHaveAttribute('href', '/sign-in');
  });
  describe('Browse…', () => {
    afterEach(() => {
      delete window.mediamanDesktop;
    });

    it("picks the library folder from the server's folders in a browser", async () => {
      server.use(fakeFolders);
      const user = userEvent.setup();
      renderApp('/setup');
      await reachLibraryStep(user);

      await user.click(screen.getByRole('button', { name: 'Browse for the folder' }));
      const dialog = await screen.findByRole('dialog', { name: 'Choose a folder' });
      const use = within(dialog).getByRole('button', { name: 'Use this folder' });
      expect(use).toBeDisabled();
      expect(use).toHaveAccessibleDescription('Open a folder, then choose it.');
      await user.click(await within(dialog).findByRole('button', { name: 'Home' }));
      await user.click(await within(dialog).findByRole('button', { name: 'Videos' }));
      expect(await within(dialog).findByText('No folders in here.')).toBeInTheDocument();
      await user.click(within(dialog).getByRole('button', { name: 'Use this folder' }));

      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
      expect(screen.getByLabelText('Folder path')).toHaveValue('/home/owner/Videos');
    });

    it("uses the desktop app's folder dialog, starting at the typed path, and keeps the path when cancelled", async () => {
      const starts: (string | undefined)[] = [];
      const answers = ['/mnt/picked', null];
      const bridge: MediamanDesktop = {
        isDesktop: true,
        platform: 'linux',
        server: { baseUrl: () => Promise.resolve(null) },
        tokens: { get: () => Promise.resolve(null), set: () => Promise.resolve(), clear: () => Promise.resolve() },
        player: createFakeDesktopPlayer(),
        folders: {
          open: () => Promise.resolve({ outcome: 'opened' }),
          choose: (startPath) => {
            starts.push(startPath);
            return Promise.resolve(answers.shift() ?? null);
          },
        },
      };
      window.mediamanDesktop = bridge;
      const user = userEvent.setup();
      renderApp('/setup');
      await reachLibraryStep(user);
      await user.type(screen.getByLabelText('Folder path'), '/mnt');

      await user.click(screen.getByRole('button', { name: 'Browse for the folder' }));
      await waitFor(() => { expect(screen.getByLabelText('Folder path')).toHaveValue('/mnt/picked'); });
      await user.click(screen.getByRole('button', { name: 'Browse for the folder' }));

      await waitFor(() => { expect(starts).toEqual(['/mnt', '/mnt/picked']); });
      expect(screen.getByLabelText('Folder path')).toHaveValue('/mnt/picked');
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    });

    it.each([
      ['has no folder dialog', undefined],
      ["can't open its folder dialog", () => Promise.reject(new Error('dialog failed'))],
    ])("falls back to the server's folders when the desktop app %s", async (_, choose) => {
      server.use(fakeFolders);
      window.mediamanDesktop = {
        isDesktop: true,
        platform: 'linux',
        server: { baseUrl: () => Promise.resolve(null) },
        tokens: { get: () => Promise.resolve(null), set: () => Promise.resolve(), clear: () => Promise.resolve() },
        player: createFakeDesktopPlayer(),
        folders: { open: () => Promise.resolve({ outcome: 'opened' }), choose },
      };
      const user = userEvent.setup();
      renderApp('/setup');
      await reachLibraryStep(user);

      await user.click(screen.getByRole('button', { name: 'Browse for the folder' }));
      const dialog = await screen.findByRole('dialog', { name: 'Choose a folder' });
      expect(await within(dialog).findByRole('button', { name: 'Home' })).toBeInTheDocument();
    });
  });
});
