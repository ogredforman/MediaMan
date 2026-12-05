import type { QualityFilter, Release, ReleaseQuality } from '../api/mediaman.schemas';

export type ChipGroup = keyof Required<QualityFilter>;

export const chipGroups: ChipGroup[] = [
  'resolutions',
  'dynamicRanges',
  'bitrateTiers',
  'codecs',
  'sources',
  'audio',
  'languages',
];

/** A release's values for one chip group. */
export function valuesOf(q: ReleaseQuality, group: ChipGroup): string[] {
  const one = (v: string | undefined) => (v === undefined ? [] : [v]);
  switch (group) {
    case 'resolutions':
      return one(q.resolution);
    case 'dynamicRanges':
      return [q.dynamicRange];
    case 'bitrateTiers':
      return one(q.bitrateTier);
    case 'codecs':
      return one(q.codec);
    case 'sources':
      return one(q.source);
    case 'audio':
      return one(q.audio);
    case 'languages':
      return q.languages;
  }
}

/** How many chip groups with a selection the release matches, as the server's `GetRules.ChipMatches` counts. */
export function chipMatches(q: ReleaseQuality, filter: QualityFilter): number {
  return chipGroups.filter((group) => {
    const chosen = (filter[group] ?? []).map((v) => v.toLowerCase());
    return chosen.length > 0 && valuesOf(q, group).some((v) => chosen.includes(v.toLowerCase()));
  }).length;
}

/** Re-ranks results as the chips change (SPEC §7.6 step 4): chip matches, then seeders. */
export function rankReleases(items: Release[], filter: QualityFilter): Release[] {
  return items
    .map((release) => ({
      release,
      matches: chipMatches(release.quality, filter),
    }))
    .sort((a, b) => b.matches - a.matches || b.release.seeders - a.release.seeders)
    .map((r) => r.release);
}
