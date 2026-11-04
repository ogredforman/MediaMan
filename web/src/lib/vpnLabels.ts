import type { VpnStatusReason, VpnStatusState } from '../api/mediaman.schemas';

/** What each VPN gate state and blocked reason means, in the user's words (SPEC §7.8). */
export const vpnLabels: Record<VpnStatusState, string> = {
  healthy: 'VPN protected',
  checking: 'Checking VPN…',
  blocked: 'VPN down: torrents paused',
  unconfigured: 'VPN not set up',
  unprotected: 'No VPN',
};

export const vpnReasons: Record<VpnStatusReason, string> = {
  interface: 'The VPN connection is missing or down.',
  leak: 'Torrent traffic was leaving outside the VPN.',
  probe: "MediaMan couldn't check the address torrents leave from.",
  engine: "The torrent engine couldn't start on the VPN.",
};
