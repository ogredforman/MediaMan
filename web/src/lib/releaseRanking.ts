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

const chipLabels: Record<string, string> = {
  sdr: 'SDR',
  hdr: 'HDR',
  dolbyVision: 'Dolby Vision',
  low: 'Low',
  medium: 'Medium',
  high: 'High',
  max: 'Max',
};
/** A chip value as the UI shows it, e.g. `dolbyVision` → Dolby Vision. */
export const chipLabel = (value: string) => chipLabels[value] ?? value;

/** A filter in a few words, e.g. "1080p, 2160p · HDR"; "Any quality" when no chip is on. */
export function filterSummary(filter: QualityFilter): string {
  const parts = chipGroups.flatMap((g) => {
    const values: string[] = filter[g] ?? [];
    return values.length === 0 ? [] : [values.map((v) => (g === 'languages' ? v.toUpperCase() : chipLabel(v))).join(', ')];
  });
  return parts.length === 0 ? 'Any quality' : parts.join(' · ');
}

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
