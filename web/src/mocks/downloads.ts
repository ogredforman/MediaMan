import { http, HttpResponse } from 'msw';
import type {
  CreateDownloadRequest,
  Download,
  NetworkInterface,
  TorrentSettings,
  VpnSettings,
  VpnSettingsRequest,
  VpnStatus,
} from '../api/mediaman.schemas';
import { mockReleaseName } from './releases';
import { mockAccount, mockSettings } from './settings';

const problem = (body: Record<string, unknown> & { status: number }) =>
  HttpResponse.json(body, { status: body.status, headers: { 'Content-Type': 'application/problem+json' } });

const downloadId = (n: number) => `01920000-0000-7000-8000-${String(700 + n).padStart(12, '0')}`;
const hashOf = (n: number) => n.toString(16).padStart(40, '0');
const gb = 1024 ** 3;

function download(n: number, overrides: Partial<Download>): Download {
  return {
    id: downloadId(n),
    infoHash: hashOf(n),
    name: `Download ${String(n)}`,
    state: 'downloading',
    progress: 0,
    totalBytes: 0,
    downloadedBytes: 0,
    downloadRateBytesPerSecond: 0,
    uploadRateBytesPerSecond: 0,
    peers: 0,
    seeds: 0,
    ratio: 0,
    requestedBy: mockAccount.id,
    awaitingLibrary: false,
    files: [],
    ...overrides,
  };
}

/**
 * The downloads after every `reset`, newest first: one downloading, one seeding, one completed. The downloading and
 * completed ones sit in the data folder, awaiting a library.
 */
export const mockDownloadList: Download[] = [
  download(1, {
    name: 'Dune.2021.2160p.WEB-DL',
    awaitingLibrary: true,
    progress: 0.42,
    totalBytes: 20 * gb,
    downloadedBytes: 8.4 * gb,
    downloadRateBytesPerSecond: 5 * 1024 ** 2,
    uploadRateBytesPerSecond: 200 * 1024,
    peers: 12,
    seeds: 30,
    etaSeconds: 2340,
    files: [{ index: 0, path: 'Dune.2021.2160p.WEB-DL.mkv', sizeBytes: 20 * gb, progress: 0.42, priority: 'normal', dangerous: false }],
  }),
  download(2, {
    name: 'The.Office.S01.1080p.BluRay',
    state: 'seeding',
    progress: 1,
    totalBytes: 6 * gb,
    downloadedBytes: 6 * gb,
    uploadRateBytesPerSecond: 64 * 1024,
    peers: 3,
    ratio: 0.6,
  }),
  download(3, { name: 'Arrival.2016.1080p.WEB-DL', awaitingLibrary: true, state: 'completed', progress: 1, totalBytes: 4 * gb, downloadedBytes: 4 * gb, ratio: 1 }),
];

/** The adapters `GET /settings/vpn/interfaces` lists: a connected VPN first. */
export const mockInterfaces: NetworkInterface[] = [
  { id: 'mullvad', name: 'Mullvad WireGuard', isUp: true, addresses: ['fe80::1%3', '10.64.12.7'], likelyVpn: true },
  { id: 'ethernet', name: 'Ethernet', isUp: true, addresses: ['192.168.1.20'], likelyVpn: false },
  { id: 'wifi', name: 'Wi-Fi', isUp: false, addresses: [], likelyVpn: false },
];

const defaultVpnSettings: VpnSettings = {
  mode: 'interface',
  interfaceId: 'mullvad',
  socksPasswordSet: false,
  leakCheckIntervalSeconds: 300,
  leakCheckUrl: 'https://api.ipify.org',
};
const defaultLimits: TorrentSettings = { seedRatioLimit: 2, seedTimeLimitHours: 168 };

const lacksSettings = () => !mockSettings.account.permissions.includes('settings.manage');
const forbidden = (detail = "Your account doesn't have the 'settings.manage' permission this needs.") =>
  problem({ title: "You don't have access to this.", status: 403, code: 'auth.forbidden', detail, action: 'Ask the server owner.' });

/**
 * Downloads and the VPN gate as the server keeps them: `GET`/`POST /downloads`, `DELETE /downloads/{id}` and
 * `GET /vpn/status` (healthy until `setVpn`). Adding needs an open gate and refuses a torrent already added.
 * Settings → Torrents and VPN with the server's rules: `/settings/vpn` (the interface must be listed, SOCKS5 needs a
 * host and port, the password is write-only; saving makes the gate `checking`), the Superadmin's opt-out
 * (`unprotected`), `mockInterfaces`, `/settings/torrents` and `POST /vpn/leak-check`.
 * `reset` restores `mockDownloadList`, a healthy gate on `mockInterfaces[0]` and the default limits.
 */
export function createDownloadsStore() {
  let downloads: Download[] = [];
  let vpn: VpnStatus = { state: 'healthy', mode: 'interface' };
  let next = 100;
  let vpnSettings: VpnSettings & { socksPassword?: string } = defaultVpnSettings;
  let limits: TorrentSettings = defaultLimits;

  const reset = () => {
    downloads = [...mockDownloadList];
    vpn = { state: 'healthy', mode: 'interface', checkedAt: '2026-10-06T12:00:00Z' };
    next = 100;
    vpnSettings = defaultVpnSettings;
    limits = defaultLimits;
  };
  const publicVpnSettings = (): VpnSettings => {
    const { socksPassword, ...shown } = vpnSettings;
    return { ...shown, socksPasswordSet: (socksPassword ?? '') !== '' };
  };
  reset();

  const handlers = [
    http.get('*/vpn/status', () => HttpResponse.json(vpn)),
    http.post('*/vpn/leak-check', () => (lacksSettings() ? forbidden() : HttpResponse.json(vpn, { status: 202 }))),
    http.get('*/settings/vpn/interfaces', () => (lacksSettings() ? forbidden() : HttpResponse.json(mockInterfaces))),
    http.get('*/settings/vpn', () => (lacksSettings() ? forbidden() : HttpResponse.json(publicVpnSettings()))),
    http.delete('*/vpn/exposed-addresses', () => {
      if (!mockSettings.account.isSuperadmin) return forbidden('Only the Superadmin can do this.');
      const before = vpn;
      if (vpn.mode !== undefined) vpn = { state: 'checking', mode: vpn.mode };
      return HttpResponse.json(before, { status: 202 });
    }),
    http.put('*/settings/vpn/opt-out', () => {
      if (!mockSettings.account.isSuperadmin) return forbidden('Only the Superadmin can do this.');
      vpnSettings = { ...vpnSettings, mode: 'noneAccepted' };
      vpn = { state: 'unprotected', mode: 'noneAccepted' };
      return HttpResponse.json(publicVpnSettings());
    }),
    http.put('*/settings/vpn', async ({ request }) => {
      if (lacksSettings()) return forbidden();
      const body = (await request.json()) as VpnSettingsRequest;
      const errors: Record<string, string[]> = {};
      if (body.mode === 'interface' && !mockInterfaces.some((adapter) => adapter.id === body.interfaceId)) {
        errors.interfaceId = ['Choose one of the network adapters this server has now. Connect the VPN first.'];
      }
      if (body.mode === 'socks5') {
        if ((body.socksHost ?? '') === '') errors.socksHost = ['Enter the proxy host.'];
        if (body.socksPort === undefined) errors.socksPort = ['Enter the proxy port, from 1 to 65535.'];
      }
      const interval = body.leakCheckIntervalSeconds;
      if (interval !== undefined && !(Number.isInteger(interval) && interval >= 60 && interval <= 86400)) {
        errors.leakCheckIntervalSeconds = ['Check for leaks every 60 seconds to every 24 hours (86400 seconds).'];
      }
      if (body.leakCheckUrl !== undefined && body.leakCheckUrl !== '' && !/^https?:\/\/[^\s/]+/.test(body.leakCheckUrl)) {
        errors.leakCheckUrl = ['Enter a full http or https address, or leave it empty to use https://api.ipify.org.'];
      }
      if (Object.keys(errors).length > 0) {
        return problem({ title: 'Check the VPN settings.', status: 400, code: 'bad_request', action: 'Fix the marked fields, then save.', errors });
      }
      vpnSettings =
        body.mode === 'interface'
          ? { ...vpnSettings, mode: 'interface', interfaceId: body.interfaceId }
          : {
              ...vpnSettings,
              mode: 'socks5',
              socksHost: body.socksHost,
              socksPort: body.socksPort,
              socksUsername: body.socksUsername === '' ? undefined : body.socksUsername,
              socksPassword: body.socksPassword ?? vpnSettings.socksPassword,
            };
      vpnSettings = {
        ...vpnSettings,
        leakCheckIntervalSeconds: interval ?? vpnSettings.leakCheckIntervalSeconds,
        leakCheckUrl:
          body.leakCheckUrl === undefined ? vpnSettings.leakCheckUrl : body.leakCheckUrl === '' ? 'https://api.ipify.org' : body.leakCheckUrl,
      };
      vpn = { state: 'checking', mode: body.mode };
      return HttpResponse.json(publicVpnSettings());
    }),
    http.get('*/settings/torrents', () => (lacksSettings() ? forbidden() : HttpResponse.json(limits))),
    http.put('*/settings/torrents', async ({ request }) => {
      if (lacksSettings()) return forbidden();
      const body = (await request.json()) as TorrentSettings;
      if (body.seedRatioLimit !== undefined && body.seedRatioLimit > 1000) {
        return problem({
          title: 'Check the limits.',
          status: 400,
          code: 'bad_request',
          action: 'Fix the marked fields, then save.',
          errors: { seedRatioLimit: ['Enter a ratio of at most 1000.'] },
        });
      }
      limits = body;
      return HttpResponse.json(limits);
    }),
    http.get('*/downloads', () => HttpResponse.json({ items: downloads })),
    http.post('*/downloads', async ({ request }) => {
      const body = (await request.json()) as CreateDownloadRequest;
      const releaseName = body.releaseId === undefined ? undefined : mockReleaseName(body.releaseId);
      if ([body.magnet, body.torrentFile, body.releaseId].filter((v) => v !== undefined).length !== 1) {
        return problem({
          title: 'Add a magnet link or a .torrent file.',
          status: 400,
          code: 'bad_request',
          action: 'Paste a magnet link, or choose a .torrent file.',
          errors: { magnet: ['Send exactly one of a magnet link and a .torrent file.'] },
        });
      }
      if (body.releaseId !== undefined && releaseName === undefined) {
        return problem({
          title: 'That search result has expired.',
          status: 404,
          code: 'releases.not_found',
          action: 'Search again, then choose the release.',
        });
      }
      const hash = body.magnet === undefined ? hashOf(next) : /urn:btih:([0-9a-f]{40})/i.exec(body.magnet)?.[1]?.toLowerCase();
      if (hash === undefined) {
        return problem({
          title: "That isn't a torrent.",
          status: 400,
          code: 'downloads.invalid_source',
          detail: 'The magnet link has no BitTorrent info hash.',
          action: 'Copy the whole magnet link, starting with magnet:?xt=urn:btih:, and try again.',
        });
      }
      if (vpn.state !== 'healthy' && vpn.state !== 'unprotected') {
        return problem({
          title: "Torrents can't start yet.",
          status: 409,
          code: 'downloads.vpn_not_ready',
          detail: "The VPN path isn't ready, so the torrent engine isn't running.",
          action: 'Check the VPN in Settings → Torrents and VPN, then try again.',
        });
      }
      if (downloads.some((d) => d.infoHash === hash)) {
        return problem({
          title: 'This torrent is already downloading.',
          status: 409,
          code: 'downloads.duplicate',
          action: 'Find it in the list below.',
        });
      }
      const added = download(next++, {
        infoHash: hash,
        name: releaseName ?? (body.magnet === undefined ? 'Uploaded torrent' : 'Magnet link'),
        state: body.magnet === undefined ? 'queued' : 'fetchingMetadata',
        targetTitleId: body.targetTitleId,
      });
      downloads = [added, ...downloads];
      return HttpResponse.json(added, { status: 201 });
    }),
    http.post('*/libraries/:libraryId/adopt-downloads', () => {
      const fresh = downloads.filter((d) => d.awaitingLibrary).length;
      downloads = downloads.map((d) => ({ ...d, awaitingLibrary: false }));
      return HttpResponse.json({ adopted: fresh });
    }),
    http.delete('*/downloads/:downloadId', ({ params }) => {
      const before = downloads.length;
      downloads = downloads.filter((d) => d.id !== params.downloadId);
      if (downloads.length === before) {
        return problem({
          title: 'Download not found.',
          status: 404,
          code: 'downloads.not_found',
          detail: "The download isn't there any more.",
          action: 'Reload the page.',
        });
      }
      return new HttpResponse(null, { status: 204 });
    }),
  ];

  return {
    handlers,
    reset,
    setVpn(status: VpnStatus) {
      vpn = status;
    },
  };
}

export const mockDownloads = createDownloadsStore();
