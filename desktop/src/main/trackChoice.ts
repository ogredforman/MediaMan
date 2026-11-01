// The per-title track choice (SPEC §7.4, PLAN 2.5.28): which of a file's tracks a stored choice selects, and what a
// track the viewer picked is stored as. Pure, so MpvPlayer applies it and PlayerHost records it.
import type { PlayerTrack, TrackMatch, TrackPick } from './player.js';

/**
 * The track `match` selects among `tracks`, or undefined when none fits. The language must be one of its tags
 * (case-insensitive; no tags matches a track without a language) and, for subtitles, `forced` must match. Among those
 * the same title counts most, then the same embedded or external; ties keep MPV's order.
 */
export function matchTrack(tracks: PlayerTrack[], match: TrackMatch, kind: 'audio' | 'subtitle'): PlayerTrack | undefined {
  const tags = match.languageTags.map((t) => t.toLowerCase());
  let best: PlayerTrack | undefined;
  let bestScore = -1;
  for (const track of tracks) {
    const language = track.language?.toLowerCase();
    if (language === undefined ? tags.length > 0 : !tags.includes(language)) continue;
    if (kind === 'subtitle' && track.forced !== match.forced) continue;
    // An external choice is stored without its title (see pickOf), so only an embedded one's title counts.
    const score = (!match.external && sameTitle(track.title, match.title) ? 2 : 0) + (track.external === match.external ? 1 : 0);
    if (score > bestScore) {
      best = track;
      bestScore = score;
    }
  }
  return best;
}

function sameTitle(a: string | undefined, b: string | undefined): boolean {
  return (a ?? '').trim().toLowerCase() === (b ?? '').trim().toLowerCase();
}

/**
 * A picked track as the server stores it. An external subtitle's title is its file name, which differs per episode
 * (and may pass the contract's 200 characters), so it is left out; the external flag tells it apart instead.
 */
export function pickOf(track: PlayerTrack): TrackPick {
  return {
    ...(track.language ? { language: track.language.slice(0, 35) } : {}),
    ...(track.title && !track.external ? { title: track.title.slice(0, 200) } : {}),
    forced: track.forced,
    external: track.external,
  };
}
