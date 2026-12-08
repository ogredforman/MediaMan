import { useQueryClient } from '@tanstack/react-query';
import { useId, useState, type ReactNode, type SubmitEvent } from 'react';
import { AdvancedSearchLink } from './AdvancedSearch';
import {
  getGetIndexerSettingsQueryKey,
  getListIndexerDefinitionsQueryKey,
  getListIndexersQueryKey,
  useCreateIndexer,
  useDeleteIndexer,
  useGetIndexerSettings,
  useImportIndexerDefinitions,
  useListIndexerDefinitions,
  useListIndexers,
  useSetIndexerSettings,
  useTestIndexer,
  useUpdateIndexer,
} from '../api/mediaman';
import type {
  DefinitionImportResult,
  Indexer,
  IndexerDefinition,
  IndexerDefinitionSetting,
  Problem,
} from '../api/mediaman.schemas';
import { Field, FieldError, type FieldErrors } from './FormField';
import { buttonClass, inputClass } from './formClasses';

type HealthStatus = NonNullable<Indexer['health']>['status'];

const healthLabels: Record<HealthStatus, string> = {
  unknown: 'Not tested yet',
  healthy: 'Working',
  degraded: 'Working, but found nothing',
  failing: 'Failing',
};

// The server's secret settings (contract `createIndexer`): stored encrypted, never sent back.
const secretNames = new Set(['apikey', 'api_key', 'cookie', 'passkey', 'pin', 'token', 'sid']);
const isSecret = (setting: IndexerDefinitionSetting) =>
  setting.type === 'password' || secretNames.has(setting.name.toLowerCase());
// `info`, `info_flaresolverr`, `info_cookie`…: notes, not values; the server rejects them as settings.
const isInfo = (setting: IndexerDefinitionSetting) => setting.type.startsWith('info');
const flareSolverrNote =
  'This site may sit behind a Cloudflare check. If its searches fail, set the FlareSolverr address below and turn on Use FlareSolverr.';

function Note({ title, children }: { title?: string; children?: ReactNode }) {
  return (
    <aside className="rounded-card border-l-2 border-highlight bg-bg px-3 py-2 text-sm text-fg-muted">
      {title !== undefined && <p className="font-medium text-fg">{title}</p>}
      {children !== undefined && <p>{children}</p>}
    </aside>
  );
}

const torznabSettings: IndexerDefinitionSetting[] = [
  { name: 'url', type: 'text', label: 'Feed URL (as Jackett or Prowlarr shows it)' },
  { name: 'apikey', type: 'password', label: 'API key' },
];

const card = 'flex flex-col gap-4 rounded-card bg-surface p-4';
const when = (at: string) => new Date(at).toLocaleString();

function ProblemAlert({ problem }: { problem: Problem | undefined }) {
  if (problem === undefined) return null;
  return (
    <p role="alert">
      {problem.title} {problem.action}
    </p>
  );
}

/**
 * Settings → Indexers (SPEC §8 indexers [M], §11): import Cardigann definitions in one click, the indexers with their
 * health, adding a site from a definition or a Torznab feed, and the FlareSolverr address.
 */
export function IndexerSettings() {
  return (
    <section aria-labelledby="indexers-heading" className="flex flex-col gap-4">
      <div className="flex items-baseline justify-between gap-4">
        <h2 id="indexers-heading" className="text-xl font-semibold">
          Indexers
        </h2>
        <AdvancedSearchLink />
      </div>
      <Definitions />
      <Indexers />
      <FlareSolverr />
    </section>
  );
}

function Definitions() {
  const queryClient = useQueryClient();
  const definitions = useListIndexerDefinitions();
  const importDefinitions = useImportIndexerDefinitions();
  const [url, setUrl] = useState('');
  const [errors, setErrors] = useState<FieldErrors>({});
  const [result, setResult] = useState<DefinitionImportResult>();

  const run = (from?: string) => {
    setErrors({});
    setResult(undefined);
    importDefinitions.mutate(
      { data: from === undefined ? {} : { url: from } },
      {
        onSuccess: (imported) => {
          setResult(imported);
          setUrl('');
          void queryClient.invalidateQueries({ queryKey: getListIndexerDefinitionsQueryKey() });
        },
        onError: (error) => {
          if (error.problem.errors?.url !== undefined) setErrors(error.problem.errors);
        },
      },
    );
  };

  const onSubmit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (url.trim() === '') {
      setErrors({ url: ['Enter the address of a zip of definitions or a single .yml file.'] });
      return;
    }
    run(url.trim());
  };

  const pending = importDefinitions.isPending;
  const unshown =
    importDefinitions.isError && importDefinitions.error.problem.errors?.url === undefined
      ? importDefinitions.error.problem
      : undefined;
  const count = definitions.data?.items.length;

  return (
    <div className={card}>
      <h3 className="font-medium">Definitions</h3>
      <p className="text-sm text-fg-muted">
        Definitions tell MediaMan how to search each site. Import the community package in one click; importing again
        updates it.
      </p>
      <ProblemAlert problem={definitions.error?.problem} />
      {count !== undefined && (
        <p className="text-sm">
          {count === 0 ? 'No definitions imported yet.' : `${String(count)} ${count === 1 ? 'definition' : 'definitions'} imported.`}
        </p>
      )}
      <div>
        <button
          type="button"
          disabled={pending}
          onClick={() => {
            run();
          }}
          className={`${buttonClass} bg-highlight text-bg`}
        >
          {pending ? 'Importing…' : 'Import community definitions'}
        </button>
      </div>
      <form aria-label="Import definitions from a URL" onSubmit={onSubmit} noValidate className="flex flex-col gap-3">
        <Field label="Or import from a URL" field="url" errors={errors} hint="A zip of .yml definitions, or one .yml file.">
          <input
            type="url"
            value={url}
            onChange={(e) => {
              setUrl(e.target.value);
            }}
            className={inputClass}
          />
        </Field>
        <div>
          <button type="submit" disabled={pending} className={`${buttonClass} bg-bg`}>
            Import from URL
          </button>
        </div>
      </form>
      {result !== undefined && (
        <div role="status" className="flex flex-col gap-1 text-sm">
          <p>
            Imported: {result.added} added, {result.updated} updated, {result.unchanged} unchanged.
          </p>
          {result.skipped.length > 0 && (
            <>
              <p>{result.skipped.length} couldn't be used and were skipped:</p>
              <ul className="list-disc pl-5 text-fg-muted">
                {result.skipped.map((s) => (
                  <li key={s.key}>
                    {s.key}: {s.reason}
                  </li>
                ))}
              </ul>
            </>
          )}
        </div>
      )}
      <ProblemAlert problem={unshown} />
    </div>
  );
}

function Indexers() {
  const indexers = useListIndexers();
  const definitions = useListIndexerDefinitions();
  const [adding, setAdding] = useState(false);
  const defs = definitions.data?.items ?? [];
  const items = indexers.data?.items;

  return (
    <div className={card}>
      <h3 className="font-medium">Your indexers</h3>
      {indexers.isPending && <p role="status">Loading your indexers…</p>}
      <ProblemAlert problem={indexers.error?.problem} />
      {items?.length === 0 && (
        <p className="text-sm text-fg-muted">
          No indexers yet. Import definitions, then add a site you use, or a Torznab feed from Jackett or Prowlarr.
        </p>
      )}
      {items !== undefined && items.length > 0 && (
        <ul className="flex flex-col gap-3">
          {items.map((indexer) => (
            <IndexerRow key={indexer.id} indexer={indexer} definitions={defs} />
          ))}
        </ul>
      )}
      {adding ? (
        <IndexerForm
          definitions={defs}
          onDone={() => {
            setAdding(false);
          }}
        />
      ) : (
        <div>
          <button
            type="button"
            onClick={() => {
              setAdding(true);
            }}
            className={`${buttonClass} bg-highlight text-bg`}
          >
            Add indexer
          </button>
        </div>
      )}
    </div>
  );
}

function IndexerRow({ indexer, definitions }: { indexer: Indexer; definitions: IndexerDefinition[] }) {
  const queryClient = useQueryClient();
  const refresh = () => queryClient.invalidateQueries({ queryKey: getListIndexersQueryKey() });
  const test = useTestIndexer({ mutation: { onSuccess: refresh } });
  const update = useUpdateIndexer({ mutation: { onSuccess: refresh } });
  const remove = useDeleteIndexer({ mutation: { onSuccess: refresh } });
  const [editing, setEditing] = useState(false);
  const [confirmingDelete, setConfirmingDelete] = useState(false);
  const headingId = useId();

  const health = indexer.health;
  const busy = test.isPending || update.isPending || remove.isPending;
  const problem = test.error?.problem ?? update.error?.problem ?? remove.error?.problem;
  const indexerId = indexer.id;

  return (
    <li aria-labelledby={headingId} className="flex flex-col gap-2 rounded-card bg-bg p-3">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h4 id={headingId} className="font-medium">
          {indexer.name}
        </h4>
        <span className="text-sm text-fg-muted">
          {indexer.type === 'torznab' ? 'Torznab feed' : (indexer.definitionKey ?? 'Definition removed')}
        </span>
      </div>
      <p className="text-sm">
        <span className={health?.status === 'failing' ? 'text-highlight' : undefined}>
          {healthLabels[health?.status ?? 'unknown']}
        </span>
        {health?.message !== undefined && <span className="text-fg-muted">: {health.message}</span>}
      </p>
      {health?.lastSuccessAt !== undefined && (
        <p className="text-xs text-fg-muted">Last worked {when(health.lastSuccessAt)}</p>
      )}
      {health?.lastError !== undefined && (
        <p className="text-xs text-fg-muted">
          Last error{health.lastErrorAt !== undefined && ` ${when(health.lastErrorAt)}`}: {health.lastError}
        </p>
      )}
      <div className="flex flex-wrap items-center gap-4 text-sm">
        <label className="flex items-center gap-2">
          <input
            type="checkbox"
            checked={indexer.enabled}
            disabled={busy}
            onChange={(e) => {
              update.mutate({ indexerId, data: { enabled: e.target.checked } });
            }}
          />
          Enabled
        </label>
        <label className="flex items-center gap-2">
          <input
            type="checkbox"
            checked={indexer.useFlareSolverr}
            disabled={busy}
            onChange={(e) => {
              update.mutate({ indexerId, data: { useFlareSolverr: e.target.checked } });
            }}
          />
          Use FlareSolverr
        </label>
      </div>
      <div className="flex flex-wrap gap-2">
        <button
          type="button"
          disabled={busy}
          onClick={() => {
            test.mutate({ indexerId });
          }}
          className={`${buttonClass} bg-surface`}
        >
          {test.isPending ? 'Testing…' : 'Test'}
        </button>
        <button
          type="button"
          onClick={() => {
            setEditing(!editing);
          }}
          className={`${buttonClass} bg-surface`}
        >
          {editing ? 'Close' : 'Edit'}
        </button>
        {!confirmingDelete && (
          <button
            type="button"
            disabled={busy}
            onClick={() => {
              setConfirmingDelete(true);
            }}
            className={`${buttonClass} bg-surface`}
          >
            Remove
          </button>
        )}
      </div>
      {confirmingDelete && (
        <div role="alertdialog" aria-label={`Remove ${indexer.name}`} className="flex flex-col gap-2 rounded-card bg-surface p-3">
          <p>Remove {indexer.name}? Its saved settings, sign-in details included, are deleted. Downloads stay.</p>
          <div className="flex gap-2">
            <button
              type="button"
              disabled={busy}
              onClick={() => {
                remove.mutate({ indexerId });
              }}
              className={`${buttonClass} bg-highlight text-bg`}
            >
              Remove indexer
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
      {editing && (
        <IndexerForm
          indexer={indexer}
          definitions={definitions}
          onDone={() => {
            setEditing(false);
          }}
        />
      )}
      <ProblemAlert problem={problem} />
    </li>
  );
}

/** Adds an indexer, or with `indexer` edits its name and settings; the fields are the ones its definition declares. */
function IndexerForm({
  indexer,
  definitions,
  onDone,
}: {
  indexer?: Indexer;
  definitions: IndexerDefinition[];
  onDone: () => void;
}) {
  const queryClient = useQueryClient();
  const create = useCreateIndexer();
  const update = useUpdateIndexer();
  const [source, setSource] = useState(
    indexer === undefined ? '' : indexer.type === 'torznab' ? 'torznab' : (indexer.definitionId ?? ''),
  );
  const [name, setName] = useState(indexer?.name ?? '');
  const [values, setValues] = useState<Record<string, string>>(indexer?.settings ?? {});
  const [useFlareSolverr, setUseFlareSolverr] = useState(false);
  const [errors, setErrors] = useState<FieldErrors>({});
  const [cleared, setCleared] = useState<Set<string>>(new Set());

  const fields = source === 'torznab' ? torznabSettings : (definitions.find((d) => d.id === source)?.settings ?? []);
  // A select with no default shows its first option, so that is what gets sent.
  const valueOf = (s: IndexerDefinitionSetting) =>
    values[s.name] ??
    (isSecret(s) ? '' : (s.default ?? (s.type === 'select' ? Object.keys(s.options ?? {})[0] : undefined) ?? ''));
  const pending = create.isPending || update.isPending;
  const failed = create.error ?? update.error;
  // An invalid problem with no field errors has nowhere else to show.
  const unshown =
    failed !== null && (failed.problem.code !== 'indexers.invalid' || failed.problem.errors === undefined)
      ? failed.problem
      : undefined;

  const handlers = {
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: getListIndexersQueryKey() });
      onDone();
    },
    onError: (error: { problem: Problem }) => {
      if (error.problem.code === 'indexers.invalid' && error.problem.errors !== undefined) setErrors(error.problem.errors);
    },
  };

  const onSubmit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    const found: FieldErrors = {};
    if (name.trim() === '') found.name = ['Give the indexer a name.'];
    // An edit has no Site field; an indexer whose definition was removed has no source but still saves.
    if (indexer === undefined && source === '') found.definitionId = ['Choose a site, or Torznab feed.'];
    setErrors(found);
    if (Object.keys(found).length > 0) return;

    // A secret left blank isn't sent, so an edit keeps the saved one; an explicit clear sends '' (contract `updateIndexer`).
    const settings = Object.fromEntries(
      fields
        .filter((s) => !isInfo(s) && !(isSecret(s) && valueOf(s) === '' && !cleared.has(s.name)))
        .map((s) => [s.name, valueOf(s)]),
    );
    if (indexer === undefined) {
      const torznab = source === 'torznab';
      create.mutate(
        {
          data: {
            name: name.trim(),
            type: torznab ? 'torznab' : 'cardigann',
            definitionId: torznab ? undefined : source,
            settings,
            useFlareSolverr,
          },
        },
        handlers,
      );
    } else {
      // Without its definition's fields (removed, or not loaded) sending settings would wipe the saved ones.
      update.mutate(
        { indexerId: indexer.id, data: { name: name.trim(), settings: fields.length > 0 ? settings : undefined } },
        handlers,
      );
    }
  };

  return (
    <form
      aria-label={indexer === undefined ? 'Add indexer' : `Edit ${indexer.name}`}
      onSubmit={onSubmit}
      noValidate
      className="flex flex-col gap-3 rounded-card bg-bg p-3"
    >
      {indexer === undefined ? (
        <Field label="Site" field="definitionId" errors={errors}>
          <select
            value={source}
            onChange={(e) => {
              const picked = e.target.value;
              setSource(picked);
              setValues({});
              setErrors({});
              if (name === '') setName(definitions.find((d) => d.id === picked)?.name ?? '');
            }}
            className={inputClass}
          >
            <option value="">Choose a site…</option>
            <option value="torznab">Torznab feed (Jackett or Prowlarr)</option>
            {definitions.map((d) => (
              <option key={d.id} value={d.id}>
                {d.name}
              </option>
            ))}
          </select>
        </Field>
      ) : (
        fields.length === 0 &&
        indexer.type === 'cardigann' && (
          <p className="text-sm text-fg-muted">
            This indexer's definition isn't imported. Import definitions again to change its settings.
          </p>
        )
      )}
      <Field label="Name" field="name" errors={errors}>
        <input
          value={name}
          onChange={(e) => {
            setName(e.target.value);
          }}
          className={inputClass}
        />
      </Field>
      {/* The FlareSolverr note goes beside its checkbox, not where the definition lists it. */}
      {fields
        .filter((s) => s.type !== 'info_flaresolverr')
        .map((setting) => (
          <SettingField
            key={setting.name}
            setting={setting}
            value={valueOf(setting)}
            saved={indexer?.secretsSet.includes(setting.name) === true}
            cleared={cleared.has(setting.name)}
            errors={errors}
            onChange={(value) => {
              setValues({ ...values, [setting.name]: value });
            }}
            onClear={() => {
              setCleared(new Set(cleared).add(setting.name));
            }}
          />
        ))}
      {fields.some((s) => s.type === 'info_flaresolverr') && <Note>{flareSolverrNote}</Note>}
      {indexer === undefined && (
        <label className="flex items-center gap-2 text-sm">
          <input
            type="checkbox"
            checked={useFlareSolverr}
            onChange={(e) => {
              setUseFlareSolverr(e.target.checked);
            }}
          />
          Use FlareSolverr
        </label>
      )}
      <div className="flex gap-2">
        <button type="submit" disabled={pending} className={`${buttonClass} bg-highlight text-bg`}>
          {indexer === undefined ? 'Add' : 'Save'}
        </button>
        <button type="button" onClick={onDone} className={`${buttonClass} bg-surface`}>
          Cancel
        </button>
      </div>
      <ProblemAlert problem={unshown} />
    </form>
  );
}

function SettingField({
  setting,
  value,
  saved,
  cleared,
  errors,
  onChange,
  onClear,
}: {
  setting: IndexerDefinitionSetting;
  value: string;
  saved: boolean;
  cleared: boolean;
  errors: FieldErrors;
  onChange: (value: string) => void;
  onClear: () => void;
}) {
  const label = setting.label ?? setting.name;
  const field = `settings.${setting.name}`;
  if (isInfo(setting)) {
    // Definitions write their notes as HTML; parsed inertly (scripts don't run) and shown as text, so entities decode.
    const note =
      setting.default === undefined
        ? undefined
        : new DOMParser().parseFromString(setting.default, 'text/html').body.textContent;
    // A built-in note (`info_cookie`…) with neither label nor text has nothing to show but its key.
    if (setting.label === undefined && note === undefined) return null;
    return <Note title={setting.label}>{note}</Note>;
  }
  if (setting.type === 'checkbox') {
    return (
      <div>
        <label className="flex items-center gap-2 text-sm">
          <input
            type="checkbox"
            checked={value === 'true'}
            onChange={(e) => {
              onChange(e.target.checked ? 'true' : 'false');
            }}
          />
          {label}
        </label>
        <FieldError messages={errors[field]} />
      </div>
    );
  }
  if (setting.type === 'select') {
    return (
      <Field label={label} field={field} errors={errors}>
        <select
          value={value}
          onChange={(e) => {
            onChange(e.target.value);
          }}
          className={inputClass}
        >
          {Object.entries(setting.options ?? {}).map(([option, optionLabel]) => (
            <option key={option} value={option}>
              {optionLabel}
            </option>
          ))}
        </select>
      </Field>
    );
  }
  const secret = isSecret(setting);
  return (
    <Field
      label={label}
      field={field}
      errors={errors}
      hint={
        !secret
          ? undefined
          : cleared && value === ''
            ? 'Removed when you save.'
            : saved
              ? 'Saved. Leave blank to keep it.'
              : 'Stored encrypted and never shown again.'
      }
      action={
        secret && saved && !cleared ? (
          <button type="button" onClick={onClear} className={`${buttonClass} bg-surface`}>
            Clear saved value
          </button>
        ) : undefined
      }
    >
      <input
        type={secret ? 'password' : 'text'}
        autoComplete="off"
        value={value}
        onChange={(e) => {
          onChange(e.target.value);
        }}
        className={inputClass}
      />
    </Field>
  );
}

function FlareSolverr() {
  const settings = useGetIndexerSettings();
  return (
    <div className={card}>
      <h3 className="font-medium">FlareSolverr</h3>
      <p className="text-sm text-fg-muted">
        Some sites sit behind a Cloudflare check. FlareSolverr, run separately, gets past it for the indexers with "Use
        FlareSolverr" on.
      </p>
      {settings.isPending && <p role="status">Loading…</p>}
      <ProblemAlert problem={settings.error?.problem} />
      {settings.isSuccess && (
        // Keyed on the saved address, so the field starts from it again after each save.
        <FlareSolverrForm key={settings.data.flareSolverrUrl ?? ''} saved={settings.data.flareSolverrUrl ?? ''} />
      )}
    </div>
  );
}

function FlareSolverrForm({ saved }: { saved: string }) {
  const queryClient = useQueryClient();
  const save = useSetIndexerSettings();
  const [url, setUrl] = useState(saved);
  const [errors, setErrors] = useState<FieldErrors>({});

  const send = (flareSolverrUrl: string) => {
    setErrors({});
    save.mutate(
      { data: { flareSolverrUrl } },
      {
        onSuccess: (next) => {
          queryClient.setQueryData(getGetIndexerSettingsQueryKey(), next);
        },
        onError: (error) => {
          if (error.problem.errors?.flareSolverrUrl !== undefined) setErrors(error.problem.errors);
        },
      },
    );
  };

  const unshown =
    save.isError && save.error.problem.errors?.flareSolverrUrl === undefined ? save.error.problem : undefined;

  return (
    <form
      aria-label="FlareSolverr"
      noValidate
      onSubmit={(event) => {
        event.preventDefault();
        send(url.trim());
      }}
      className="flex flex-col gap-3"
    >
      <Field label="FlareSolverr address" field="flareSolverrUrl" errors={errors} hint="For example http://localhost:8191">
        <input
          type="url"
          value={url}
          onChange={(e) => {
            setUrl(e.target.value);
          }}
          className={inputClass}
        />
      </Field>
      <div className="flex gap-2">
        <button type="submit" disabled={save.isPending} className={`${buttonClass} bg-highlight text-bg`}>
          Save address
        </button>
        {saved !== '' && (
          <button
            type="button"
            disabled={save.isPending}
            onClick={() => {
              send('');
            }}
            className={`${buttonClass} bg-bg`}
          >
            Clear
          </button>
        )}
      </div>
      <ProblemAlert problem={unshown} />
    </form>
  );
}
