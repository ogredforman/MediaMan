import { Link } from '@tanstack/react-router';
import type { ApiError } from '../lib/http';

/** Small pieces shared by the library and catalog title pages. */

export function Chip({ children }: { children: string }) {
  return <li className="rounded-card bg-bg px-2 py-0.5 text-xs text-highlight">{children}</li>;
}

export function LoadError({ error, onRetry }: { error: ApiError; onRetry: () => void }) {
  const { problem } = error;
  return (
    <div role="alert" className="flex flex-col items-start gap-2 p-8">
      <p className="text-lg">{problem.title}</p>
      {problem.detail !== undefined && <p className="text-fg-muted">{problem.detail}</p>}
      {problem.action !== undefined && <p className="text-fg-muted">{problem.action}</p>}
      {error.status === 404 ? (
        <div className="flex gap-3">
          <Link to="/movies" className="rounded-card bg-surface px-3 py-1 shadow-soft hover:text-highlight">
            Go to Movies
          </Link>
          <Link to="/shows" className="rounded-card bg-surface px-3 py-1 shadow-soft hover:text-highlight">
            Go to Shows
          </Link>
        </div>
      ) : (
        <button
          type="button"
          onClick={onRetry}
          className="rounded-card bg-surface px-3 py-1 shadow-soft hover:text-highlight"
        >
          Try again
        </button>
      )}
    </div>
  );
}
