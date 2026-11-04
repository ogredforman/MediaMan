import { screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import type { VpnStatus } from '../api/mediaman.schemas';
import { mockDownloads } from '../mocks/downloads';
import { createEventStream } from '../mocks/handlers';
import { server } from '../mocks/node';
import { renderApp } from '../test/renderApp';

describe('VPN status', () => {
  it.each<[VpnStatus, string]>([
    [{ state: 'healthy', mode: 'interface' }, 'VPN protected'],
    [{ state: 'checking', mode: 'socks5' }, 'Checking VPN…'],
    [{ state: 'unconfigured' }, 'VPN not set up'],
    [{ state: 'unprotected', mode: 'noneAccepted' }, 'No VPN'],
  ])('shows the gate in the shell on every page: %o', async (status, label) => {
    mockDownloads.setVpn(status);
    renderApp('/movies');
    expect(await screen.findByText(label)).toBeInTheDocument();
    expect(screen.queryByText(/Torrents are paused/)).not.toBeInTheDocument();
  });

  it('shows a red banner with the reason while the gate is blocked', async () => {
    mockDownloads.setVpn({ state: 'blocked', reason: 'leak', mode: 'interface' });
    renderApp();

    expect(await screen.findByText('VPN down: torrents paused')).toBeInTheDocument();
    const banner = (await screen.findByText(/Torrents are paused/)).closest('[role="alert"]');
    expect(banner).toHaveTextContent('Torrent traffic was leaving outside the VPN.');
    expect(banner).toHaveTextContent("Torrents resume on their own once it's back.");
  });

  it('follows vpn.status events: the banner comes and goes', async () => {
    const stream = createEventStream();
    server.use(stream.handler);
    renderApp();
    expect(await screen.findByText('VPN protected')).toBeInTheDocument();
    await expect.poll(() => stream.connections).toBe(1);

    stream.send('vpn.status', { state: 'blocked', reason: 'interface', mode: 'interface' });
    expect(await screen.findByText(/The VPN connection is missing or down./)).toBeInTheDocument();

    stream.send('vpn.status', { state: 'healthy', mode: 'interface' });
    expect(await screen.findByText('VPN protected')).toBeInTheDocument();
    expect(screen.queryByText(/Torrents are paused/)).not.toBeInTheDocument();
  });
});
