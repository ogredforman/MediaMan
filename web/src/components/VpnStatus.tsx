import { useGetVpnStatus } from '../api/mediaman';
import type { VpnStatus, VpnStatusReason, VpnStatusState } from '../api/mediaman.schemas';

const labels: Record<VpnStatusState, string> = {
  healthy: 'VPN protected',
  checking: 'Checking VPN…',
  blocked: 'VPN down: torrents paused',
  unconfigured: 'VPN not set up',
  unprotected: 'No VPN',
};

const reasons: Record<VpnStatusReason, string> = {
  interface: 'The VPN connection is missing or down.',
  leak: 'Torrent traffic was leaving outside the VPN.',
  probe: "MediaMan couldn't check the address torrents leave from.",
  engine: "The torrent engine couldn't start on the VPN.",
};

const dotClass: Record<VpnStatusState, string> = {
  healthy: 'bg-avatar-green',
  checking: 'bg-avatar-amber',
  blocked: 'bg-danger',
  unconfigured: 'bg-fg-muted',
  unprotected: 'bg-avatar-amber',
};

/** The VPN gate's state in the shell header, for every signed-in user (SPEC §7.8, §11 Downloads). */
export function VpnBadge() {
  const state = useGetVpnStatus().data?.state;
  if (state === undefined) return null;
  return (
    <span role="status" className="flex items-center gap-2 whitespace-nowrap rounded-card bg-bg px-3 py-1 text-sm text-fg-muted">
      <span aria-hidden="true" className={`size-2 rounded-full ${dotClass[state]}`} />
      {labels[state]}
    </span>
  );
}

/** Persistent while the gate is blocked: every torrent is paused until the VPN path is healthy again (SPEC §7.8 step 5). */
export function VpnBanner() {
  const status: VpnStatus | undefined = useGetVpnStatus().data;
  if (status?.state !== 'blocked') return null;
  return (
    <div role="alert" className="bg-danger px-8 py-2 text-fg">
      <strong>Torrents are paused: the VPN isn't protecting them.</strong>{' '}
      {status.reason === undefined ? '' : `${reasons[status.reason]} `}
      Check that your VPN is connected. Torrents resume on their own once it's back.
    </div>
  );
}
