import { skipToken, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { useState, type SubmitEvent } from 'react';
import {
  getGetLastQualityFilterQueryKey,
  searchRawReleases,
  useCreateDownload,
  useGetLastQualityFilter,
  useListIndexers,
  useSetLastQualityFilter,
} from '../api/mediaman';
import type { Download, QualityFilter, RawReleaseSearchRequest, ReleaseSearchResult } from '../api/mediaman.schemas';
import { hasPermission, useAccount } from '../lib/account';
import type { ApiError } from '../lib/http';
import { rankReleases } from '../lib/releaseRanking';
import { applyDownloadUpdate } from '../lib/useLiveEvents';
import { ProblemAlert } from './FixMatchDialog';
import { Field, type FieldErrors } from './FormField';
import { Chips, FailedSources, ReleaseRow } from './GetDialog';
import { buttonClass, inputClass } from './formClasses';

type Kind = 'any' | 'movie' | 'show';

/**
 * Advanced search (SPEC §8 indexers): free text sent to the indexers as typed, with no catalog title. Results rank by
 * chips in the client, like Get, and a Get starts a download that is matched when it finishes.
 */
export function AdvancedSearch() {
  const queryClient = useQueryClient();
  const account = useAccount();
  // Listing indexers needs indexers.manage; without it every enabled indexer is searched.
  const canPick = hasPermission(account.data, 'indexers.manage');
  const indexers = useListIndexers({ query: { enabled: canPick } });
  const enabled = indexers.data?.items.filter((i) => i.enabled) ?? [];

  const [query, setQuery] = useState('');
  const [kind, setKind] = useState<Kind>('any');
  const [picked, setPicked] = useState<string[]>([]);
  const [request, setRequest] = useState<RawReleaseSearchRequest>();

  const last = useGetLastQualityFilter();
  const [chosen, setFilter] = useState<QualityFilter>();
  const filter = chosen ?? last.data ?? {};
  const remember = useSetLastQualityFilter();
  const [started, setStarted] = useState<Download>();

  // Chips aren't sent: the client re-ranks from each result's quality, so only a submitted search calls the indexers.
  const search = useQuery<ReleaseSearchResult, ApiError>({
    queryKey: ['/releases/search', request],
    queryFn: request === undefined ? skipToken : ({ signal }) => searchRawReleases(request, { signal }),
    staleTime: 5 * 60_000,
    retry: false,
  });
  const create = useCreateDownload({
    mutation: {
      onSuccess: (download) => {
        applyDownloadUpdate(queryClient, download);
        setStarted(download);
      },
    },
  });

  const errors: FieldErrors =
    search.error?.problem.code === 'releases.invalid' ? (search.error.problem.errors ?? {}) : {};

  const submit = (e: SubmitEvent<HTMLFormElement>) => {
    e.preventDefault();
    create.reset();
    setStarted(undefined);
    // A picked indexer may since have been disabled or removed; don't send it.
    const indexerIds = picked.filter((id) => enabled.some((i) => i.id === id));
    const next: RawReleaseSearchRequest = {
      query,
      ...(kind !== 'any' && { kind }),
      ...(indexerIds.length > 0 && { indexerIds }),
    };
    // The same request would be served from the cache; pressing Search means ask the indexers again.
    if (JSON.stringify(next) === JSON.stringify(request)) void search.refetch();
    else setRequest(next);
  };

  return (
    <section aria-labelledby="advanced-search-heading" className="flex flex-col gap-6 p-8">
      <h1 id="advanced-search-heading" className="text-2xl font-semibold">
        Advanced search
      </h1>
      <form onSubmit={submit} className="flex max-w-2xl flex-col gap-4">
        <Field label="Search text" field="query" errors={errors} hint="Sent to your indexers as typed, e.g. a release name.">
          <input
            value={query}
            onChange={(e) => {
              setQuery(e.target.value);
            }}
            className={inputClass}
          />
        </Field>
        <Field label="Kind" field="kind" errors={errors}>
          <select
            value={kind}
            onChange={(e) => {
              setKind(e.target.value as Kind);
            }}
            className={inputClass}
          >
            <option value="any">Any</option>
            <option value="movie">Movies</option>
            <option value="show">Shows</option>
          </select>
        </Field>
        {canPick && enabled.length > 0 && (
          <fieldset className="flex flex-col gap-1">
            <legend className="text-sm text-fg-muted">Indexers (none checked searches all)</legend>
            {enabled.map((i) => (
              <label key={i.id} className="flex items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  checked={picked.includes(i.id)}
                  onChange={(e) => {
                    setPicked(e.target.checked ? [...picked, i.id] : picked.filter((id) => id !== i.id));
                  }}
                />
                {i.name}
              </label>
            ))}
          </fieldset>
        )}
        {account.data !== undefined && !canPick && <p className="text-sm text-fg-muted">Searches every enabled indexer.</p>}
        <button type="submit" disabled={search.isFetching} className={`${buttonClass} self-start bg-highlight text-bg`}>
          Search
        </button>
      </form>

      {search.isFetching && search.data === undefined && (
        <p role="status" className="text-fg-muted">
          Searching your indexers…
        </p>
      )}
      {search.isError && Object.keys(errors).length === 0 && (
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
          <FailedSources failed={search.data.failedSources} />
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
            <p className="text-fg-muted">No releases found. Try other words or a different kind.</p>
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
                    create.mutate({ data: { releaseId: release.id } });
                  }}
                />
              ))}
            </ul>
          )}
        </>
      )}
    </section>
  );
}

/** The link to Advanced search, for users who can start downloads; nothing otherwise. */
export function AdvancedSearchLink({ className }: { className?: string }) {
  const account = useAccount();
  if (!hasPermission(account.data, 'downloads.create')) return null;
  return (
    <Link to="/advanced-search" className={className ?? 'text-sm text-highlight underline'}>
      Advanced search
    </Link>
  );
}
