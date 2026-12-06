import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { useId, useState, type SubmitEvent } from 'react';
import {
  getGetLastQualityFilterQueryKey,
  getListQualityProfilesQueryKey,
  searchReleases,
  useCreateDownload,
  useCreateQualityProfile,
  useGetLastQualityFilter,
  useListQualityProfiles,
  useSetLastQualityFilter,
} from '../api/mediaman';
import { BitrateTier, DynamicRange, ReleaseResolution } from '../api/mediaman.schemas';
import type {
  CatalogTitleDetail,
  Download,
  FailedSource,
  QualityFilter,
  Release,
  ReleaseQuality,
  ReleaseSearchRequest,
} from '../api/mediaman.schemas';
import { applyDownloadUpdate } from '../lib/useLiveEvents';
import type { ApiError } from '../lib/http';
import { formatSize } from '../lib/mediaFormat';
import { Modal, ProblemAlert } from './FixMatchDialog';
import { Field, type FieldErrors } from './FormField';
import { buttonClass, inputClass } from './formClasses';
import {
  type ChipGroup,
  chipGroups as groups,
  chipLabel as label,
  filterSummary,
  rankReleases,
  valuesOf,
} from '../lib/releaseRanking';

const groupNames: Record<ChipGroup, string> = {
  resolutions: 'Resolution',
  dynamicRanges: 'Dynamic range',
  bitrateTiers: 'Bitrate',
  codecs: 'Codec',
  sources: 'Source',
  audio: 'Audio',
  languages: 'Language',
};

function chipOptions(group: ChipGroup, items: Release[]): string[] {
  if (group === 'resolutions') return Object.values(ReleaseResolution);
  if (group === 'dynamicRanges') return Object.values(DynamicRange);
  if (group === 'bitrateTiers') return Object.values(BitrateTier);
  return [...new Set(items.flatMap((r) => valuesOf(r.quality, group)))].sort();
}

export function Chips({
  items,
  filter,
  onChange,
}: {
  items: Release[];
  filter: QualityFilter;
  onChange: (f: QualityFilter) => void;
}) {
  return (
    <div className="flex flex-col gap-2">
      {groups.map((group) => {
        const options = chipOptions(group, items);
        if (options.length === 0) return null;
        const chosen: string[] = filter[group] ?? [];
        return (
          <div key={group} role="group" aria-label={groupNames[group]} className="flex flex-wrap items-center gap-2">
            <span className="w-28 text-sm text-fg-muted">{groupNames[group]}</span>
            {options.map((value) => {
              const on = chosen.includes(value);
              return (
                <button
                  key={value}
                  type="button"
                  aria-pressed={on}
                  onClick={() => {
                    onChange({
                      ...filter,
                      [group]: on ? chosen.filter((v) => v !== value) : [...chosen, value],
                    });
                  }}
                  className={`rounded-card px-3 py-1 text-sm focus-visible:outline-2 focus-visible:outline-highlight ${on ? 'bg-highlight text-bg' : 'bg-bg text-fg'}`}
                >
                  {label(value)}
                </button>
              );
            })}
          </div>
        );
      })}
    </div>
  );
}

/** Pick a saved profile into the chips, or save the chips as a new one (SPEC §8 quality). */
function Profiles({ filter, onPick }: { filter: QualityFilter; onPick: (f: QualityFilter) => void }) {
  const queryClient = useQueryClient();
  const profiles = useListQualityProfiles();
  const create = useCreateQualityProfile();
  const pickId = useId();
  const [name, setName] = useState<string>();
  const [errors, setErrors] = useState<FieldErrors>({});
  const items = profiles.data?.items ?? [];

  const onSave = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    setErrors({});
    create.mutate(
      { data: { name: name ?? '', filter } },
      {
        onSuccess: () => {
          setName(undefined);
          void queryClient.invalidateQueries({ queryKey: getListQualityProfilesQueryKey() });
        },
        onError: (error) => {
          setErrors(error.problem.errors ?? {});
        },
      },
    );
  };

  return (
    <div className="flex flex-col gap-2">
      <div className="flex flex-wrap items-center gap-3">
        {items.length > 0 && (
          <label htmlFor={pickId} className="flex items-center gap-3">
            <span className="text-sm text-fg-muted">Saved profile</span>
            <select
              id={pickId}
              value=""
              onChange={(e) => {
                const picked = items.find((p) => p.id === e.target.value);
                if (picked !== undefined) onPick(picked.filter);
              }}
              className={inputClass}
            >
              <option value="">Choose a profile…</option>
              {items.map((p) => (
                <option key={p.id} value={p.id}>
                  {p.name}
                </option>
              ))}
            </select>
          </label>
        )}
        {name === undefined && (
          <button
            type="button"
            onClick={() => {
              create.reset();
              setName('');
            }}
            className={`${buttonClass} bg-bg text-fg`}
          >
            Save as profile
          </button>
        )}
      </div>
      {name !== undefined && (
        <form onSubmit={onSave} className="flex flex-col gap-2" noValidate>
          <Field label="Profile name" field="name" errors={errors} hint={filterSummary(filter)}>
            <input
              value={name}
              maxLength={60}
              onChange={(e) => {
                setName(e.target.value);
              }}
              className={inputClass}
            />
          </Field>
          <div className="flex gap-2">
            <button type="submit" disabled={create.isPending} className={`${buttonClass} bg-highlight text-bg`}>
              Save profile
            </button>
            <button
              type="button"
              onClick={() => {
                setName(undefined);
                setErrors({});
              }}
              className={`${buttonClass} bg-bg text-fg`}
            >
              Cancel
            </button>
          </div>
        </form>
      )}
      {create.isError && create.error.problem.errors === undefined && <ProblemAlert error={create.error} />}
    </div>
  );
}

function badges(q: ReleaseQuality): string[] {
  return [
    q.resolution,
    q.dynamicRange === 'sdr' ? undefined : label(q.dynamicRange),
    q.bitrateTier === undefined ? undefined : `${label(q.bitrateTier)} bitrate`,
    q.codec,
    q.source,
    q.audio,
    ...q.languages.map((l) => l.toUpperCase()),
  ].filter((b): b is string => b !== undefined);
}

/** The indexers that failed a search, folded under a count; nothing when none failed. */
export function FailedSources({ failed }: { failed: FailedSource[] }) {
  if (failed.length === 0) return null;
  return (
    <details className="text-sm">
      <summary className="cursor-pointer text-highlight">
        {failed.length} {failed.length === 1 ? 'source' : 'sources'} failed
      </summary>
      <ul className="mt-1 flex flex-col gap-1 text-fg-muted">
        {failed.map((f) => (
          <li key={f.indexerId}>
            {f.name}: {f.reason}
          </li>
        ))}
      </ul>
    </details>
  );
}

export function ReleaseRow({ release, busy, onGet }: { release: Release; busy: boolean; onGet: () => void }) {
  return (
    <li className="flex items-center justify-between gap-4 rounded-card bg-bg px-4 py-3">
      <div className="flex min-w-0 flex-col gap-1">
        <span className="break-all">{release.title}</span>
        <ul aria-label="Quality" className="flex flex-wrap gap-2">
          {release.dangerous && (
            <li className="rounded-card bg-danger px-2 py-0.5 text-xs text-fg">Dangerous file type</li>
          )}
          {badges(release.quality).map((b) => (
            <li key={b} className="rounded-card bg-surface px-2 py-0.5 text-xs text-highlight">
              {b}
            </li>
          ))}
        </ul>
        <span className="text-sm text-fg-muted">
          {`${formatSize(release.sizeBytes)} · ${String(release.seeders)} seeders · ${release.indexerName}`}
        </span>
      </div>
      <button
        type="button"
        disabled={busy || release.dangerous}
        onClick={onGet}
        aria-label={`Get ${release.title}`}
        title={release.dangerous ? "This release is a program, not a video, so it can't be downloaded." : undefined}
        className={`${buttonClass} shrink-0 bg-highlight text-bg`}
      >
        Get
      </button>
    </li>
  );
}

function Scope({
  title,
  season,
  episodes,
  onChange,
}: {
  title: GetTarget;
  season: number;
  episodes: number[];
  onChange: (season: number, episodes: number[]) => void;
}) {
  const seasonId = useId();
  const count = title.seasons?.find((s) => s.number === season)?.episodeCount ?? 0;
  return (
    <div className="flex flex-col gap-2">
      <label htmlFor={seasonId} className="flex items-center gap-3">
        <span className="text-sm text-fg-muted">Season</span>
        <select
          id={seasonId}
          value={season}
          onChange={(e) => {
            onChange(Number(e.target.value), []);
          }}
          className={inputClass}
        >
          {(title.seasons ?? []).map((s) => (
            <option key={s.number} value={s.number}>
              {s.name ?? (s.number === 0 ? 'Specials' : `Season ${String(s.number)}`)}
            </option>
          ))}
        </select>
      </label>
      <fieldset className="flex flex-wrap items-center gap-3">
        <legend className="sr-only">Episodes</legend>
        <label className="flex items-center gap-1">
          <input
            type="checkbox"
            checked={episodes.length === 0}
            onChange={() => {
              onChange(season, []);
            }}
          />
          Whole season
        </label>
        {Array.from({ length: count }, (_, i) => i + 1).map((n) => (
          <label key={n} className="flex items-center gap-1">
            <input
              type="checkbox"
              checked={episodes.includes(n)}
              onChange={() => {
                onChange(
                  season,
                  episodes.includes(n) ? episodes.filter((e) => e !== n) : [...episodes, n].sort((a, b) => a - b),
                );
              }}
            />
            Episode {n}
          </label>
        ))}
      </fieldset>
    </div>
  );
}

/** What Get needs of a title: a collection part passes only its ref, kind and name. */
export type GetTarget = Pick<CatalogTitleDetail, 'titleRef' | 'kind' | 'name' | 'seasons'>;

/**
 * The Get dialog (SPEC §7.6, §11): searches indexers for a catalog title, re-ranks by chips, starts a download.
 * `initialSeason` and `initialEpisodes` open a show on what a library title page's Get was for.
 */
export function GetDialog({
  title,
  initialSeason,
  initialEpisodes = [],
  onClose,
}: {
  title: GetTarget;
  initialSeason?: number;
  initialEpisodes?: number[];
  onClose: () => void;
}) {
  const queryClient = useQueryClient();
  const isShow = title.kind === 'show';
  const firstSeason = title.seasons?.find((s) => s.number > 0)?.number ?? title.seasons?.[0]?.number ?? 1;
  const [season, setSeason] = useState(initialSeason ?? firstSeason);
  const [episodes, setEpisodes] = useState<number[]>(initialEpisodes);
  // Chips start as the user's last choice (empty, any, until it loads or if it fails); a change of theirs wins.
  const last = useGetLastQualityFilter();
  const [chosen, setFilter] = useState<QualityFilter>();
  const filter = chosen ?? last.data ?? {};
  const remember = useSetLastQualityFilter();
  const [prioritize, setPrioritize] = useState(false);
  const [started, setStarted] = useState<Download>();

  const request: ReleaseSearchRequest = isShow
    ? {
        titleRef: title.titleRef,
        season,
        ...(episodes.length > 0 && { episodes }),
      }
    : { titleRef: title.titleRef };
  // Chips aren't sent: the client re-ranks from each result's quality, so only the scope triggers a search.
  const search = useQuery<Awaited<ReturnType<typeof searchReleases>>, ApiError>({
    queryKey: ['/catalog/releases', request],
    queryFn: ({ signal }) => searchReleases(request, { signal }),
    staleTime: 5 * 60_000,
  });
  const create = useCreateDownload({
    mutation: {
      onSuccess: (download) => {
        applyDownloadUpdate(queryClient, download);
        setStarted(download);
      },
    },
  });

  const isPack = isShow && episodes.length === 0;
  const failed = search.data?.failedSources ?? [];

  return (
    <Modal title={`Get ${title.name}`} onClose={onClose}>
      {isShow && (
        <Scope
          title={title}
          season={season}
          episodes={episodes}
          onChange={(s, e) => {
            setSeason(s);
            setEpisodes(e);
          }}
        />
      )}
      {search.isPending && (
        <p role="status" className="text-fg-muted">
          Searching your indexers…
        </p>
      )}
      {search.isError && (
        <div className="flex flex-col items-start gap-2">
          <ProblemAlert error={search.error} />
          <button
            type="button"
            onClick={() => {
              void search.refetch();
            }}
            className={`${buttonClass} bg-bg text-fg`}
          >
            Try again
          </button>
        </div>
      )}
      {search.data !== undefined && (
        <>
          <Chips items={search.data.items} filter={filter} onChange={setFilter} />
          <Profiles filter={filter} onPick={setFilter} />
          <FailedSources failed={failed} />
          {isPack && (
            <label className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                checked={prioritize}
                onChange={(e) => {
                  setPrioritize(e.target.checked);
                }}
              />
              Prioritize first episodes
            </label>
          )}
          {started !== undefined && (
            <p role="status" className="text-sm">
              Download started: {started.name}.{' '}
              <Link to="/downloads" className="text-highlight underline">
                Follow it in Downloads
              </Link>
            </p>
          )}
          {create.isError && (
            <div className="flex flex-col items-start gap-2">
              <ProblemAlert error={create.error} />
              {/* The server keeps results for 30 minutes; an older one needs a fresh search. */}
              {create.error.problem.code === 'releases.not_found' && (
                <button
                  type="button"
                  onClick={() => {
                    create.reset();
                    void search.refetch();
                  }}
                  className={`${buttonClass} bg-bg text-fg`}
                >
                  Search again
                </button>
              )}
            </div>
          )}
          {search.data.items.length === 0 ? (
            <p className="text-fg-muted">
              No releases found. Try another season or episodes, or ask an admin to check the indexers.
            </p>
          ) : (
            <ul aria-label="Releases" className="flex flex-col gap-2">
              {rankReleases(search.data.items, filter).map((release) => (
                <ReleaseRow
                  key={release.id}
                  release={release}
                  busy={create.isPending || search.isFetching}
                  onGet={() => {
                    // Remembering is a convenience: if it fails the download still starts, so nothing is shown.
                    remember.mutate(
                      { data: filter },
                      {
                        onSuccess: (saved) => {
                          queryClient.setQueryData(getGetLastQualityFilterQueryKey(), saved);
                        },
                      },
                    );
                    create.mutate({
                      data: {
                        releaseId: release.id,
                        ...(isPack && prioritize && { prioritizeFirstEpisodes: true }),
                      },
                    });
                  }}
                />
              ))}
            </ul>
          )}
        </>
      )}
    </Modal>
  );
}
