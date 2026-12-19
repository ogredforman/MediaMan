# MediaMan — System Specification

> **Audience:** the project owner and AI coding agents. Source of truth for *what* the system is
> and *why*. For *how and in what order* to build it, see [`PLAN.md`](./PLAN.md).
>
> **Status:** Pre-prototype

## 1. Summary

MediaMan is a free, self-hosted, all-in-one media server, player, torrent client and torrent search
engine with the look and feel of a modern streaming service. It scans the user's media folders,
identifies every movie and episode, pulls artwork and descriptions, and presents everything as a
Netflix-style library. Users can find titles they don't have yet in the TMDB catalog and download
them with one click through built-in torrent search and a built-in torrent client that is kept
behind a VPN.

It runs either locally on one PC (the desktop app starts its own server) or as a server on another
machine that the desktop app, browsers and phones reach over the LAN or the internet. The same web
UI is used everywhere. On desktop, playback uses MPV for the best codec, HDR and subtitle support.
Elsewhere, the server direct-plays, remuxes or transcodes as each client needs. It is licensed AGPL-3.0.

## 2. Problem statement

- A Netflix-like experience for a personal collection today means running Plex or Jellyfin, Sonarr,
  Radarr, Prowlarr or Jackett, and qBittorrent: five tools, five UIs, five configs.
- Plex puts features behind a paywall and depends on its cloud.
- Torrent search scrapers break constantly as sites change their HTML, domains and bot protection.
- Getting torrent traffic reliably behind a VPN, with no leak when the VPN drops, is fiddly and easy to get wrong.
- Matching downloads to the right show or movie needs manual cleanup in most tools.
- The author's earlier attempts (a VLC plugin, and MediaMan2 in Python/MPV) proved the idea but
  weren't high quality or adaptable enough. This is a clean rewrite with nothing reused.

## 3. Goals

1. Adding a media folder produces a matched, artwork-rich library with no manual tagging. At least
   95% of well-named files match correctly, and everything below the confidence threshold lands in "Needs attention".
2. Any file plays on desktop at high quality (HDR, styled subtitles, any codec), with resume,
   continue-watching and next-episode.
3. A title not in the library can be found in the catalog and downloaded with one click.
   Downloads are identified and imported automatically.
4. Torrent traffic can only use the configured VPN path. If that path drops, torrents pause within
   seconds. Torrenting is off until a VPN is configured or the user explicitly opts out.
5. The same UI works locally, over the LAN, and over the internet, on desktop and in phone browsers.
6. Multiple accounts and profiles, with permission-based roles that admins configure.

## 4. Non-goals (for now)

- Stream-while-downloading. v1 only offers "prioritize first episodes".
- Auto-downloading followed shows or watchlists. Late stage.
- Built-in WireGuard tunnel management.
- Native TV apps, native mobile apps, a 10-foot UI.
- Signed or notarized macOS builds.
- Exposing the server to the internet directly. Remote access is off by default and goes through Tailscale, Cloudflare Tunnel or a reverse proxy (7.12).
- Bundling torrent site definitions in the repo.
- Reusing anything from MediaMan2.

The design must not preclude:
- Streaming while downloading (the torrent engine interface exposes piece priority).
- Automation (search and grab run as services, not UI code).
- TV and native mobile clients (all playback goes through the client-capability negotiation API).
- Swapping the desktop player's embedding per platform (player control sits behind an interface; ADR 0011).

## 5. Product principles

- **It just works.** Defaults are chosen so a new user gets a working library without settings. Matching
  is confident and automatic, and every wrong guess can be fixed in one place with one action.
- **External libraries are read-only.** MediaMan never renames, moves, deletes or writes into an
  external library folder, including sidecar files such as `.nfo`, artwork or subtitles. Only
  managed storage is modified.
- **Torrents never leak.** No torrent traffic (peers, trackers, DHT, PEX, UPnP) leaves except through the
  configured VPN interface or SOCKS5 proxy. When that path is missing or the leak check fails, all
  torrents pause and stay paused until it is restored.
- **Torrenting is opt-in to risk.** The torrent engine does not start until a VPN path is configured or
  the Superadmin explicitly records "run without VPN".
- **Never execute downloads.** MediaMan never executes, opens or auto-runs a downloaded file. Torrents
  containing dangerous extensions (`.exe`, `.msi`, `.bat`, `.cmd`, `.scr`, `.lnk`, `.ps1`, `.vbs`, `.js`,
  `.jar`, `.com`, `.pif`) are flagged in search results and those files are skipped on download.
- **Private until opened.** Running on your own machine needs no security setup. Local mode is reachable only
  from the same PC, and in any mode the server refuses clients outside the local network until the Superadmin
  turns on remote access. Turning it on is one guided flow that configures everything it needs (7.12).
- **One UI everywhere.** The desktop app, browser and remote access use the same web UI and API. Behaviour
  differs only where a platform can't do something, such as MPV playback.
- **Cheapest playback first.** Direct play if the client can decode it, otherwise remux, otherwise
  transcode only the streams that need it.
- **The server enforces permissions.** Every API action checks permissions on the server; the UI hiding
  something is never the only protection.
- **The Superadmin is untouchable.** Exactly one Superadmin exists. It cannot be demoted, deleted,
  disabled or locked out by anyone else. Ownership changes only by explicit transfer from the Superadmin.
- **Feels like a streaming service.** Dark, purple, artwork-first, fast. Every screen should look and feel
  like a streaming service, not a utility: no raw tables where artwork belongs, and UI interactions
  respond within 100 ms.
- **Contracts first.** Components talk only through the OpenAPI contract and the module interfaces in
  10.3. Changing a contract is a deliberate, reviewed change.

## 6. Domain model

### 6.1 Entities

| Entity | Purpose | Key fields |
|---|---|---|
| Library | A set of root folders scanned as one library | id, name, kind (External/Managed), contentType (Movies/Shows/Anime/Mixed), rootPaths[], scanIntervalMinutes, downloadPath? (Managed only: its single root holds the layout, and torrents download and seed here; MediaMan picks it, `<root>/.downloads`, when the library is created, and it never moves), scanStartedAt? (set while a scan runs; still set at startup means it was interrupted and resumes), lastScanFinishedAt? |
| MediaFile | A video file found on disk | id, libraryId, path, sizeBytes, mtime, addedAt (when a scan first found it; Recently Added), probe (container, streams, duration, HDR format), parsed (ParsedRelease), status (Pending/Matched/NeedsAttention/Ignored/Missing), attentionReason (e.g. unreadable), missingSince |
| Title | A movie or show | id, kind (Movie/Show), name, year, overview, genres[], rating, runtime, externalIds (tmdb, imdb, tvdb, anilist), artwork refs |
| Season | A season of a show | id, titleId, number, name, overview, poster |
| Episode | One episode | id, seasonId, number, absoluteNumber?, name, overview, airDate, runtime?, still |
| Playable | A movie Title or an Episode: the thing a user watches | id, kind (Movie/Episode), titleId?, episodeId? (exactly one set; ADR 0002) |
| FileLink | Links a MediaFile to the Playables it contains | mediaFileId, playableId, part (for multi-episode files) |
| Artwork | A cached image | id, titleId? / seasonId? / episodeId? (exactly one owner; ADR 0002), type (poster/backdrop/logo/still), url, localPath, dominantColor |
| MatchReview | A low-confidence or failed match awaiting a user | id, mediaFileId, candidates[] (titleRef, score), reason |
| MatchOverride | A user's "Fix match" choice for a path, followed on every rescan instead of a search (7.3) | id, libraryId, path, titleRef, kind, season?, episodes[], absoluteEpisode?, createdAt |
| User | An account | id, username, passwordHash? (none for an account made while passwords were off that hasn't set one, 7.11), roleId, isSuperadmin, totpSecret?, disabled, createdAt, lastQualityFilter? (the chips last used in Get, 7.6) |
| Role | A named bundle of permissions | id, name, permissions[], isPreset |
| Profile | A Netflix-style viewer under an account | id, userId, name, avatar, pinHash?, maxRating?, audioLangPrefs[], subtitleLangPrefs[], subtitlesOnByDefault (false for a new profile) |
| Session | A signed-in device | id, userId, deviceName, refreshTokenHash, createdAt, lastSeenAt, expiresAt, revoked, activeProfileId?, passwordChangeRequired (set at sign-in when the password must be changed, 7.11) |
| Invite | A link to create an account | id, tokenHash, roleId, createdBy, expiresAt, maxUses, uses |
| WatchState | A profile's progress on a Playable | profileId, playableId, positionSeconds, durationSeconds, watched, lastWatchedAt |
| VersionPreference | A profile's preferred version of a Title: the file picked and its quality, which picks the matching version of every other episode and outlives the file (7.4) | profileId, titleId, mediaFileId?, resolution?, hdrFormat?, updatedAt |
| TrackPreference | A profile's audio and subtitle track choice for a Title, carried to every episode of a show (7.4). Tracks are described, not indexed, since indexes differ between files; a language is the ISO 639-1 code when known | profileId, titleId, audioChosen, audioLanguage?, audioTitle?, audioForced, audioExternal, subtitleChoice (none, off, track), subtitleLanguage?, subtitleTitle?, subtitleForced, subtitleExternal, updatedAt |
| Indexer | A configured torrent search source | id, name, type (Cardigann/Torznab), definitionId?, settings, enabled, useFlareSolverr, health |
| IndexerDefinition | An imported Cardigann YAML definition | id, key, version, yaml, sourceUrl |
| ReleaseResult | A search result (transient, cached briefly) | indexerId, title, magnet/torrentUrl, sizeBytes, seeders, leechers, publishDate, parsed (ParsedRelease), dangerousFiles?, quality (derived) |
| QualityFilter | The chip selection on a "Get" | resolution[], dynamicRange[], bitrateTier[], codec[], source[], audio[], language[] |
| SavedQualityProfile | A named QualityFilter | id, userId, name, filter |
| Download | A torrent being downloaded or seeded | id, infoHash, name, state, progress, savePath, targetTitleId? (FK to Title), libraryId? (FK to Library: the Managed library it goes into, absent while it waits in the data folder), requestedBy, seedRatioLimit?, seedTimeLimit? |
| DownloadFile | A file inside a Download | downloadId, path, sizeBytes, priority, skipped, dangerous, importPath, awaitingMove (placed but not hardlinked: moved once seeding ends) |
| DownloadRequest | A user asking for a download | id, userId, titleRef, release, filter, status (Pending/Approved/Denied), decidedBy |
| VpnConfig | The torrent network path | mode (Interface/Socks5/None-Accepted), interfaceId?, interfaceName?, socksHost/Port/creds?, leakCheckIntervalSeconds |
| Setting | Server-wide key/value (including the password policy, the remote access switch and trusted proxies) | key, value |
| IpBan | A client address banned after repeated abuse (7.11) | id, address, reason, strikes, bannedUntil, createdAt |
| AuditEvent | A security-relevant action | id, userId, action, target, at |

### 6.2 Relationships

```
Library 1─* MediaFile
MediaFile *─* Playable              (via FileLink; one file can hold several episodes,
                                     one Playable can have several files = versions)
Title(Show) 1─* Season 1─* Episode
Title 1─* Artwork, Season 1─* Artwork, Episode 1─* Artwork
MediaFile 1─0..1 MatchReview
Library 1─* MatchOverride          (keyed by path, so it outlives the MediaFile row)
Role 1─* User 1─* Profile 1─* WatchState *─1 Playable
User 1─* Session
Role 1─* Invite
Indexer *─0..1 IndexerDefinition
Download 1─* DownloadFile
Download *─0..1 Title               (the target title, if known)
User 1─* DownloadRequest
User 1─* SavedQualityProfile
```

## 7. Core flows

### 7.1 First run

1. The server starts with an empty database and serves the setup wizard. Every other API call returns `423 SetupRequired`.
2. The user creates the Superadmin (username and password) and picks the password policy (7.11): "Require passwords"
   (on by default) and "Strong passwords" (off by default). With passwords off the Superadmin can have none.
3. The user picks a mode. **Local** binds the server to `127.0.0.1` only. **Server** listens on every interface (port 8420 by default) and
   relies on the local-network guard (7.12 step 1), so a changing LAN address needs no reconfiguration.
   Remote access isn't offered here: it starts off, so either mode serves only the local network until it's turned
   on in Settings (7.12).
4. The user adds a first library (path, content type). "Browse…" beside the path picks the folder: a native folder dialog in the desktop app, or in a browser a folder browser over the server's folders (`GET /folders`, which answers before setup). An unreadable path is shown inline and the step can't be completed until it's fixed. Or they choose "Create a folder for me": the first library is then a Managed library in a folder MediaMan creates, `MediaMan/<Movies|Shows|Anime|Media>` in the Videos folder (or `Media/` in the data directory without one), numbered past a name that's taken or already holds files.
5. Optional: configure the VPN path, then import the community indexer definitions in one click (a URL import is in Settings → Indexers). These can be skipped; torrenting stays off.
6. The wizard closes, the first scan starts, and the user lands on Home with scan progress visible.

### 7.2 Library scan and match

1. Enumerate the library's root paths. New, changed (size or mtime) and missing files are detected
   against stored MediaFiles. Non-video files, samples (`sample` in the name and under 300 MB) and
   extras folders (`Extras`, `Featurettes`, `Behind The Scenes`, etc.) are ignored.
2. Probe each new or changed file (`IMediaProbe`): container, streams, duration, HDR format. A file that can't be probed is marked `NeedsAttention` with reason "unreadable".
3. Parse the file name and its parent folders (`ReleaseParser`) into a ParsedRelease: title, year,
   season and episode(s), absolute episode, resolution, source, codec, HDR, audio, group.
4. Search the metadata provider (TMDB, or AniList for anime libraries and anime-detected releases), then
   score the candidates on title similarity, year, kind and episode existence.
5. If the score is at or above the confidence threshold (default 0.85), link the file to the Playable(s)
   and fetch any missing metadata and artwork. Otherwise create a MatchReview with the top candidates.
6. Missing files are marked `Missing`. Their FileLinks are kept for 30 days, so a remounted drive restores them without losing watch state.
   After each scan, Playables with no FileLinks are pruned, then Seasons with no Playables and Titles with neither (Episodes and Artwork go with them), and cached artwork files whose Artwork row is gone are deleted. A Playable watched in the last 90 days is kept, so a library added again gets its watch history back; a Title a Download targets is kept. Only rows and the artwork cache are touched.
7. Provider errors (network, rate limit) retry with backoff. Affected files stay `Pending` and are retried on the next scan, never marked wrong.
8. File watchers trigger incremental scans. Periodic full scans (default every 6 h) cover network shares where file watching is unreliable.

### 7.3 Fix a match

1. The user opens "Needs attention", or "Fix match" on any title.
2. The suggested candidates are shown with posters, and the user can search manually.
3. Choosing a candidate (and for shows, confirming the season and episode mapping) relinks the file. The choice
   is remembered as an override for that path, so rescans keep it.

### 7.4 Play on desktop (MPV)

1. The user presses Play. The client calls `POST /playback/sessions` with its capabilities (`player: mpv`, so it can decode everything).
2. The server picks a version (the profile's preferred version if set, otherwise the highest quality), and returns
   a direct-stream URL, the resume position, and the external subtitle URLs.
3. The desktop app launches MPV via `IPlayer` with the stream URL, start position and subtitles, and the profile's audio and
   subtitle languages (`--alang`/`--slang`; the best-matching non-forced external subtitle is turned on). Subtitles come on only
   when the profile's "Turn on subtitles by default" is set; otherwise MPV starts with `--sid=no` (forced tracks included) and the
   viewer turns one on from the track menu. When the viewer picks an audio or subtitle track, or turns subtitles off, the player records it for the
   profile and title (`PUT /playables/{id}/track-choice`: language, title, forced, external; never a track index). The session
   returns it as `trackChoice`, and the next play of any episode of the show, or of the same movie, picks the matching track
   ahead of the profile's languages and its subtitles setting, falling back to them when no track matches. MPV draws inside the app window (ADR 0011), and the player controls are a React OSD in a transparent overlay window above it.
4. The desktop app reports progress to the server every 10 s and on pause, seek and quit.
5. At 90% or more, the Playable is marked watched. If the next episode exists, an "Up next" countdown (10 s, cancellable) starts it.
   The countdown shows over the final credits: the run of named credits chapters that ends the file. When a post-credits
   scene or preview follows the credits, or no chapter names them, it shows at the end of the file, where MPV holds the
   last frame. The next episode loads into the same player. Without a next episode, or after a cancel, playback ends at the end of the file and the title's page shows again.
6. If MPV fails to start, the UI shows the error with "Open MPV settings". If the stream URL fails, the server is re-queried once before an error is shown.
   While progress reports can't reach the server, the player shows that on screen and what to do.

### 7.5 Play in a browser

1. The client sends its capabilities (supported containers, video and audio codecs, HDR support, maximum bitrate).
2. The server decides: **direct play** if everything is supported, **remux** to HLS (fMP4) if only the container
   is unsupported, **transcode** only the unsupported streams otherwise. HDR is tone-mapped when the client
   lacks HDR, and bitrate is reduced when the client's maximum requires it.
3. The browser plays via HLS. Styled subtitles (ASS) render client-side with JASSUB. Picture subtitles (PGS) are burned in only when selected.
4. A seek beyond the generated segments restarts the transcode at the seek point.

### 7.6 Catalog "Get"

1. The user opens any title from catalog search, including titles not in the library, and presses "Get" (for shows: a whole season, or chosen episodes).
2. The quality chips are pre-filled from the user's last choice or a saved profile.
3. The server searches all enabled indexers in parallel (each with a 15 s timeout), parses the results, discards releases that
   don't match the title, season or episode, and derives quality (bitrate tier = size ÷ runtime against the tier table in 8).
4. Results update live as the chips change. They're ranked by number of chip matches, then seeders. Dangerous releases are flagged in red.
5. With `downloads.create`, choosing a result starts a Download linked to the title. With only
   `downloads.request`, it creates a DownloadRequest for an admin to approve.
6. Indexers that fail are listed as "n sources failed" with the reason, and the remaining results still show.

### 7.7 Download, import, seed

1. The Download starts only if the VPN gate is open (7.8). It goes into the Managed library the user picks; by default the oldest one that fits the title (movies to a Movies or Mixed library, shows to any other), else the oldest. Dangerous files are skipped. For season packs the user may tick "prioritize first episodes".
2. As each file finishes, it is probed and parsed, then linked to the target title if known (else matched as in 7.2), so a season pack's first episode plays while the rest download.
3. Files stay in the managed download folder while seeding. MediaMan puts that folder inside the library's root
   (`.downloads`, never scanned), so no one chooses it and it shares the root's volume. If the download folder and library are on the same volume,
   files are hardlinked into the managed library layout (`Movies/Title (Year)/`, `Shows/Title (Year)/Season NN/`) right away. Otherwise
   they are moved into it once the seeding limits are met.
4. The title appears in the library, and the user is notified in the UI.

### 7.8 VPN gate

1. The torrent engine binds all sockets to the configured interface's address, or routes through SOCKS5.
   "Detect my VPN" (Settings and the setup wizard) picks the interface: the adapter that gains an IPv4 address while the
   user turns the VPN on (or off and on again), with adapters whose name or description looks like a VPN's (WireGuard,
   Wintun, TAP, tun, NordLynx) suggested as a fallback.
2. The engine doesn't start without a VPN path or a Superadmin-recorded opt-out; the opt-out starts it unbound with no
   checks. A path counts as healthy only after a leak check passes.
3. Every 5 s the interface is checked for presence and an IPv4 address. Every `leakCheckIntervalSeconds` (default 300), and
   every 60 s while blocked, the public IP is fetched through the torrent path and through the default route. The leak-check
   endpoint replies with the caller's address as plain text; it is the `vpn.leakCheckUrl` setting, `https://api.ipify.org`
   by default (IPv4-only, so both routes are compared in the same address family).
4. A leak is the torrent path exiting from a known exposed IP: an address seen outside the VPN. The default-route IP is
   learned as exposed whenever it differs from the torrent-path IP (a split tunnel) and whenever it is fetched while the
   interface is missing (the VPN is off); the last 8 are kept. Equal IPs are not a leak: on a full-tunnel VPN both routes
   exit at the VPN. Until an exposed IP is known, binding to the interface (failing closed) is the protection. The
   Superadmin can forget the learned IPs (audited `vpn.exposed_forgotten`), for a VPN exit wrongly learned as exposed;
   the check then runs at once.
5. If the interface is missing, the torrent path leaks, the torrent-path fetch fails, or the engine can't start on the path,
   every torrent pauses at once, a persistent red banner shows, an AuditEvent is logged and `vpn.status` is sent. Both
   fetches failing means the leak-check service is down, and the state is kept.
6. When the path is healthy again, the engine restarts on it (sockets bound to a vanished adapter never recover) and
   torrents resume automatically.
7. Tracker and DHT router host names never go to a resolver outside the torrent path. In interface mode they are looked
   up with DNS queries sent from the bound address to the VPN adapter's own DNS servers: its IPv4 servers that no other
   adapter that's up lists, excluding loopback forwarders. If there is none, nothing is looked up: trackers named by host stay
   offline (their error and the server log say to turn on the VPN app's DNS option) and DHT starts only from its node
   cache. SOCKS5 sends names to the proxy; the opt-out uses the OS resolver. The leak-check endpoint's name isn't
   torrent traffic and is resolved by the OS on both routes.

### 7.9 Download request

1. A user with only `downloads.request` submits a request (7.6).
2. Users with `downloads.approve` see a request badge and the request queue. Approving starts the Download as the approver. Denying records a reason.
3. The requester sees the status on the title page.

### 7.10 Invite and account creation

1. A user with `users.manage` creates an invite (role, expiry, maximum uses). The role can't have more permissions than the inviter has.
2. The invitee opens the link and picks a username and password. A User and a default Profile are created.
3. Expired, used-up or revoked invites fail with a clear message.

### 7.11 Sign in and sessions

1. Username and password (plus TOTP if enabled) return a short-lived access token (15 min) and a rotating refresh token (30 days, sliding).
   The password policy, chosen in setup and changed later in Settings by the Superadmin only, sets what a password must be:
   at least 8 characters, or with "Strong passwords" at least 12 with at least 3 of an uppercase letter, a lowercase
   letter, a digit and a symbol. The server enforces it on every password it sets (setup, invites, changes). With
   "Require passwords" off, the sign-in screen lists the enabled accounts and picking one signs in with no password;
   accounts can then exist without a password, and stored passwords are kept for when they're turned back on.
   Whether a password meets the policy is checked at sign-in, while the plain password is in hand; nothing stores
   whether a password is weak. A sign-in whose password no longer meets the policy, or an account without a password
   while passwords are required, succeeds, but the session can only set a password (and read the account or sign out)
   until it sets one that does; this is how the Superadmin, too, gets back in after the policy changes.
2. Repeated failures are rate-limited per IP and per account (5 failures → 15 min lockout), in every mode. The Superadmin is rate-limited but can't be permanently locked.
3. The profile picker shows after sign-in. A profile PIN is required if one is set. The pick is recorded on the session (each device watches as its own profile, and it lasts across token refreshes until another pick or sign-out), and profile-scoped data such as watch state follows the session's profile.
4. Users can see and revoke their own sessions; `users.manage` can revoke anyone's except the Superadmin's.
5. While remote access is on, abuse escalates to IP bans, like fail2ban built in. An address that keeps getting
   locked out, or that sends a burst of invalid tokens or failed requests across endpoints, is banned for growing
   periods (1 hour, then 24 hours, then 7 days; strikes expire after 30 days). Banned addresses get `403` on
   everything. Bans persist across restarts and are listed in Settings → Remote access, where the Superadmin and
   `server.control` can lift them. A ban applies only to the real client address resolved through trusted proxies
   (7.12), never to a trusted proxy itself or a local-network address, so the owner can always get in from home.
   All timing reads `IClock`.

### 7.12 Remote access

1. Remote access is off by default. While it's off, the server serves only clients on the local network:
   loopback, private LAN ranges (RFC 1918, IPv4 and IPv6 link-local, IPv6 unique-local) and the Tailscale ranges
   (`100.64.0.0/10`, `fd7a:115c:a1e0::/48`). Any other client gets `403` (`remote_access.disabled`) saying that
   remote access is off and how to turn it on. A request carrying forwarding headers (`Forwarded`,
   `X-Forwarded-For`, `X-Real-IP`, `CF-Connecting-IP`) is treated as outside, so a tunnel or proxy on the same
   machine can't expose the server by accident. A request whose client address is unknown is treated as outside too.
2. Tailscale needs no switch: tailnet devices count as the local network, so Server mode plus Tailscale works as-is.
   It's the recommended option.
3. Only the Superadmin turns remote access on, in Settings → Remote access. That opens a guided setup: pick
   Cloudflare Tunnel or a reverse proxy (Caddy), follow the in-app steps, and the server configures the trusted
   proxies for that choice. From then on, clients outside the local network must arrive through a trusted proxy
   over HTTPS (`X-Forwarded-Proto`); anything else is refused with an error that says how to fix it.
4. The setup ends with an outside check, with no third-party service involved: the UI shows the public URL and a
   one-time code, the user opens it on a device off the local network (e.g. a phone on mobile data), and the server
   confirms it arrived through the trusted proxy over HTTPS.
5. While remote access is on, a "Remote access on" badge is visible to admins in the shell, and IP bans are active
   (7.11 step 5). Turning it off takes effect at once: outside clients are refused again.
6. Passwords can't be turned off (7.11 step 1) while remote access is on, and remote access can't be turned on while
   they're off or while any account still has no password, so the account list and sign-in by name alone never reach
   outside clients.

## 8. Functional requirements

**Setup and modes**
- [P] The server runs with a SQLite database and a configured media path, without a wizard (dev configuration).
- [M] First-run wizard as in 7.1: create the Superadmin, choose the mode, add a library.
- [M] Local mode binds to `127.0.0.1`; Server mode binds to the LAN. Changing this needs `server.control`.
- [L] Docker image with documented volumes and a gluetun recipe.

**Libraries and scanning**
- [P] Scan a folder recursively, detect video files, and ignore samples, extras and non-video files (7.2).
- [P] Probe files with ffprobe via `IMediaProbe`.
- [P] Incremental rescan: only new and changed files are re-processed; missing files are marked `Missing`.
- [M] Multiple libraries, each with several root paths and a content type.
- [M] File watcher plus periodic full scan.
- [M] External libraries are never written to (enforced by a test that scans a read-only temp folder).
- [M] Managed libraries with the hardlink/move layout (7.7 step 3). Wherever one is added, "Create a folder for me" lets MediaMan create its folder (7.1 step 4), so no path is typed.

**Parsing and matching**
- [P] `ReleaseParser` extracts title, year, season, episode(s), absolute episode, resolution, source, codec,
  HDR format, audio and group from file and folder names. Passes the release-name test corpus (≥300 cases).
- [P] Match against `IMetadataProvider`, using the confidence threshold and MatchReview (7.2).
- [P] Multi-episode files link to every episode they contain.
- [M] "Needs attention" inbox and "Fix match" with remembered overrides (7.3).
- [M] Several versions per Playable; a version picker on the detail page.
- [L] AniList matching for anime with absolute numbering.

**Metadata and artwork**
- [P] Title, overview, year, genres, rating, poster, backdrop, and season and episode data from TMDB (faked in [P]).
- [M] Real TMDB with the shipped key, overridable in settings; responses cached for 7 days.
- [M] Artwork cached locally, with the dominant color extracted for hero tinting. TMDB images are fetched at `w780` (posters), `w1280` (backdrops) and `w300` (stills), logos at `original`; artwork cached at `original` before that is refetched on the next scan.
- [L] fanart.tv title logos and extra backdrops.
- [L] OpenSubtitles search and download for any Playable.

**Browsing**
- [P] Browse grid of movies and shows, and a detail page (overview, seasons, episodes, versions).
- [M] Home: hero banner, Continue Watching, Recently Added, Next Up, rows by genre.
- [M] Instant search across the library (results as you type).
- [M] Watched markers and mark watched/unwatched.
- [M] Catalog search of TMDB for titles not in the library.

**Playback**
- [P] Pressing Play launches MPV on the local file. Prototype only: the server launched MPV on its own host through a dev-only endpoint, removed once the desktop app played (PLAN 2.14c); in a plain browser Play now says to use the desktop app until browser playback (Stage 5).
- [M] The Electron desktop app launches MPV via `IPlayer` with the stream URL, resume position and subtitles (7.4).
- [M] Custom purple player controls over MPV: the React OSD in the overlay window (ADR 0011).
- [M] Resume after 2 minutes; watched at 90%; "Up next" with a 10 s countdown.
- [M] Per-profile audio and subtitle language preferences applied at playback; subtitles stay off unless the profile turns them on by default.
- [M] Browser playback with direct play, remux and transcode decision (7.5), including hardware encoders (NVENC, QSV, VAAPI, AMF, VideoToolbox) with software fallback.
- [M] HDR → SDR tone mapping and bitrate limits for remote clients.
- [M] JASSUB rendering of styled subtitles in the browser.

**Accounts, roles and profiles**
- [M] Single Superadmin login with refresh tokens; the desktop app stays signed in.
- [M] Profiles with the profile picker.
- [L] Multiple users, invites (7.10), and Admin/User presets plus custom roles built from the permission list.
- [L] Admin-configurable default role for new accounts.
- [M] Session list and revocation, rate limiting and lockout (7.11).
- [L] Optional TOTP.
- [L] Profile PIN and maximum content rating.
- [L] Audit log of security-relevant actions.

Permissions: `library.view`, `library.manage`, `metadata.edit`, `downloads.request`, `downloads.create`,
`downloads.approve`, `downloads.manage`, `indexers.manage`, `users.manage`, `roles.manage`, `settings.manage`,
`server.control`. Superadmin has everything plus protected status. The Admin preset has everything except
`server.control` and deleting libraries, users or content. The User preset has `library.view` and `downloads.request`.

**Torrents and VPN**
- [M] Torrent engine behind `ITorrentEngine`: add by magnet or .torrent, pause, resume, remove (with or without data), per-file priority and skip, global and per-torrent speed limits, seeding ratio and time limits.
- [M] Downloads page: progress, speed, peers, ETA, seeding status.
- [M] "Prioritize first episodes" for season packs.
- [M] VPN gate (7.8): interface binding or SOCKS5, kill switch, leak check, status badge, opt-out recorded only by the Superadmin.
- [M] Dangerous files skipped and flagged.
- [M] Import on completion (7.7).

**Indexers and search**
- [M] Import Cardigann YAML definitions from a URL (one-click on first setup), and update them. The one-click source is the community package `https://indexers.prowlarr.com/master/11/package.zip` (Prowlarr's Cardigann v11 definitions).
- [M] Torznab indexers (Jackett/Prowlarr).
- [M] Optional FlareSolverr per indexer: each indexer turns it on or off, and every indexer that uses it goes through one server-wide FlareSolverr address (it is a single local service, as in Prowlarr).
- [M] Advanced raw search across indexers.
- [M] Indexer health shown (last success, last error).

**Catalog "Get" and quality**
- [M] "Get" flow with quality chips (7.6): resolution (720p/1080p/1440p/2160p), dynamic range (SDR/HDR/Dolby Vision), bitrate tier (Low/Medium/High/Max), codec, source, audio, language.
- [M] Saved quality profiles; last-used chips remembered per user.
- [M] Bitrate tiers in GB per hour of runtime (editable in settings):

  | Resolution | Low | Medium | High | Max |
  |---|---|---|---|---|
  | 720p | < 0.7 | 0.7–1.5 | 1.5–3 | > 3 |
  | 1080p | < 1.5 | 1.5–4 | 4–10 | > 10 |
  | 1440p | < 2.5 | 2.5–6 | 6–14 | > 14 |
  | 2160p | < 4 | 4–10 | 10–25 | > 25 |
- [L] Download requests and the approval queue (7.9).

**Remote access**
- [M] Remote access switch, off by default and turned on only by the Superadmin; while off, clients outside the local network (including requests forwarded by a local tunnel or proxy) are refused (7.12).
- [M] HTTPS required for non-LAN clients (behind a reverse proxy, via `X-Forwarded-Proto` from configured trusted proxies).
- [M] Guided remote access setup with the outside check (7.12), and in-app guides for Tailscale, Cloudflare Tunnel and Caddy.
- [M] Escalating IP bans while remote access is on, with a ban list and unban (7.11 step 5).
- [M] Desktop app connects to a remote server by URL.

**Later automation (parked)**
- [L] Follow a show and auto-download new episodes; watchlist movies; upgrade to better releases.
- [L] Stream while downloading.

## 9. Non-functional requirements

- **Portability:** server and desktop run on Windows 10+ and Linux (x64; server also arm64). macOS works best-effort, unsigned.
- **Performance:**
  - A first scan of 5,000 files with warm metadata caches finishes in under 3 minutes on an SSD.
  - An incremental rescan with no changes finishes in under 15 s.
  - The API answers library requests in under 100 ms at p95 on a 20,000-file library.
  - The UI's first contentful paint is under 1.5 s on the LAN.
- **Footprint:** the idle server uses under 300 MB of RAM with 20,000 files and 100 seeding torrents.
- **Resilience:**
  - A crash or power loss never corrupts the database (SQLite WAL mode).
  - Torrents resume with their state after a restart.
  - Interrupted scans resume.
  - Upgrades keep data: before applying database migrations the server copies the database to `backups/` in the data directory (the three newest copies are kept). If a migration fails, it puts the database back as it was, doesn't start, and says which update failed, where the copy is and what to do next; it never runs on a half-migrated database. Each released database schema is kept as a test fixture that must migrate to the current schema with its data intact.
- **Privacy:** no telemetry. Outbound calls go only to the configured metadata providers, indexers, the leak-check service and the BitTorrent network.
- **Security:**
  - Passwords are hashed with Argon2id.
  - Tokens are signed with a per-install key.
  - Secrets the server must read back (TOTP secrets, SOCKS5 credentials) are encrypted at rest with the per-install key (ADR 0003).
  - All endpoints are authenticated except setup, login (including token refresh and the sign-in options that list the accounts to pick while passwords are off), invite redemption and health. Setup includes the folder browser (`GET /folders`), which answers without a token only until setup is done (7.1 step 4) and needs `library.manage` after.
  - A few settings (the password policy, remote access) are the Superadmin's alone, whatever a role grants.
  - Rate limiting on authentication, and escalating IP bans while remote access is on (7.11).
  - Clients outside the local network are refused until the Superadmin turns on remote access (7.12).
  - Browsers may call the API cross-origin (CORS) only from the configured UI origins (`MediaMan:AllowedOrigins`, none by default; the desktop app passes its UI's origin to the server it starts), without credentials since tokens are bearer tokens.
  - Never logs secrets.
- **Data portability:** a single SQLite file, the per-install key file and an artwork cache folder (plus pre-upgrade copies of the database in `backups/`). Backup and restore are just copying files. Settings export and import as JSON.
- **Accessibility:** keyboard navigable throughout; visible focus states; WCAG AA contrast for text.
- **Bundled tools:** distributions always ship ffmpeg/ffprobe and MPV for their platform; users never install them separately. Their paths can be overridden in settings, but the bundled copies are the default.
- **Licensing:** AGPL-3.0; third-party licences (ffmpeg, MPV, MonoTorrent) are included in distributions.

## 10. Architecture

```
 ┌────────────── Desktop (Electron) ──────────────┐     ┌──── Browser / phone ────┐
 │ web UI (React)  ◄─►  main process  ──► MPV     │     │ web UI (React) + HLS    │
 │                      (spawns server in Local)  │     └───────────┬─────────────┘
 └──────────────────────────┬─────────────────────┘                 │
                            │  HTTPS / REST (OpenAPI) + SSE events  │
 ┌──────────────────────────▼───────────────────────────────────────▼─────────────┐
 │ MediaMan.Server (ASP.NET Core)                                                 │
 │  Auth · Library/Scanner · Parsing · Metadata · Playback/Streaming · Torrents   │
 │  · VPN gate · Indexers/Search · Requests · Settings                            │
 │        │            │             │              │              │              │
 │     SQLite      ffmpeg/ffprobe  MonoTorrent   metadata APIs   indexer sites    │
 └────────────────────────────────────────────────────────────────────────────────┘
```

### 10.1 Technology choices

| Concern | Choice | Notes |
|---|---|---|
| Server | .NET 10, ASP.NET Core minimal APIs | Single-file publish; cross-platform |
| Storage | SQLite via EF Core | WAL mode; migrations in repo |
| Torrent engine | MonoTorrent behind `ITorrentEngine` | In-process, with every network factory replaced so all sockets use the VPN path (ADR 0012); fallback is a qBittorrent-nox sidecar via its Web API |
| Media tools | ffmpeg / ffprobe (jellyfin-ffmpeg builds), run as a separate process | Bundled per platform |
| Real-time updates | Server-Sent Events | Scan progress, downloads, VPN status |
| API contract | OpenAPI 3.1 in `contracts/openapi.yaml` | TS client generated; server conformance tested |
| Web UI | React + Vite + TypeScript, TanStack Query, TanStack Router, Tailwind | Installable as a PWA; the server serves the built UI under `/app/`, the API stays at the root (ADR 0009) |
| Desktop | Electron (TypeScript) | Local mode spawns the server; MPV over JSON IPC; one instance at a time (a second launch focuses it); the spawned server also stops when the app's stdin pipe closes |
| Player | MPV drawn inside the app window, controls in a React overlay window | Separate process embedded with `--wid` on Windows and Linux (Linux on X11/XWayland); libmpv through a small N-API addon on macOS; bundled per platform (ADR 0011) |
| Indexers | Cardigann YAML engine + Torznab client | Optional FlareSolverr |
| Metadata | TMDB (primary), AniList (anime), fanart.tv (logos), OpenSubtitles (subs) | |
| Auth | Argon2id, JWT access + rotating refresh tokens, TOTP | |
| Server tests | xUnit v3 (Microsoft.Testing.Platform), AwesomeAssertions, Verify (snapshots; deferred, ADR 0001) | |
| Web tests | Vitest, Testing Library, MSW (mock API from OpenAPI), Playwright (end-to-end) | |
| Licence | AGPL-3.0 | |

### 10.2 Repository layout

```
contracts/
  openapi.yaml                 # API contract (source of truth)
server/
  MediaMan.sln
  src/
    MediaMan.Server/           # host, endpoints, DI wiring, SSE
    MediaMan.Core/             # domain types, module interfaces (10.3), Clock
    MediaMan.Data/             # EF Core DbContext, migrations
    MediaMan.Parsing/          # ReleaseParser (pure)
    MediaMan.Library/          # scanner, matcher, file watcher
    MediaMan.Metadata/         # TMDB, AniList, fanart.tv, OpenSubtitles clients
    MediaMan.Playback/         # sessions, direct/remux/transcode, ffmpeg wrapper
    MediaMan.Auth/             # users, roles, sessions, invites, TOTP
    MediaMan.Torrents/         # ITorrentEngine impls, VPN gate, import
    MediaMan.Indexers/         # Cardigann engine, Torznab, search, quality
  tests/
    MediaMan.<Module>.Tests/   # one per module
    MediaMan.Fakes/            # shared fakes (10.4)
    corpus/release-names.json  # parser test corpus
web/
  src/ (routes/, components/, api/ (generated), theme/)
desktop/
  src/ (main/, preload/), mpv/ (mpv.conf)
docker/
docs/ (BRIEF.md, SPEC.md, PLAN.md)
```

### 10.3 Key interfaces

```csharp
// Time
interface IClock { DateTimeOffset UtcNow { get; } }

// Metadata (TMDB, AniList)
interface IMetadataProvider {
  string Key { get; }                                   // "tmdb", "anilist"
  Task<IReadOnlyList<TitleCandidate>> SearchAsync(TitleQuery q, CancellationToken ct);
  Task<TitleDetails> GetTitleAsync(ExternalId id, CancellationToken ct);
  Task<SeasonDetails> GetSeasonAsync(ExternalId showId, int season, CancellationToken ct);
  Task<CollectionDetails> GetCollectionAsync(string collectionId, CancellationToken ct); // a movie's TitleDetails.Collection
}
interface IArtworkProvider {                            // fanart.tv
  Task<IReadOnlyList<ArtworkRef>> GetArtworkAsync(ExternalId id, CancellationToken ct);
}
interface IImageDownloader {                            // artwork images by provider URL (ADR 0007)
  Task<byte[]> DownloadAsync(Uri url, CancellationToken ct);
}
interface ISubtitleProvider {                           // OpenSubtitles
  Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery q, CancellationToken ct);
  Task<Stream> DownloadAsync(string candidateId, CancellationToken ct);
}

// Media tools
interface IMediaProbe { Task<ProbeResult> ProbeAsync(string path, CancellationToken ct); }
interface ITranscoder {
  Task<StreamSession> StartAsync(StreamPlan plan, CancellationToken ct);   // remux or transcode to HLS
  Task StopAsync(string sessionId, CancellationToken ct);
  IReadOnlyList<HwEncoder> DetectEncoders();
}

// Filesystem events (the filesystem itself is not faked; see 10.4)
interface IFileWatcher { IDisposable Watch(string root, Action<FileChange> onChange); }

// Torrents
interface ITorrentEngine {
  Task StartAsync(TorrentNetworkConfig net, CancellationToken ct);         // binds to interface or SOCKS5; again = restart on the new path
  Task<TorrentHandle> AddAsync(TorrentSource src, AddOptions opts, CancellationToken ct);
  Task PauseAsync(InfoHash h, CancellationToken ct); Task ResumeAsync(InfoHash h, CancellationToken ct);
  Task PauseAllAsync(CancellationToken ct); Task ResumeAllAsync(CancellationToken ct); // the gate's own flag; user pauses survive ResumeAll
  Task RemoveAsync(InfoHash h, bool deleteData, CancellationToken ct);
  Task SetSpeedLimitsAsync(InfoHash? h, SpeedLimits limits, CancellationToken ct); // null hash = global limits
  Task SetFilePriorityAsync(InfoHash h, int fileIndex, FilePriority p, CancellationToken ct);
  Task SetSeedingLimitsAsync(InfoHash h, double? ratioLimit, TimeSpan? timeLimit, CancellationToken ct); // a stopped seeder seeds again if not met
  IReadOnlyList<TorrentStatus> GetAll();
  event EventHandler<TorrentEvent> Changed;            // progress, completed, error
}
interface INetworkInterfaces {                          // OS network adapters
  IReadOnlyList<NetInterface> List();                   // id, name, up, addresses, description, DNS servers
  NetInterface? Get(string id);                         // null if missing or down
}
interface IPublicIpProbe {                              // leak-check service
  Task<IPAddress> GetViaDefaultRouteAsync(CancellationToken ct);
  Task<IPAddress> GetViaTorrentPathAsync(TorrentNetworkConfig net, CancellationToken ct);
}

// Indexers
interface IIndexer {
  string Id { get; }
  Task<IReadOnlyList<ReleaseResult>> SearchAsync(SearchQuery q, CancellationToken ct);
  Task<IndexerHealth> TestAsync(CancellationToken ct);
  Task<TorrentSource> FetchTorrentAsync(Uri torrentUrl, CancellationToken ct); // the .torrent through its signed-in session; a magnet redirect gives the magnet
}
interface IIndexerHttp {                                // all indexer traffic; FlareSolverr behind it
  Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, IndexerHttpOptions o, CancellationToken ct);
}
interface IDefinitionSource {                           // community definition repo
  Task<IReadOnlyList<DefinitionFile>> FetchAsync(Uri source, CancellationToken ct);
}

// Pure services (no fakes needed)
static class ReleaseParser { static ParsedRelease Parse(string fileName, IReadOnlyList<string> parentDirs); }
interface IQualityClassifier { ReleaseQuality Classify(ParsedRelease r, long sizeBytes, TimeSpan? runtime); }
```

```ts
// Desktop (Electron main process)
interface IPlayer {
  // Draws into the app window: embedIn is its native handle (--wid on Windows and Linux; ADR 0011).
  play(opts: { url: string; startSeconds: number; subtitles: SubtitleTrack[]; title: string; embedIn?: Buffer }): Promise<void>;
  onProgress(cb: (p: { positionSeconds: number; durationSeconds: number; paused: boolean }) => void): void;
  onEnded(cb: (reason: 'eof' | 'quit' | 'error', detail?: string) => void): void;
  onCredits(cb: () => void): void;                      // the final credits started (7.4 step 5); once per launch
  onEndReached(cb: () => void): void;                   // the file ended; MPV holds the last frame
  onEpisodeChoice(cb: (choice: 'previous' | 'next') => void): void;   // from the episode command, for a neighbour it has
  // Up next and notices are drawn by the overlay, not the player: the main process keeps them and adds them to the state.
  // What the overlay draws: position (about 4 Hz), duration, buffered end, paused, buffering, volume, mute, speed,
  // audio and subtitle tracks, chapters, title, episode neighbours; only while a file plays.
  onState(cb: (state: PlayerState) => void): void;
  // Pause, seek to/by, volume, mute, speed (0.25–4; state.speed), frame step back/forward, audio and subtitle track (or off), previous/next episode.
  command(cmd: PlayerCommand): void;
  stop(): Promise<void>;
}
interface IServerProcess {                              // Local mode
  start(): Promise<{ baseUrl: string }>;
  stop(): Promise<void>;
}
```

### 10.4 Fakes

All fakes live in `server/tests/MediaMan.Fakes` (and `desktop/src/fakes` for TS).

- **Clock:** `FakeClock` with a settable `UtcNow` and an `Advance(TimeSpan)` method. All expiry, lockout, scan-interval and seeding-time logic reads `IClock`.
- **TMDB / AniList (`IMetadataProvider`):** `FakeMetadataProvider` loaded from JSON fixtures in `tests/fixtures/metadata/`
  (a fixed set of about 30 movies and shows, including remakes with the same name, anime with absolute numbering, and a show with specials).
  It is deterministic, can inject errors (timeout, 429) per call, and records the queries it receives. The prototype runs against it.
- **fanart.tv (`IArtworkProvider`):** returns fixture artwork URLs, or none.
- **Artwork images (`IImageDownloader`):** `FakeImageDownloader` serves generated solid-color images per URL, can fail per URL, and records the URLs it was asked for.
- **OpenSubtitles (`ISubtitleProvider`):** returns fixture candidates and a fixed `.srt` stream.
- **ffprobe (`IMediaProbe`):** `FakeMediaProbe` maps a file path or name pattern to a fixture ProbeResult, so tests use empty placeholder files.
  A small set of integration tests runs real ffprobe on tiny generated sample files (skipped if ffprobe is absent).
- **ffmpeg (`ITranscoder`):** records StreamPlans and returns a session with fixed segment URLs. The direct/remux/transcode decision is a pure function and tested directly.
- **Filesystem:** not faked. Paths are injected, and tests use per-test temp directories, including a read-only temp directory to prove external libraries are never written.
- **File watcher (`IFileWatcher`):** `FakeFileWatcher` with a `Raise(FileChange)` method.
- **BitTorrent (`ITorrentEngine`):** `FakeTorrentEngine` is an in-memory state machine. Tests step progress manually
  (`Advance(infoHash, percent)`, `Complete(infoHash)`), it writes declared files into the temp dir on completion, and it records pause/resume calls, speed limits and network config.
  The real MonoTorrent engine has its own integration tests against a local tracker and seeder (PLAN 3.3).
- **Network adapters (`INetworkInterfaces`):** `FakeNetworkInterfaces` with settable adapters (add, remove, change address) for kill-switch tests.
- **Leak check (`IPublicIpProbe`):** returns settable IPs per route, or throws per route, so tests can simulate a split tunnel, a full tunnel, a leak through a learned exposed IP, and a failed probe.
- **Indexer sites (`IIndexerHttp`):** `FakeIndexerHttp` serves recorded HTML and JSON fixtures per URL, can inject Cloudflare-style 403/503 and timeouts, and never touches the network.
- **Community definitions (`IDefinitionSource`):** returns fixture YAML definitions from `tests/fixtures/definitions/`.
- **FlareSolverr:** behind `IIndexerHttp`; the fake simulates solved and unsolved challenges.
- **VPN:** covered by `INetworkInterfaces` and `IPublicIpProbe` fakes; no VPN is needed in tests.
- **MPV (`IPlayer`):** `FakePlayer` (TS) records `play` calls and Up next offers, and overlay commands, and lets tests emit progress, state, credits, end-reached, Up next choices and ended events. Real MPV is used only in manual testing.
- **Server process (`IServerProcess`):** `FakeServerProcess` resolves with a fixed URL pointing at the MSW mock API.
- **Web UI vs. API:** MSW handlers generated from `contracts/openapi.yaml` with fixture data, so UI work never waits on the server.

## 11. UI surfaces

Visual language: dark base with a purple tint (`#0E0B14` background, `#17121F` surfaces), violet accent `#8B5CF6`,
highlight `#C4B5FD`. Artwork-first; hero backgrounds are tinted from each title's dominant color. Rounded corners,
soft shadows, subtle motion (150–250 ms). Every interactive element is reachable by keyboard.

- **Setup wizard:** Superadmin, mode, first library, optional VPN and indexer import. One step per screen, with a progress indicator.
- **Profile picker:** avatars in a grid; PIN entry if a PIN is set.
- **Home:** hero banner (backdrop, logo or title, overview, Play and More info), then rows: Continue Watching, Next Up, Recently Added, genres.
- **Movies / Shows:** a genre chip bar (All, then each genre, most titles first) over a row per genre (its best-rated titles, with See all), then every title A–Z; a picked genre opens its full poster grid, with the genre in the URL so Back works. Filters (year, watched, resolution) and sort options to come.
- **Title detail:** backdrop hero, metadata, Play/Resume, version picker, season tabs with an episode list (stills, progress bars), Fix match, Get (for missing episodes or titles). A show also lists the seasons and episodes the metadata provider knows that have no file, marked missing with Get; a movie in a provider collection (e.g. a trilogy) lists the collection's other movies, with Play for those in the library and Get for the rest. The collection is read live from the provider (cached), not stored.
- **Search:** instant results from the library; a "Not in library" section from the catalog.
- **Get dialog:** quality chips across the top, a live-ranked result list (quality badges, size, seeders, indexer), dangerous-release flags, failed-source notice.
- **Downloads:** active, seeding and completed lists; VPN status badge always visible; requests tab for approvers ([L], with multiple users).
- **Needs attention:** cards with the file name, parsed guess and candidate posters; one-click confirm or search.
- **Player (desktop):** MPV inside the app window under a React OSD on a dark gradient, in a transparent overlay window (title, progress bar with chapters, skip back 10 s and forward 10 s, previous and next episode, volume, audio and subtitle menus, fullscreen, Up next; ADR 0011). Keys are YouTube's and work whatever has focus (a focused button or slider never swallows them; an open track menu keeps its own arrows and Space): Space/K play or pause, ←/→ and J/L skip 10 s, ↑/↓ volume, 0–9 seek to 0–90 %, Home/End start and end, M mute, , and . step a frame back and forward while paused, < and > slow down and speed up playback by 0.25 (0.25–4), F fullscreen, C subtitles on and off (Shift+C opens the subtitle menu, A the audio menu), N/P or Shift+N/Shift+P next and previous episode, Esc; volume, speed and seek-to-percent show a short notice. The browser player reuses the OSD.
- **Desktop window:** no OS title bar; a 32 px title band in the header's colour runs across the top of the window and drags it, holding the OS-drawn minimize, maximize/restore and close buttons at the top right on Windows and Linux (`titleBarOverlay`, so snap layouts keep working; 32 px tall so they are rectangles), with the shell header as its own row below it (screens without the header get the band alone), and inset traffic lights on macOS. During in-window playback the overlay draws its own controls at the band's size. The same web UI in a browser is unchanged.
- **Player (browser):** an HTML5 video element under the same OSD.
- **Settings:** Libraries, Playback, Torrents and VPN, Indexers, Quality (tier table, saved profiles), Users and roles, Remote access (the switch and guided setup, trusted proxies, the ban list), About and licences.
- **Remote access badge:** while remote access is on, admins see a "Remote access on" badge in the shell (7.12).

UX rules:
- No dead ends: every error says what happened and offers the next action.
- Long work (scans, downloads) shows live progress and never blocks navigation.
- Destructive actions confirm and name what will be lost.

## 12. Quality and testing

- Every module has its own test project. Tests run against fakes by default and never touch the network.
- **Parser:** a corpus-driven test (`tests/corpus/release-names.json`, ≥300 real-world names covering movies, episodes, multi-episode files,
  season packs, anime absolute numbering, HDR and Dolby Vision tags, and junk). Corpus accuracy must not drop below the recorded baseline.
- **Matcher:** fixture-based tests for remakes, same-name shows, years off by one, specials, and the low-confidence → MatchReview path.
- **Safety-critical tests (must exist before the feature ships):**
  - External libraries are never written to.
  - The kill switch pauses all torrents when the adapter disappears or a leak is detected.
  - The engine refuses to start with no VPN path and no recorded opt-out.
  - Dangerous files are skipped.
  - Every endpoint enforces its permission (a table-driven test over all routes).
  - The Superadmin can't be demoted, deleted or locked out.
  - With remote access off, clients outside the local network are refused, including requests forwarded by a tunnel or proxy on the same machine.
  - IP bans never apply to a trusted proxy or a local-network address.
- **API conformance:** server responses are validated against `contracts/openapi.yaml` in integration tests.
- **Web:** component tests with MSW, and Playwright end-to-end tests for the core flows (setup, browse, play request, Get).
- **Desktop:** `IPlayer` contract tests against `FakePlayer`, plus manual testing with real MPV per platform.
- CI runs build, lint and tests for server, web and desktop on Windows and Linux.
- **Releases:** the app version lives only in the release tag, and every part reports it (dev builds report `0.0.0-dev`). One local command, given the version, runs lint and the tests, builds the Windows installer and publishes it to GitHub Releases with the bundled GPL tools' source archives and SHA-256 sums, creating the tag on the pushed commit; a manual GitHub workflow does the same after the full CI. A release whose schema has no migration fixture is refused (§9, ADR 0014).

## 13. Open questions

- **Assumed: match confidence threshold of 0.85.** Blocks matcher tuning. To be tuned against the corpus.
- **Assumed: seeding defaults of ratio 2.0 or 7 days, whichever comes first.** Blocks managed-import timing.
- **Assumed: transcode cache in a temp folder capped at 10 GB, oldest evicted first.** Blocks the browser playback design (PLAN Stage 5).
- **Assumed: IP ban thresholds** (a ban after 3 lockouts or 50 failed requests from one address within an hour; 1 h, 24 h, 7 days; strikes expire after 30 days). Blocks nothing; tuned with real use.

## 14. Guidance for AI agents

Agent instructions live in [`AGENTS.md`](../AGENTS.md) (imported by `CLAUDE.md`), with area-specific
rules in `.claude/rules/`. If a rule there contradicts this spec, the spec wins and the rule should be fixed.

## 15. Glossary

- **External library:** a user folder MediaMan reads and indexes but never modifies.
- **Managed storage / managed library:** folders MediaMan owns, where downloads land and get organized.
- **Playable:** something watchable: a movie, or a single episode.
- **Version:** one of several files for the same Playable (for example, 1080p and 2160p).
- **ParsedRelease:** structured data extracted from a file or release name.
- **MatchReview / Needs attention:** a file whose match fell below the confidence threshold, awaiting the user.
- **Direct play / remux / transcode:** sending the file as-is / rewrapping it in a new container without re-encoding / re-encoding streams.
- **Catalog:** all titles known to TMDB, whether or not they're in the library.
- **Get:** the catalog-first download flow with quality chips.
- **Quality chips:** independent filters (resolution, dynamic range, bitrate tier, codec, source, audio, language) applied to search results.
- **Bitrate tier:** Low/Medium/High/Max, derived from size ÷ runtime against the per-resolution table.
- **Indexer:** a torrent search source (a Cardigann definition or a Torznab endpoint).
- **Cardigann definition:** a YAML file describing how to search and parse a torrent site (the format used by Jackett and Prowlarr).
- **Torznab:** a standard torrent search API exposed by Jackett and Prowlarr.
- **FlareSolverr:** an optional proxy that solves Cloudflare challenges for indexers.
- **VPN gate / kill switch:** the rule that torrents run only while the VPN path is healthy.
- **OSC:** the player's on-screen controls: the React OSD in an overlay window (ADR 0011).
- **Superadmin:** the single protected owner account.
- **Local mode / Server mode:** server bound to localhost for one PC / bound to the LAN for other devices.
- **Local network:** loopback, private LAN addresses and the Tailscale tailnet (7.12).
- **Remote access:** the Superadmin-only switch that lets clients outside the local network in, through a trusted proxy over HTTPS (7.12).
