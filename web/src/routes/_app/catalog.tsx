import { createFileRoute, Link } from '@tanstack/react-router';
import { CatalogTitle } from '../../components/CatalogTitle';

export interface CatalogParams {
  /** The title's provider id, e.g. `tmdb:movie/603`. */
  ref?: string;
}

export const Route = createFileRoute('/_app/catalog')({
  validateSearch: (search: Record<string, unknown>): CatalogParams => ({
    ref: typeof search.ref === 'string' ? search.ref : undefined,
  }),
  component: CatalogRoute,
});

function CatalogRoute() {
  const { ref } = Route.useSearch();
  if (ref === undefined || ref === '') {
    return (
      <p className="p-8 text-fg-muted">
        No title was chosen.{' '}
        <Link to="/search" search={{}} className="text-highlight underline">
          Search for one
        </Link>{' '}
        instead.
      </p>
    );
  }
  // Keyed so moving between titles starts fresh.
  return <CatalogTitle key={ref} titleRef={ref} />;
}
