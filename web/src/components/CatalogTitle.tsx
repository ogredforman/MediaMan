import { Link } from '@tanstack/react-router';
import { useState } from 'react';
import { useGetCatalogTitle } from '../api/mediaman';
import type { CatalogSeason, CatalogTitleDetail } from '../api/mediaman.schemas';
import { hasPermission, useAccount } from '../lib/account';
import { heroTint } from '../lib/heroTint';
import { formatDuration } from '../lib/mediaFormat';
import { BackButton } from './BackButton';
import { PickPoster } from './FixMatchDialog';
import { GetDialog } from './GetDialog';
import { Chip, LoadError } from './TitleParts';
import { buttonClass } from './formClasses';

function seasonName(season: CatalogSeason): string {
  return season.name ?? (season.number === 0 ? 'Specials' : `Season ${String(season.number)}`);
}

function Hero({ title }: { title: CatalogTitleDetail }) {
  const account = useAccount().data;
  const [getting, setGetting] = useState(false);
  const facts = [
    title.year === undefined ? undefined : String(title.year),
    title.runtimeMinutes === undefined ? undefined : formatDuration(title.runtimeMinutes),
    title.rating === undefined ? undefined : `${title.rating.toFixed(1)}/10`,
  ].filter((fact): fact is string => fact !== undefined);
  // Provider artwork is loaded straight from the provider, https only (as PickPoster does).
  const backdrop = title.backdropUrl?.startsWith('https://') ? title.backdropUrl : undefined;

  return (
    <div className="relative isolate overflow-hidden" style={heroTint()}>
      {backdrop !== undefined && (
        <img src={backdrop} alt="" className="absolute inset-0 -z-20 h-full w-full object-cover opacity-60" />
      )}
      <div
        aria-hidden="true"
        className="absolute inset-0 -z-10 bg-[linear-gradient(to_top,var(--color-bg)_5%,color-mix(in_srgb,var(--color-bg)_70%,transparent)_55%,color-mix(in_srgb,var(--tint)_35%,transparent))]"
      />
      <BackButton className="absolute top-6 left-8" />
      <div className="flex items-end gap-8 px-8 pt-40 pb-8">
        <PickPoster pick={title} className="hidden w-44 shadow-soft sm:block" />
        <div className="flex max-w-3xl flex-col gap-3">
          <h1 id="catalog-title-heading" className="text-4xl font-bold">
            {title.name}
          </h1>
          {facts.length > 0 && (
            <ul aria-label="Details" className="flex flex-wrap gap-x-4 text-fg-muted">
              {facts.map((fact) => (
                <li key={fact}>{fact}</li>
              ))}
            </ul>
          )}
          {title.genres.length > 0 && (
            <ul aria-label="Genres" className="flex flex-wrap gap-2">
              {title.genres.map((genre) => (
                <Chip key={genre}>{genre}</Chip>
              ))}
            </ul>
          )}
          {title.overview !== undefined && <p className="text-fg">{title.overview}</p>}
          {title.libraryTitleId === undefined ? (
            <p className="text-fg-muted">Not in your library.</p>
          ) : (
            <div>
              <Link to="/titles/$titleId" params={{ titleId: title.libraryTitleId }} className={buttonClass}>
                Open in your library
              </Link>
            </div>
          )}
          {hasPermission(account, 'downloads.create') && (
            <div>
              <button
                type="button"
                onClick={() => {
                  setGetting(true);
                }}
                className={`${buttonClass} bg-highlight text-bg`}
              >
                Get
              </button>
            </div>
          )}
          {getting && (
            <GetDialog
              title={title}
              onClose={() => {
                setGetting(false);
              }}
            />
          )}
        </div>
      </div>
    </div>
  );
}

/** A catalog title's page, for titles found in search whether or not they're in the library (SPEC §7.6, §11). */
export function CatalogTitle({ titleRef }: { titleRef: string }) {
  const title = useGetCatalogTitle({ ref: titleRef });

  if (title.isPending) {
    return (
      <p role="status" className="p-8 text-fg-muted">
        Loading title…
      </p>
    );
  }
  if (title.isError) {
    return (
      <LoadError
        error={title.error}
        onRetry={() => {
          void title.refetch();
        }}
      />
    );
  }

  const data = title.data;
  return (
    <article aria-labelledby="catalog-title-heading">
      <Hero title={data} />
      {data.seasons !== undefined && data.seasons.length > 0 && (
        <section aria-labelledby="catalog-seasons-heading" className="px-8 pb-12">
          <h2 id="catalog-seasons-heading" className="text-xl font-semibold">
            Seasons
          </h2>
          <ul aria-label="Seasons" className="mt-3 flex flex-col gap-2">
            {data.seasons.map((season) => (
              <li key={season.number} className="flex justify-between gap-4 rounded-card bg-surface px-4 py-3 shadow-soft">
                <span>{seasonName(season)}</span>
                <span className="text-fg-muted">
                  {season.episodeCount} {season.episodeCount === 1 ? 'episode' : 'episodes'}
                </span>
              </li>
            ))}
          </ul>
        </section>
      )}
    </article>
  );
}
