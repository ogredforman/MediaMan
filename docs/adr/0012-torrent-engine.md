# 0012. Torrent engine: MonoTorrent in-process, with every network factory replaced

- **Status:** Accepted
- **Date:** 2026-11-01
- **PLAN task:** 3.1

## Context

SPEC §10.1 assumed MonoTorrent behind `ITorrentEngine`, with a qBittorrent-nox sidecar over its Web API as the
fallback. SPEC §13 left that open until a test build checked MonoTorrent against the requirements. All traffic
(peers, trackers, DHT) must stay on one bound interface or go through a SOCKS5 proxy (SPEC §5, §7.8). Magnet
links must work. Hundreds of seeding torrents must fit in modest CPU and memory. Throughput must be comparable
to qBittorrent.

The trial harness is `tools/torrent-trial/`. It's outside `MediaMan.sln`, so `npm test`, CI and lint never run
it. `run --bind <ip> | --socks host:port` downloads with every socket on the path. Every 2 s it audits the OS
connection and listener tables for peer connections or listeners off the path. It also counts every
connection made through our own factories. `seed --count N` seeds N synthetic torrents on loopback.

The trial ran on Windows 11 with Mullvad over WireGuard (full tunnel),
MonoTorrent 3.0.2 (the latest), and the Ubuntu 26.04.1 desktop ISO (6.2 GB, about 560 seeders).

## Results

| Check | Result |
|---|---|
| Bind mode, full ISO from a magnet | Metadata in 4 s, 6.2 GB in 1:39, 63 MiB/s average, 154 MiB/s peak, 0 leak findings |
| SOCKS5 mode (Mullvad's in-tunnel `10.64.0.1:1080`), full ISO from a .torrent | 6.2 GB in 1:30, 69 MiB/s average, 139 MiB/s peak, 0 leak findings |
| qBittorrent on the same interface, same torrent | About 70 MiB/s average, about 100 MiB/s peak |
| Magnet metadata, 8 one-minute runs after the fixes below | 2–6 s every time; 1.5–2.7 GiB downloaded per minute |
| ipleak.net torrent detection, bind mode | Only the Mullvad exit IP reported |
| Seeding 300 × 1 MiB / 1000 × 256 KiB on loopback | Ready in 0.7 s / 1.1 s; 0–1.3 % of one core; 60 / 71 MiB working set |
| Mullvad disconnected mid-download for 30 s | Peers fell to 0 and nothing moved: fails closed, 0 leak findings. After reconnecting (same tunnel address) the engine did **not** recover; its sockets died with the adapter |

Plain MonoTorrent fails the requirements. These fixes made it pass, and each is now 3.3 work:

1. **Replace every network factory, not just the socket connector.** `Factories.Default`'s peer-connection and
   HTTP-tracker creators capture their own defaults, so registering only `WithSocketConnectorCreator` let peer
   connections bypass SOCKS5. The audit caught it. Bind mode on a full-tunnel VPN can't catch this kind of
   bypass, because an unbound socket gets the tunnel address anyway. SOCKS5 mode, or a connection counter, can.
   Replace the `ipv4`/`ipv6` peer-connection, `http`/`https`/`udp` tracker, HTTP client, DHT listener and socket
   connector creators.
2. **Write our own UDP tracker client.** MonoTorrent's `UdpTrackerConnection` opens an unbound `UdpClient`. The
   trial's BEP 15 client, bound to the path, works.
3. **Turn off `SIO_UDP_CONNRESET` on the DHT socket on Windows.** Otherwise an ICMP port-unreachable from one
   dead node stops the DHT receive loop for good. This was the main cause of magnets stalling.
4. **Bootstrap DHT from several routers and keep a node cache.** MonoTorrent 3.0.2 falls back only to
   `router.bittorrent.com`, which didn't answer from the Mullvad exit, and needs 32 healthy nodes before it calls
   DHT ready. `dht.transmissionbt.com` and `dht.libtorrent.org:25401` answered. The trial seeds the engine's
   node cache from them and replaces the fallback list by reflection. The engine (3.3b) does the same: it
   reseeds MonoTorrent's persisted cache from the routers when it holds fewer than 32 nodes, and replaces the
   fallback list with a pinned patch that a test checks against the installed MonoTorrent, until an upstream fix.
5. **Tune it.**
   - 32 half-open connections instead of 8, and a 5 s connect timeout instead of 10 s.
   - Offer plaintext first, which is fine inside the tunnel, instead of RC4 first.
   - Look the torrent up on DHT as soon as DHT is ready, and every 15 s while metadata is missing. Otherwise
     the first lookup is lost and the next one is minutes away.
   - Restart a torrent that holds 5 or more connections for 20 s without metadata.
   - Over SOCKS5, report a listen port to trackers, or they reject the announce.

Not covered:
- uTP: MonoTorrent has no uTP, so there's no uTP traffic to leak. Peers that only speak uTP are unreachable.
- DHT and UDP trackers over SOCKS5, which need UDP ASSOCIATE: in SOCKS5 mode they're off, and peer exchange
  plus HTTP trackers made up for it.
- Tracker host names were resolved by the OS resolver in bind mode until PLAN 3.5.12 (see the addendum below); in
  SOCKS5 mode the proxy resolves them.

## Options considered

1. **MonoTorrent in-process (MIT).**
   - Pros: one process; cross-platform from the same build; every socket is ours to bind and audit; no extra
     binary to ship or local web API to secure. With the fixes above, throughput matches qBittorrent.
   - Cons: we own the fixes above. The project has one main maintainer and slow releases. It has no uTP.
2. **qBittorrent-nox sidecar over its Web API (GPL-2.0+, libtorrent).**
   - Pros: mature DHT, uTP and interface binding.
   - Cons:
     - Another binary per platform, and there's no official macOS nox build.
     - A localhost web API to lock down, and state split across two processes.
     - Interface binding and the kill switch become qBittorrent's behaviour, which we can only observe, not
       audit per socket.

## Decision

Use MonoTorrent 3.0.2 in-process behind `ITorrentEngine`. `MediaMan.Torrents` replaces every network factory,
as listed above. The qBittorrent-nox sidecar stays the fallback if a later MonoTorrent problem can't be fixed
or patched.

## Consequences

- PLAN 3.3 builds the real engine with fixes 1–5. Its integration tests pin a pass-through audit, as the trial
  does: every peer and tracker connection goes through our connectors.
- PLAN 3.4's gate must **restart the engine**, not just resume torrents, when the path comes back. Sockets
  bound to a vanished adapter don't recover, even when the address returns unchanged. The trial didn't try a
  restart, so 3.4 must verify that one brings torrents back.
- Peers that only speak uTP are unreachable, because MonoTorrent has no uTP. The trial still matched
  qBittorrent's speed on a large public swarm; small swarms may feel it more.
- MonoTorrent upgrades must recheck which factories exist. A new creator that opens its own socket would be an
  unbound leak.
- Found in 3.3: MonoTorrent's UDP tracker *server* drops announces with BEP 15's `num_want = -1` and swaps the
  started/stopped event codes. Our client sends `num_want = 200` and BEP 15's codes, and the tests use their own
  BEP 15 tracker rather than MonoTorrent's.
- Found in 3.3: the engine copies its rate limits into the limiter every second tick (1 s), and ticks only while a
  torrent runs, so a newly started engine downloads unthrottled for up to its first second. Harmless on real
  links; the pause test throttles the seeder's upload instead.

## Addendum (PLAN 3.5.12): names over the path

On a split-tunnel VPN the OS resolver sends tracker and DHT router names out the default route. `Network/PathResolver`
now looks them up with a hand-written A query (RFC 1035, about 100 lines, no new dependency) sent from a socket bound to
the VPN address to the VPN adapter's own DNS servers. The VPN gate passes only the IPv4 servers no other up adapter
lists, without loopback (SPEC §7.8 item 7). With none, nothing is looked up, by choice: a failed lookup costs trackers,
a lookup through the OS could leave outside the tunnel. MonoTorrent 3.0.2 looks up `router.bittorrent.com` through
the OS itself when its static bootstrap list is null, so `DhtBootstrap.PrepareAsync` sets it to an empty list before
any lookup, and a patch that no longer applies stops the engine start instead of falling back.

Rejected: DNS-over-HTTPS, because it needs a fixed third-party resolver, an outbound call SPEC §9 doesn't allow.
Linux reports `/etc/resolv.conf` for every adapter, so there no server counts as the VPN's own until a DNS server can
be entered by hand (Parked).

## Addendum (PLAN 3.5.12b): IPv6-only UDP trackers

The VPN gate also passes the VPN adapter's first IPv6 address that isn't link-local or loopback
(`TorrentNetworkConfig.BindAddressV6`). Unique-local addresses count, because VPNs such as Mullvad give one and NAT66 it.
A UDP tracker with an A record is reached over IPv4, the family the leak check covers. Only one without an A record is
looked up by AAAA (same VPN DNS servers, same bound IPv4 socket) and announced to from the IPv6 address, and its BEP 15
reply is read as 18-byte IPv6 peers, which `BoundConnector` reaches from the same address. The leak check stays IPv4:
a socket bound to the adapter's own address leaves only through that adapter, the same guarantee the IPv4 path rests on.
Without an IPv6 address on the adapter, nothing IPv6 is contacted. HTTP trackers and DHT stay IPv4.
