import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { useEffect, useState } from 'react';
import { getSearchCatalogQueryKey, getSearchLibraryQueryKey, searchCatalog, searchLibrary } from '../api/mediaman';
import type { CatalogSearchResult, LibrarySearchResults } from '../api/mediaman.schemas';
import type { ApiError } from '../lib/http';
import { AdvancedSearchLink } from './AdvancedSearch';
import { PickPoster } from './FixMatchDialog';
import { PosterCard } from './PosterGrid';

const linkClass =
  'rounded-card bg-surface px-4 py-2 shadow-soft transition-colors duration-(--motion-fast) hover:text-highlight focus-visible:outline-2 focus-visible:outline-highlight';

/**
 * Instant library search (SPEC §8 browsing, §11 Search). Each query is its own cache entry, so an answer to a query
 * the user has typed past never shows; the last results stay up while the next query loads.
 */
export function SearchScreen({ query }: { query: string }) {
  const q = query.trim();
  const results = useQuery<LibrarySearchResults, ApiError>({
    queryKey: getSearchLibraryQueryKey({ q }),
    queryFn: ({ signal }) => searchLibrary({ q }, { signal }),
    enabled: q !== '',
    placeholderData: keepPreviousData,
  });
  const titles = q === '' ? [] : (results.data?.titles ?? []);
  // A placeholder answer belongs to an earlier query: show it, but don't call it "no match" for this one.
  const settled = results.isSuccess && !results.isPlaceholderData;

  return (
    <section aria-labelledby="search-heading" className="p-8">
      <div className="flex items-baseline justify-between gap-4">
        <h1 id="search-heading" className="text-2xl font-semibold">
          Search
        </h1>
        <AdvancedSearchLink />
      </div>

      {q === '' && <p className="mt-6 text-fg-muted">Type a movie or show name to search your library.</p>}

      {q !== '' && results.isPending && (
        <p role="status" className="mt-6 text-fg-muted">
          Searching…
        </p>
      )}

      {titles.length > 0 && !results.isError && (
        <ul
          aria-label="Results"
          aria-busy={results.isFetching}
          className="mt-6 grid grid-cols-[repeat(auto-fill,minmax(10rem,1fr))] gap-6"
        >
          {titles.map((title) => (
            <li key={title.id}>
              <PosterCard title={title} />
            </li>
          ))}
        </ul>
      )}

      {q !== '' && settled && titles.length === 0 && (
        <div className="mt-6 flex flex-col items-start gap-3">
          <p>No titles in your library match “{q}”.</p>
          <p className="text-fg-muted">Check the spelling, or browse instead.</p>
          <div className="flex gap-3">
            <Link to="/movies" className={linkClass}>
              Movies
            </Link>
            <Link to="/shows" className={linkClass}>
              Shows
            </Link>
          </div>
        </div>
      )}

      {q !== '' && results.isError && (
        <div role="alert" className="mt-6 flex flex-col items-start gap-2">
          <p>{results.error.problem.title}</p>
          <p className="text-fg-muted">{results.error.problem.action}</p>
          <button type="button" onClick={() => void results.refetch()} className={linkClass}>
            Try again
          </button>
        </div>
      )}

      <NotInLibrary query={q} />
    </section>
  );
}

/** The catalog is searched once typing pauses: every query is a call to the metadata provider. */
const catalogDelayMs = 300;

/** Starts empty, so the first character typed waits like the rest. */
function useDebounced(value: string, ms: number): string {
  const [debounced, setDebounced] = useState('');
  useEffect(() => {
    const timer = setTimeout(() => {
      setDebounced(value);
    }, ms);
    return () => {
      clearTimeout(timer);
    };
  }, [value, ms]);
  return debounced;
}

/** Catalog titles the library doesn't have (SPEC §11 Search), each opening its catalog page. */
function NotInLibrary({ query: typed }: { query: string }) {
  const query = useDebounced(typed, catalogDelayMs);
  const results = useQuery<CatalogSearchResult, ApiError>({
    queryKey: getSearchCatalogQueryKey({ query }),
    queryFn: ({ signal }) => searchCatalog({ query }, { signal }),
    enabled: query !== '',
    placeholderData: keepPreviousData,
  });
  if (typed === '') return null;
  const items = (results.data?.items ?? []).filter((item) => item.libraryTitleId === undefined);
  const settled = results.isSuccess && !results.isPlaceholderData && query === typed;

  return (
    <section aria-labelledby="not-in-library-heading" className="mt-10">
      <h2 id="not-in-library-heading" className="text-xl font-semibold">
        Not in library
      </h2>

      {results.isPending && (
        <p role="status" className="mt-4 text-fg-muted">
          Searching the catalog…
        </p>
      )}

      {items.length > 0 && !results.isError && (
        <ul
          aria-label="Not in library"
          aria-busy={results.isFetching || query !== typed}
          className="mt-4 grid grid-cols-[repeat(auto-fill,minmax(10rem,1fr))] gap-6"
        >
          {items.map((item) => (
            <li key={item.titleRef}>
              <Link
                to="/catalog"
                search={{ ref: item.titleRef }}
                className="group block rounded-card outline-none focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-highlight"
              >
                <PickPoster
                  pick={item}
                  className="w-full shadow-soft ring-highlight transition-shadow duration-(--motion-fast) group-hover:ring-2"
                />
                <p className="mt-2 truncate font-medium">{item.name}</p>
                <p className="text-sm text-fg-muted">
                  {[item.year, item.kind === 'movie' ? 'Movie' : 'Show'].filter((part) => part !== undefined).join(' · ')}
                </p>
              </Link>
            </li>
          ))}
        </ul>
      )}

      {settled && items.length === 0 && (
        <p className="mt-4 text-fg-muted">Nothing else in the catalog matches “{query}”.</p>
      )}

      {results.isError && (
        <div role="alert" className="mt-4 flex flex-col items-start gap-2">
          <p>{results.error.problem.title}</p>
          <p className="text-fg-muted">{results.error.problem.action}</p>
          <button type="button" onClick={() => void results.refetch()} className={linkClass}>
            Try again
          </button>
        </div>
      )}
    </section>
  );
}
