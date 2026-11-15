import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { describe, expect, it } from 'vitest';
import { getGetVpnStatusQueryKey } from '../api/mediaman';
import { Permission, type NetworkInterface, type TorrentSettings, type VpnSettingsRequest } from '../api/mediaman.schemas';
import { mockDownloads } from '../mocks/downloads';
import { server } from '../mocks/node';
import { vpnReasons } from '../lib/vpnLabels';
import { mockSettings } from '../mocks/settings';
import { renderApp } from '../test/renderApp';

const vpnForm = () => screen.findByRole('form', { name: 'VPN path' });
const limitsForm = () => screen.findByRole('form', { name: 'Speed and seeding limits' });

function record<T>(method: 'put' | 'post', path: string) {
  const sent: T[] = [];
  server.use(
    http[method](path, async ({ request }) => {
      const body = await request.clone().text();
      sent.push((body === '' ? undefined : JSON.parse(body)) as T);
      return undefined; // On to the store's handler.
    }),
  );
  return sent;
}

describe('Settings → Torrents and VPN', () => {
  it('opens from the Settings nav and shows the gate with its last check', async () => {
    const user = userEvent.setup();
    renderApp('/settings');
    await user.click(await screen.findByRole('link', { name: 'Torrents and VPN' }));

    expect(await screen.findByRole('heading', { name: 'Torrents and VPN' })).toBeInTheDocument();
    const status = screen.getByRole('group', { name: 'VPN status' });
    expect(await within(status).findByText('VPN protected')).toBeInTheDocument();
    expect(within(status).getByText(/Last leak check passed/)).toBeInTheDocument();
    expect(await within(await vpnForm()).findByLabelText('Network interface')).toHaveValue('mullvad');
    // Only adapters with an IPv4 address are offered, named by it.
    const form = await vpnForm();
    expect(within(form).getAllByRole('option').map((option) => option.textContent)).toEqual([
      'Choose an adapter',
      'Mullvad WireGuard (10.64.12.7)',
      'Ethernet (192.168.1.20)',
    ]);
  });

  it('runs the leak check on demand', async () => {
    const sent = record<undefined>('post', '*/vpn/leak-check');
    const user = userEvent.setup();
    const { queryClient } = renderApp('/settings/torrents');

    await user.click(await screen.findByRole('button', { name: 'Run the leak check now' }));
    const note = 'Checking now. The result shows here within a few seconds.';
    expect(await screen.findByText(note)).toBeInTheDocument();
    expect(sent).toHaveLength(1);

    // The next `vpn.status` (here the same state again) carries the result and ends the note.
    act(() => {
      const key = getGetVpnStatusQueryKey();
      queryClient.setQueryData(key, queryClient.getQueryData(key), { updatedAt: Date.now() + 1000 });
    });
    await waitFor(() => {
      expect(screen.queryByText(note)).not.toBeInTheDocument();
    });
  });

  it('offers no leak check while no VPN path is set', async () => {
    mockDownloads.setVpn({ state: 'unconfigured' });
    renderApp('/settings/torrents');

    expect(await screen.findByText('Torrents stay off until you save a VPN path below.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Run the leak check now' })).not.toBeInTheDocument();
  });

  it('saves a SOCKS5 proxy, keeps field errors on their fields and never sends an empty password', async () => {
    const sent = record<VpnSettingsRequest>('put', '*/settings/vpn');
    const user = userEvent.setup();
    renderApp('/settings/torrents');
    const form = await vpnForm();

    await user.click(await within(form).findByRole('radio', { name: /SOCKS5 proxy/ }));
    await user.type(within(form).getByLabelText('Proxy host'), 'socks.vpn.example');
    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));
    expect(await within(form).findByText('Enter the proxy port, from 1 to 65535.')).toBeInTheDocument();

    await user.type(within(form).getByLabelText('Proxy port'), '1080');
    await user.type(within(form).getByLabelText('Username (optional)'), 'me');
    await user.type(within(form).getByLabelText('Password (optional)'), 'hunter22');
    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));

    expect(await within(form).findByText(/Saved\. MediaMan checks the VPN within a few seconds/)).toBeInTheDocument();
    expect(sent.at(-1)).toEqual({
      mode: 'socks5',
      socksHost: 'socks.vpn.example',
      socksPort: 1080,
      socksUsername: 'me',
      socksPassword: 'hunter22',
    });
    expect(within(form).getByLabelText('Password (optional)')).toHaveValue('');
    expect(within(form).getByText('A password is saved. Leave this empty to keep it.')).toBeInTheDocument();
    expect(await screen.findByText('Checking VPN…', { selector: 'p' })).toBeInTheDocument();

    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));
    await waitFor(() => { expect(sent).toHaveLength(3); });
    expect(sent.at(-1)).not.toHaveProperty('socksPassword');
  });

  it('saves the leak-check interval and address, with an empty address restoring the default', async () => {
    const sent = record<VpnSettingsRequest>('put', '*/settings/vpn');
    const user = userEvent.setup();
    renderApp('/settings/torrents');
    const form = await vpnForm();
    const interval = within(form).getByLabelText('Check every (seconds)');
    const address = within(form).getByLabelText('Leak-check address');
    expect(interval).toHaveValue(300);
    expect(address).toHaveValue('https://api.ipify.org');

    await user.clear(interval);
    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));
    expect(await within(form).findByText('Enter how often to check, in seconds')).toBeInTheDocument();
    expect(sent).toHaveLength(0);

    await user.type(interval, '30');
    expect(within(form).queryByText('Enter how often to check, in seconds')).not.toBeInTheDocument();
    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));
    expect(await within(form).findByText(/Check for leaks every 60 seconds/)).toBeInTheDocument();

    await user.clear(interval);
    await user.type(interval, '900');
    await user.clear(address);
    await user.type(address, 'https://ip.example/plain');
    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));
    expect(await within(form).findByText(/Saved\./)).toBeInTheDocument();
    expect(sent.at(-1)).toEqual({
      mode: 'interface',
      interfaceId: 'mullvad',
      leakCheckIntervalSeconds: 900,
      leakCheckUrl: 'https://ip.example/plain',
    });

    await user.clear(address);
    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));
    await waitFor(() => { expect(sent).toHaveLength(3); });
    // Unchanged fields stay out; the emptied address asks for the default back.
    expect(sent.at(-1)).toEqual({ mode: 'interface', interfaceId: 'mullvad', leakCheckUrl: '' });
    await waitFor(() => { expect(address).toHaveValue('https://api.ipify.org'); });
  });

  it('clears the saved SOCKS5 password when asked', async () => {
    const sent = record<VpnSettingsRequest>('put', '*/settings/vpn');
    const user = userEvent.setup();
    renderApp('/settings/torrents');
    const form = await vpnForm();

    await user.click(await within(form).findByRole('radio', { name: /SOCKS5 proxy/ }));
    expect(within(form).queryByLabelText('Clear the saved password when I save')).not.toBeInTheDocument();
    await user.type(within(form).getByLabelText('Proxy host'), 'socks.vpn.example');
    await user.type(within(form).getByLabelText('Proxy port'), '1080');
    await user.type(within(form).getByLabelText('Password (optional)'), 'hunter22');
    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));
    expect(await within(form).findByText('A password is saved. Leave this empty to keep it.')).toBeInTheDocument();

    await user.click(within(form).getByLabelText('Clear the saved password when I save'));
    expect(within(form).getByLabelText('Password (optional)')).toBeDisabled();
    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));
    await waitFor(() => { expect(sent).toHaveLength(2); });
    expect(sent.at(-1)).toHaveProperty('socksPassword', '');
    await waitFor(() => {
      expect(within(form).queryByText('A password is saved. Leave this empty to keep it.')).not.toBeInTheDocument();
    });
    expect(within(form).queryByLabelText('Clear the saved password when I save')).not.toBeInTheDocument();
  });

  describe('Detect my VPN', () => {
    const ethernet: NetworkInterface = { id: 'ethernet', name: 'Ethernet', isUp: true, addresses: ['192.168.1.20'], likelyVpn: false };
    const proton: NetworkInterface = { id: 'proton', name: 'Ethernet 4', isUp: true, addresses: ['10.2.0.2'], likelyVpn: false };
    const mullvad: NetworkInterface = { id: 'mullvad', name: 'Mullvad WireGuard', isUp: true, addresses: ['10.64.12.7'], likelyVpn: true };
    const wait = { timeout: 4000 }; // A few of VpnPathForm's 1 s detect polls.

    /** Serves `list()` on every request, counting them. */
    function adapters(list: () => NetworkInterface[]) {
      const served = { count: 0 };
      server.use(
        http.get('*/settings/vpn/interfaces', () => {
          served.count += 1;
          return HttpResponse.json(list());
        }),
        http.get('*/settings/vpn', () =>
          HttpResponse.json({ socksPasswordSet: false, leakCheckIntervalSeconds: 300, leakCheckUrl: 'https://api.ipify.org' }),
        ),
      );
      return served;
    }

    it('picks the adapter that appears when the VPN connects, whatever its name', async () => {
      let list = [ethernet];
      adapters(() => list);
      const user = userEvent.setup();
      renderApp('/settings/torrents');
      const form = await vpnForm();

      await user.click(await within(form).findByRole('button', { name: 'Detect my VPN' }));
      expect(within(form).getByText(/Turn your VPN on now/)).toBeInTheDocument();
      list = [ethernet, proton];

      expect(await within(form).findByText('Found Ethernet 4. Save the VPN path to use it.', {}, wait)).toBeInTheDocument();
      expect(within(form).getByRole('combobox', { name: 'Network interface' })).toHaveValue('proton');
      expect(within(form).queryByText(/Turn your VPN on now/)).not.toBeInTheDocument();
    });

    it('picks an already connected VPN that is turned off and on again', async () => {
      let list = [ethernet, mullvad];
      const served = adapters(() => list);
      const user = userEvent.setup();
      renderApp('/settings/torrents');
      const form = await vpnForm();

      await user.click(await within(form).findByRole('button', { name: 'Detect my VPN' }));
      list = [ethernet];
      const seen = served.count;
      await waitFor(() => { expect(served.count).toBeGreaterThan(seen); }, wait);
      // Let the poll's answer render before the VPN comes back.
      await waitFor(() => { expect(within(form).queryByRole('button', { name: 'Use Mullvad WireGuard' })).not.toBeInTheDocument(); }, wait);
      list = [ethernet, mullvad];

      expect(await within(form).findByText('Found Mullvad WireGuard. Save the VPN path to use it.', {}, wait)).toBeInTheDocument();
      expect(within(form).getByRole('combobox', { name: 'Network interface' })).toHaveValue('mullvad');
    });

    it('ignores an adapter that is down, even with an address, and hides the refresh button while polling', async () => {
      let list = [ethernet];
      const served = adapters(() => list);
      const user = userEvent.setup();
      renderApp('/settings/torrents');
      const form = await vpnForm();

      await user.click(await within(form).findByRole('button', { name: 'Detect my VPN' }));
      expect(within(form).queryByRole('button', { name: 'Refresh the list' })).not.toBeInTheDocument();
      list = [ethernet, { ...proton, isUp: false }];
      const seen = served.count;
      await waitFor(() => { expect(served.count).toBeGreaterThan(seen + 1); }, wait);
      expect(within(form).queryByText(/^Found /)).not.toBeInTheDocument();
      list = [ethernet, proton];

      expect(await within(form).findByText('Found Ethernet 4. Save the VPN path to use it.', {}, wait)).toBeInTheDocument();
      expect(within(form).getByRole('combobox', { name: 'Network interface' })).toHaveValue('proton');
      expect(within(form).getByRole('button', { name: 'Refresh the list' })).toBeInTheDocument();
    });

    it('suggests adapters named like a VPN, and stops when asked', async () => {
      adapters(() => [ethernet, mullvad]);
      const user = userEvent.setup();
      renderApp('/settings/torrents');
      const form = await vpnForm();

      await user.click(await within(form).findByRole('button', { name: 'Detect my VPN' }));
      expect(within(form).queryByRole('button', { name: 'Use Ethernet' })).not.toBeInTheDocument();
      await user.click(within(form).getByRole('button', { name: 'Use Mullvad WireGuard' }));
      expect(within(form).getByRole('combobox', { name: 'Network interface' })).toHaveValue('mullvad');

      await user.click(within(form).getByRole('button', { name: 'Detect my VPN' }));
      await user.click(within(form).getByRole('button', { name: 'Stop detecting' }));
      expect(within(form).queryByText(/Turn your VPN on now/)).not.toBeInTheDocument();
      expect(within(form).getByRole('combobox', { name: 'Network interface' })).toHaveValue('mullvad');
    });
  });

  it('refuses an adapter the server no longer lists, on its field', async () => {
    server.use(
      http.get('*/settings/vpn', () =>
        HttpResponse.json({
          mode: 'interface',
          interfaceId: 'gone',
          socksPasswordSet: false,
          leakCheckIntervalSeconds: 300,
          leakCheckUrl: 'https://api.ipify.org',
        }),
      ),
    );
    const user = userEvent.setup();
    renderApp('/settings/torrents');
    const form = await vpnForm();

    // Gone from the list and saved before names were, so there's no name; a raw adapter id means nothing to people.
    expect(await within(form).findByRole('option', { name: 'Your saved adapter (not connected now)' })).toBeInTheDocument();
    await user.click(within(form).getByRole('button', { name: 'Save VPN path' }));
    expect(await within(form).findByText(/Choose one of the network adapters this server has now/)).toBeInTheDocument();
  });

  it('names a saved adapter the server no longer lists by the name saved with it', async () => {
    server.use(
      http.get('*/settings/vpn', () =>
        HttpResponse.json({
          mode: 'interface',
          interfaceId: 'gone',
          interfaceName: 'Mullvad WireGuard',
          socksPasswordSet: false,
          leakCheckIntervalSeconds: 300,
          leakCheckUrl: 'https://api.ipify.org',
        }),
      ),
    );
    renderApp('/settings/torrents');
    const form = await vpnForm();

    expect(await within(form).findByRole('option', { name: 'Mullvad WireGuard (not connected now)' })).toBeInTheDocument();
  });

  it('names a saved adapter the server lists but that has no IPv4 address now', async () => {
    server.use(
      http.get('*/settings/vpn', () =>
        HttpResponse.json({
          mode: 'interface',
          interfaceId: 'wifi',
          socksPasswordSet: false,
          leakCheckIntervalSeconds: 300,
          leakCheckUrl: 'https://api.ipify.org',
        }),
      ),
    );
    renderApp('/settings/torrents');

    expect(await within(await vpnForm()).findByRole('option', { name: 'Wi-Fi (not connected now)' })).toBeInTheDocument();
  });

  it('saves speed and seeding limits, with an empty field meaning no limit', async () => {
    const sent = record<TorrentSettings>('put', '*/settings/torrents');
    const user = userEvent.setup();
    renderApp('/settings/torrents');
    const form = await limitsForm();

    expect(await within(form).findByLabelText('Stop seeding at ratio')).toHaveValue('2');
    expect(within(form).getByLabelText('Stop seeding after (hours)')).toHaveValue('168');
    await user.type(within(form).getByLabelText('Download limit (MB/s)'), 'fast');
    await user.click(within(form).getByRole('button', { name: 'Save limits' }));
    expect(await within(form).findAllByText('Enter a speed above 0 MB/s, or leave it empty for no limit.')).toHaveLength(1);
    expect(sent).toHaveLength(0);

    await user.clear(within(form).getByLabelText('Download limit (MB/s)'));
    await user.type(within(form).getByLabelText('Download limit (MB/s)'), '2.5');
    await user.clear(within(form).getByLabelText('Stop seeding after (hours)'));
    await user.click(within(form).getByRole('button', { name: 'Save limits' }));

    expect(await within(form).findByText('Saved. Speed limits apply now.')).toBeInTheDocument();
    expect(sent).toEqual([{ downloadLimitBytesPerSecond: 2_500_000, seedRatioLimit: 2 }]);
  });

  it('lets the Superadmin opt out only after a plain warning, with the safe answer focused', async () => {
    const sent = record<undefined>('put', '*/settings/vpn/opt-out');
    const user = userEvent.setup();
    renderApp('/settings/torrents');

    await user.click(await screen.findByRole('button', { name: 'Run torrents without a VPN…' }));
    const dialog = screen.getByRole('alertdialog', { name: 'Run torrents without a VPN?' });
    expect(dialog).toHaveAccessibleDescription(/will see your real IP address/);
    expect(within(dialog).getByRole('button', { name: 'Keep the VPN required' })).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument();
    expect(sent).toHaveLength(0);

    await user.click(screen.getByRole('button', { name: 'Run torrents without a VPN…' }));
    await user.click(screen.getByRole('button', { name: 'Run without a VPN' }));
    expect(await screen.findByRole('heading', { name: 'Running without a VPN' })).toBeInTheDocument();
    expect(await screen.findByText('No VPN', { selector: 'p' })).toBeInTheDocument();
    expect(sent).toHaveLength(1);
  });

  it('lets the Superadmin forget the seen addresses behind a leak block after a warning, and checks again', async () => {
    mockDownloads.setVpn({ state: 'blocked', reason: 'leak', mode: 'interface' });
    let sent = 0;
    server.use(
      http.delete('*/vpn/exposed-addresses', () => {
        sent += 1;
        return undefined; // On to the store's handler.
      }),
    );
    const user = userEvent.setup();
    renderApp('/settings/torrents');

    await user.click(await screen.findByRole('button', { name: 'Forget seen addresses…' }));
    const dialog = screen.getByRole('alertdialog', { name: 'Forget the addresses seen outside the VPN?' });
    expect(dialog).toHaveAccessibleDescription(/only if your VPN is connected/);
    expect(within(dialog).getByRole('button', { name: 'Keep them' })).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(sent).toBe(0);

    await user.click(screen.getByRole('button', { name: 'Forget seen addresses…' }));
    await user.click(screen.getByRole('button', { name: 'Forget and check now' }));
    const status = screen.getByRole('group', { name: 'VPN status' });
    await waitFor(() => { expect(within(status).queryByRole('button', { name: 'Forget seen addresses…' })).not.toBeInTheDocument(); });
    expect(sent).toBe(1);
  });

  it("offers forgetting the seen addresses only to the Superadmin", async () => {
    mockDownloads.setVpn({ state: 'blocked', reason: 'leak', mode: 'interface' });
    mockSettings.setPermissions(Object.values(Permission));
    renderApp('/settings/torrents');

    expect(await screen.findByText(vpnReasons.leak)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Forget seen addresses…' })).not.toBeInTheDocument();
  });

  it("hides the opt-out from an account that isn't the Superadmin, even with every permission", async () => {
    mockSettings.setPermissions(Object.values(Permission));
    renderApp('/settings/torrents');

    expect(await screen.findByRole('form', { name: 'Speed and seeding limits' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Run torrents without a VPN…' })).not.toBeInTheDocument();
  });
});
