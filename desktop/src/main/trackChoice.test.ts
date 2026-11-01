import { describe, expect, it } from 'vitest';
import type { PlayerTrack } from './player.js';
import { matchTrack, pickOf } from './trackChoice.js';

function track(id: number, change: Partial<PlayerTrack> = {}): PlayerTrack {
  return { id, forced: false, external: false, selected: false, ...change };
}

const english = { languageTags: ['en', 'eng'], forced: false, external: false };

describe('matchTrack', () => {
  it('picks the same title among tracks of the language, ignoring case', () => {
    const tracks = [track(1, { language: 'eng' }), track(2, { language: 'ENG', title: 'SDH' }), track(3, { language: 'ger', title: 'SDH' })];
    expect(matchTrack(tracks, { ...english, title: 'sdh' }, 'subtitle')?.id).toBe(2);
  });

  it('takes the first track of the language when no title matches, preferring the same embedded or external', () => {
    const tracks = [track(1, { language: 'en', title: 'Commentary', external: true }), track(2, { language: 'eng', title: 'Stereo' })];
    expect(matchTrack(tracks, { ...english, title: 'Surround' }, 'audio')?.id).toBe(2);
    expect(matchTrack(tracks, { ...english, title: 'Surround', external: true }, 'audio')?.id).toBe(1);
    expect(matchTrack([track(4, { language: 'en' }), track(5, { language: 'en' })], english, 'audio')?.id).toBe(4);
  });

  it('picks the sidecar for an external choice over an untitled embedded track of the language', () => {
    const tracks = [track(1, { language: 'eng' }), track(2, { language: 'en', title: 'Show.S01E02.en.srt', external: true })];
    expect(matchTrack(tracks, { ...english, external: true }, 'subtitle')?.id).toBe(2);
  });

  it('needs forced to match for subtitles only', () => {
    const tracks = [track(1, { language: 'en', forced: true }), track(2, { language: 'en' })];
    expect(matchTrack(tracks, english, 'subtitle')?.id).toBe(2);
    expect(matchTrack(tracks, { ...english, forced: true }, 'subtitle')?.id).toBe(1);
    expect(matchTrack([track(1, { language: 'en', forced: true })], english, 'subtitle')).toBeUndefined();
    expect(matchTrack([track(1, { language: 'en', forced: true })], english, 'audio')?.id).toBe(1);
  });

  it('finds nothing when the language is missing, so the defaults stay', () => {
    expect(matchTrack([track(1, { language: 'ger' }), track(2)], english, 'audio')).toBeUndefined();
  });

  it('matches a track without a language only to a choice without one', () => {
    const tracks = [track(1, { language: 'en' }), track(2)];
    expect(matchTrack(tracks, { ...english, languageTags: [] }, 'audio')?.id).toBe(2);
  });
});

describe('pickOf', () => {
  it('keeps the language, title and flags, and leaves out an external track title (its file name)', () => {
    expect(pickOf(track(1, { language: 'eng', title: 'SDH', forced: true }))).toEqual({ language: 'eng', title: 'SDH', forced: true, external: false });
    expect(pickOf(track(2, { language: 'en', title: 'Show.S01E01.en.srt', external: true }))).toEqual({ language: 'en', forced: false, external: true });
    expect(pickOf(track(3))).toEqual({ forced: false, external: false });
  });
});
