import { useQueryClient } from '@tanstack/react-query';
import { useId, useState, type SubmitEvent } from 'react';
import {
  getGetBitrateTiersQueryKey,
  getListQualityProfilesQueryKey,
  useDeleteQualityProfile,
  useGetBitrateTiers,
  useListQualityProfiles,
  useSetBitrateTiers,
  useUpdateQualityProfile,
} from '../api/mediaman';
import type { BitrateTierRow, QualityProfile } from '../api/mediaman.schemas';
import { hasPermission, useAccount } from '../lib/account';
import { filterSummary } from '../lib/releaseRanking';
import { ProblemAlert } from './FixMatchDialog';
import { Field, FieldError, type FieldErrors } from './FormField';
import { buttonClass, inputClass } from './formClasses';

const bounds = ['medium', 'high', 'max'] as const;
type Bound = (typeof bounds)[number];
const boundLabels: Record<Bound, string> = { medium: 'Medium from', high: 'High from', max: 'Max above' };

// Fields stay text while editing so a cleared field can stay blank; parsed on save.
type TierDraft = { resolution: BitrateTierRow['resolution'] } & Record<Bound, string>;
const toDraft = (r: BitrateTierRow): TierDraft => ({
  resolution: r.resolution,
  medium: String(r.medium),
  high: String(r.high),
  max: String(r.max),
});
const parse = (v: string) => (v.trim() === '' ? NaN : Number(v));

function TierTable() {
  const queryClient = useQueryClient();
  const tiers = useGetBitrateTiers();
  const save = useSetBitrateTiers();
  const [draft, setDraft] = useState<TierDraft[]>();
  const [errors, setErrors] = useState<FieldErrors>({});
  const rows = draft ?? tiers.data?.rows.map(toDraft) ?? [];

  const send = (next: BitrateTierRow[]) => {
    setErrors({});
    save.mutate(
      { data: { rows: next } },
      {
        onSuccess: (saved) => {
          queryClient.setQueryData(getGetBitrateTiersQueryKey(), saved);
          setDraft(undefined);
        },
        onError: (error) => {
          setErrors(error.problem.errors ?? {});
        },
      },
    );
  };

  const onSubmit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    const parsed = rows.map((r) => ({ resolution: r.resolution, medium: parse(r.medium), high: parse(r.high), max: parse(r.max) }));
    const blank = parsed.filter((r) => bounds.some((b) => !Number.isFinite(r[b])));
    if (blank.length > 0) {
      setErrors(Object.fromEntries(blank.map((r) => [`rows.${r.resolution}`, ['Enter a number for each tier']])));
      return;
    }
    send(parsed);
  };

  const unshown = save.isError && save.error.problem.errors === undefined ? save.error : undefined;

  return (
    <div className="flex flex-col gap-3 rounded-card bg-surface p-4">
      <h3 className="font-medium">Bitrate tiers</h3>
      <p className="text-sm text-fg-muted">
        Where each tier starts, in GB per hour of runtime. Below Medium is Low. Get sorts releases into these tiers.
      </p>
      {tiers.isPending && <p role="status">Loading the tier table…</p>}
      {tiers.isError && <ProblemAlert error={tiers.error} />}
      {tiers.isSuccess && (
        <form onSubmit={onSubmit} className="flex flex-col gap-3" noValidate>
          <table className="text-sm">
            <thead>
              <tr className="text-left text-fg-muted">
                <th className="py-1 pr-3 font-normal">Resolution</th>
                {bounds.map((b) => (
                  <th key={b} className="py-1 pr-3 font-normal">
                    {boundLabels[b]}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {rows.map((row, i) => (
                <TierRow
                  key={row.resolution}
                  row={row}
                  errors={errors[`rows.${row.resolution}`]}
                  onChange={(next) => {
                    setDraft(rows.map((r, j) => (j === i ? next : r)));
                  }}
                />
              ))}
            </tbody>
          </table>
          <div className="flex flex-wrap gap-2">
            <button type="submit" disabled={save.isPending} className={`${buttonClass} bg-highlight text-bg`}>
              Save tiers
            </button>
            <button
              type="button"
              disabled={save.isPending}
              onClick={() => {
                send(tiers.data.defaults);
              }}
              className={`${buttonClass} bg-bg`}
            >
              Reset to defaults
            </button>
          </div>
          {unshown !== undefined && <ProblemAlert error={unshown} />}
        </form>
      )}
    </div>
  );
}

function TierRow({
  row,
  errors,
  onChange,
}: {
  row: TierDraft;
  errors: string[] | undefined;
  onChange: (row: TierDraft) => void;
}) {
  return (
    <>
      <tr>
        <th scope="row" className="py-1 pr-3 text-left font-normal">
          {row.resolution}
        </th>
        {bounds.map((b) => (
          <td key={b} className="py-1 pr-3">
            <input
              type="number"
              min={0}
              max={1000}
              step={0.1}
              aria-label={`${row.resolution} ${boundLabels[b]} (GB per hour)`}
              aria-invalid={errors !== undefined}
              value={row[b]}
              onChange={(e) => {
                onChange({ ...row, [b]: e.target.value });
              }}
              className={`${inputClass} w-24`}
            />
          </td>
        ))}
      </tr>
      {errors !== undefined && (
        <tr>
          <td colSpan={4}>
            <FieldError messages={errors.map((m) => `${row.resolution}: ${m}`)} />
          </td>
        </tr>
      )}
    </>
  );
}

function ProfileItem({ profile }: { profile: QualityProfile }) {
  const queryClient = useQueryClient();
  const update = useUpdateQualityProfile();
  const remove = useDeleteQualityProfile();
  const [name, setName] = useState<string>();
  const [errors, setErrors] = useState<FieldErrors>({});
  const [confirmingDelete, setConfirmingDelete] = useState(false);
  const confirmId = useId();
  const refresh =() => queryClient.invalidateQueries({ queryKey: getListQualityProfilesQueryKey() });

  const onRename = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    setErrors({});
    update.mutate(
      { profileId: profile.id, data: { name: name ?? '', filter: profile.filter } },
      {
        onSuccess: () => {
          setName(undefined);
          void refresh();
        },
        onError: (error) => {
          setErrors(error.problem.errors ?? {});
        },
      },
    );
  };

  const problem = update.isError && update.error.problem.errors === undefined ? update.error : remove.error;

  return (
    <li className="flex flex-col gap-2 rounded-card bg-bg p-3">
      {name === undefined ? (
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex flex-col">
            <span>{profile.name}</span>
            <span className="text-sm text-fg-muted">{filterSummary(profile.filter)}</span>
          </div>
          <div className="flex gap-2">
            <button
              type="button"
              aria-label={`Rename ${profile.name}`}
              onClick={() => {
                update.reset();
                setName(profile.name);
              }}
              className={`${buttonClass} bg-surface`}
            >
              Rename
            </button>
            <button
              type="button"
              aria-label={`Delete ${profile.name}`}
              onClick={() => {
                setConfirmingDelete(true);
              }}
              className={`${buttonClass} bg-surface`}
            >
              Delete
            </button>
          </div>
        </div>
      ) : (
        <form onSubmit={onRename} className="flex flex-col gap-2" noValidate>
          <Field label="Profile name" field="name" errors={errors}>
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
            <button type="submit" disabled={update.isPending} className={`${buttonClass} bg-highlight text-bg`}>
              Save name
            </button>
            <button
              type="button"
              onClick={() => {
                setName(undefined);
                setErrors({});
              }}
              className={`${buttonClass} bg-surface`}
            >
              Cancel
            </button>
          </div>
        </form>
      )}
      {confirmingDelete && (
        <div role="alertdialog" aria-labelledby={confirmId} className="flex flex-col gap-2 rounded-card bg-surface p-3">
          <p id={confirmId}>Delete the profile {profile.name}? Its saved chips are lost.</p>
          <div className="flex gap-2">
            <button
              type="button"
              disabled={remove.isPending}
              onClick={() => {
                remove.mutate({ profileId: profile.id }, { onSuccess: () => void refresh() });
              }}
              className={`${buttonClass} bg-highlight text-bg`}
            >
              Delete profile
            </button>
            <button
              type="button"
              onClick={() => {
                setConfirmingDelete(false);
              }}
              className={`${buttonClass} bg-bg`}
            >
              Keep it
            </button>
          </div>
        </div>
      )}
      {problem != null && <ProblemAlert error={problem} />}
    </li>
  );
}

function SavedProfiles() {
  const profiles = useListQualityProfiles();
  return (
    <div className="flex flex-col gap-3 rounded-card bg-surface p-4">
      <h3 className="font-medium">Your saved profiles</h3>
      {profiles.isPending && <p role="status">Loading your profiles…</p>}
      {profiles.isError && <ProblemAlert error={profiles.error} />}
      {profiles.data?.items.length === 0 && (
        <p className="text-sm text-fg-muted">
          No saved profiles yet. In the Get dialog, pick the chips you like, then choose Save as profile.
        </p>
      )}
      {profiles.data !== undefined && profiles.data.items.length > 0 && (
        <ul aria-label="Saved profiles" className="flex flex-col gap-2">
          {profiles.data.items.map((p) => (
            <ProfileItem key={p.id} profile={p} />
          ))}
        </ul>
      )}
    </div>
  );
}

/** Settings → Quality: the tier table (`settings.manage`) and the user's own saved profiles (SPEC §8 quality, §11). */
export function QualitySettings() {
  const account = useAccount();
  return (
    <section aria-labelledby="quality-heading" className="flex flex-col gap-4">
      <h2 id="quality-heading" className="text-xl font-semibold">
        Quality
      </h2>
      {hasPermission(account.data, 'settings.manage') && <TierTable />}
      <SavedProfiles />
    </section>
  );
}
