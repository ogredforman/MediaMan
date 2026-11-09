import { useQueryClient } from '@tanstack/react-query';
import { useId, useState, type SubmitEvent } from 'react';
import {
  getListDownloadsQueryKey,
  useAdoptDownloads,
  useCreateDownload,
  useListDownloads,
  useListLibraries,
  useRemoveDownload,
} from '../api/mediaman';
import type { Download, DownloadState, Library } from '../api/mediaman.schemas';
import { hasPermission, useAccount } from '../lib/account';
import { formatDuration, formatSize } from '../lib/mediaFormat';
import { applyDownloadRemoved, applyDownloadUpdate } from '../lib/useLiveEvents';
import { Modal, ProblemAlert } from './FixMatchDialog';
import { buttonClass, inputClass } from './formClasses';
import { LibraryForm } from './LibrarySettings';

const stateLabels: Record<DownloadState, string> = {
  queued: 'Queued',
  fetchingMetadata: 'Getting torrent details',
  downloading: 'Downloading',
  paused: 'Paused',
  seeding: 'Seeding',
  completed: 'Completed',
  error: 'Stopped by an error',
};

const sections: { label: string; states: DownloadState[]; empty: string }[] = [
  { label: 'Active', states: ['queued', 'fetchingMetadata', 'downloading', 'paused', 'error'], empty: 'Nothing downloading.' },
  { label: 'Seeding', states: ['seeding'], empty: 'Nothing seeding.' },
  { label: 'Completed', states: ['completed'], empty: 'No completed downloads.' },
];

const rate = (bytesPerSecond: number) => `${formatSize(bytesPerSecond)}/s`;

/** The numbers worth a glance for the download's state, e.g. "8.4 GB of 20 GB · ↓ 5.2 MB/s · 39m left · 12 peers". */
function statsOf(d: Download): string {
  const parts =
    d.state === 'seeding' || d.state === 'completed'
      ? [formatSize(d.totalBytes), `ratio ${d.ratio.toFixed(2)}`, d.state === 'seeding' ? `↑ ${rate(d.uploadRateBytesPerSecond)}` : undefined]
      : [
          d.totalBytes > 0 ? `${formatSize(d.downloadedBytes)} of ${formatSize(d.totalBytes)}` : undefined,
          d.state === 'downloading' ? `↓ ${rate(d.downloadRateBytesPerSecond)}` : undefined,
          d.etaSeconds === undefined ? undefined : `${formatDuration(Math.ceil(d.etaSeconds / 60))} left`,
          d.state === 'downloading' ? `${String(d.peers)} peers` : undefined,
        ];
  return parts.filter((p): p is string => p !== undefined).join(' · ');
}

/** The file read as base64, as `CreateDownloadRequest.torrentFile` takes it. */
async function readBase64(file: File): Promise<string> {
  const bytes = new Uint8Array(await file.arrayBuffer());
  let binary = '';
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary);
}

function AddDownload() {
  const queryClient = useQueryClient();
  const magnetId = useId();
  const fileId = useId();
  const [magnet, setMagnet] = useState('');
  const [fileError, setFileError] = useState(false);
  const create = useCreateDownload({
    mutation: {
      onSuccess: (download) => {
        applyDownloadUpdate(queryClient, download);
        setMagnet('');
      },
    },
  });

  const addMagnet = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    setFileError(false);
    if (magnet.trim() !== '') create.mutate({ data: { magnet: magnet.trim() } });
  };

  return (
    <form onSubmit={addMagnet} aria-label="Add a download" className="flex flex-col gap-3 rounded-card bg-surface p-4">
      <div className="flex flex-wrap items-end gap-3">
        <label htmlFor={magnetId} className="flex flex-1 flex-col gap-1">
          <span>Magnet link</span>
          <input
            id={magnetId}
            value={magnet}
            onChange={(event) => { setMagnet(event.target.value); }}
            placeholder="magnet:?xt=urn:btih:…"
            className={inputClass}
          />
        </label>
        <button type="submit" disabled={create.isPending || magnet.trim() === ''} className={`${buttonClass} bg-accent text-fg`}>
          Add
        </button>
        <label htmlFor={fileId} className={`${buttonClass} cursor-pointer bg-bg text-fg focus-within:outline-2 focus-within:outline-highlight`}>
          Choose a .torrent file
          <input
            id={fileId}
            type="file"
            accept=".torrent,application/x-bittorrent"
            disabled={create.isPending}
            className="sr-only"
            onChange={(event) => {
              const file = event.target.files?.[0];
              event.target.value = '';
              setFileError(false);
              if (file !== undefined)
                readBase64(file).then(
                  (torrentFile) => { create.mutate({ data: { torrentFile } }); },
                  () => { setFileError(true); },
                );
            }}
          />
        </label>
      </div>
      {fileError && (
        <p role="alert" className="text-sm text-highlight">
          Couldn't read that .torrent file. Choose it again, or paste its magnet link instead.
        </p>
      )}
      {create.isError && <ProblemAlert error={create.error} />}
    </form>
  );
}

function DownloadRow({ download, onRemove }: { download: Download; onRemove?: () => void }) {
  const percent = Math.round(download.progress * 100);
  return (
    <li aria-label={download.name} className="flex flex-col gap-2 rounded-card bg-surface p-4">
      <div className="flex items-start justify-between gap-4">
        <div className="flex min-w-0 flex-col">
          <span className="truncate font-medium">{download.name}</span>
          <span className="text-sm text-fg-muted">
            {stateLabels[download.state]} · {String(percent)}%{download.error === undefined ? '' : ` · ${download.error}`}
          </span>
        </div>
        {onRemove !== undefined && (
          <button type="button" onClick={onRemove} className={`${buttonClass} bg-bg text-fg focus-visible:outline-2 focus-visible:outline-highlight`}>
            Remove
          </button>
        )}
      </div>
      <div
        role="progressbar"
        aria-label={`${download.name} progress`}
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={percent}
        className="h-1.5 overflow-hidden rounded-full bg-bg"
      >
        <div className="h-full bg-accent transition-[width] duration-(--motion-fast)" style={{ width: `${String(percent)}%` }} />
      </div>
      <span className="text-sm text-fg-muted">{statsOf(download)}</span>
    </li>
  );
}

/** Confirms a remove, naming what goes: the torrent always, its files only when asked. */
function RemoveDialog({ download, onClose }: { download: Download; onClose: () => void }) {
  const queryClient = useQueryClient();
  const [deleteData, setDeleteData] = useState(false);
  const remove = useRemoveDownload({
    mutation: {
      onSuccess: () => {
        applyDownloadRemoved(queryClient, download.id);
        onClose();
      },
    },
  });
  const done = download.state === 'seeding' || download.state === 'completed';
  const stops = download.state === 'seeding' ? 'It stops seeding' : done ? 'It leaves the list' : 'It stops downloading';

  return (
    <Modal title={`Remove ${download.name}?`} onClose={onClose}>
      <label className="flex items-center gap-2">
        <input type="checkbox" checked={deleteData} onChange={(event) => { setDeleteData(event.target.checked); }} />
        Also delete the downloaded files
      </label>
      <p className="text-fg-muted">
        {deleteData
          ? `${stops}, and its ${formatSize(download.downloadedBytes)} of downloaded files are deleted from the download folder. This can't be undone.`
          : `${stops}. Its downloaded files stay in the download folder.`}
      </p>
      {remove.isError && <ProblemAlert error={remove.error} />}
      <button
        type="button"
        disabled={remove.isPending}
        onClick={() => { remove.mutate({ downloadId: download.id, params: { deleteData } }); }}
        className={`${buttonClass} self-start bg-danger text-fg focus-visible:outline-2 focus-visible:outline-highlight`}
      >
        {deleteData ? 'Remove and delete files' : 'Remove'}
      </button>
    </Modal>
  );
}

/**
 * Shown instead of the add form while no Managed library exists: downloads would otherwise land in the data folder
 * and never be imported (SPEC §7.7). Once one is added, the libraries refetch swaps this panel for the add form.
 */
function ManagedLibrarySetup({ canSetUp }: { canSetUp: boolean }) {
  return (
    <section aria-label="Set up where downloads go" className="flex flex-col gap-3">
      <p className="max-w-2xl text-fg-muted">
        Downloads need a Managed library: a folder MediaMan files finished downloads into, so they appear in your
        library. Put the library folder and the download folder on the same drive, so finished files show up right
        away instead of after seeding ends.
      </p>
      {canSetUp ? (
        <LibraryForm library={undefined} managedOnly onDone={() => undefined} />
      ) : (
        <p role="status">Ask an admin to add a Managed library before you download anything.</p>
      )}
    </section>
  );
}

/**
 * Offered while a Managed library exists and downloads saved before it still sit in the data folder: they're imported
 * only when adopted (SPEC §7.7).
 */
function AdoptOffer({ library, count }: { library: Library; count: number }) {
  const queryClient = useQueryClient();
  const adopt = useAdoptDownloads({
    mutation: {
      onSuccess: () => queryClient.invalidateQueries({ queryKey: getListDownloadsQueryKey() }),
    },
  });
  const [dismissed, setDismissed] = useState(false);
  if (dismissed || (count === 0 && adopt.data === undefined)) {
    return null;
  }
  if (adopt.data !== undefined) {
    const { adopted } = adopt.data;
    return (
      <p role="status">
        {adopted === 0
          ? 'These downloads were already imported, so there was nothing to do.'
          : `${String(adopted)} ${adopted === 1 ? 'download goes' : 'downloads go'} into ${library.name}. Finished files appear once its scan ends; the rest follow when they finish.`}
      </p>
    );
  }
  const one = count === 1;
  return (
    <section aria-label="Import earlier downloads" className="flex max-w-2xl flex-col gap-3">
      <p className="text-fg-muted">
        {one ? 'A download sits' : `${String(count)} downloads sit`} in the data folder, saved there before you had a
        Managed library, so {one ? 'it won\'t appear' : 'they won\'t appear'} in your library. Import {one ? 'it' : 'them'}{' '}
        into {library.name}? {one ? 'It keeps' : 'They keep'} seeding where {one ? 'it is' : 'they are'}.
      </p>
      {adopt.isError && <ProblemAlert error={adopt.error} />}
      <div className="flex gap-2">
        <button
          type="button"
          disabled={adopt.isPending}
          onClick={() => {
            adopt.mutate({ libraryId: library.id });
          }}
          className={`${buttonClass} bg-accent text-fg focus-visible:outline-2 focus-visible:outline-highlight`}
        >
          {adopt.isPending ? 'Importing…' : 'Import'}
        </button>
        <button
          type="button"
          onClick={() => {
            setDismissed(true);
          }}
          className={`${buttonClass} bg-bg text-fg focus-visible:outline-2 focus-visible:outline-highlight`}
        >
          Not now
        </button>
      </div>
    </section>
  );
}

/** Downloads (SPEC §11): add by magnet or .torrent, then active, seeding and completed lists, kept live by events. */
export function DownloadsPage() {
  const downloads = useListDownloads();
  const libraries = useListLibraries();
  const account = useAccount().data;
  const canCreate = hasPermission(account, 'downloads.create');
  const canManage = hasPermission(account, 'downloads.manage');
  const noManaged = libraries.data !== undefined && !libraries.data.items.some((l) => l.kind === 'managed');
  const adoptInto = hasPermission(account, 'library.manage') ? libraries.data?.items.find((l) => l.kind === 'managed') : undefined;
  const awaiting = downloads.data?.items.filter((d) => d.awaitingLibrary).length ?? 0;
  const [removing, setRemoving] = useState<Download>();
  const listId = useId();

  return (
    <div className="flex flex-col gap-6 px-8 py-6">
      <h1 className="text-2xl font-semibold">Downloads</h1>
      {canCreate &&
        (libraries.isPending ? (
          <p role="status">Checking your libraries…</p>
        ) : libraries.isError && libraries.data === undefined ? (
          <ProblemAlert error={libraries.error} />
        ) : noManaged ? (
          <ManagedLibrarySetup canSetUp={hasPermission(account, 'library.manage')} />
        ) : (
          <AddDownload />
        ))}
      {adoptInto !== undefined && <AdoptOffer library={adoptInto} count={awaiting} />}
      {downloads.isPending && <p role="status">Loading downloads…</p>}
      {downloads.isError && <ProblemAlert error={downloads.error} />}
      {downloads.data !== undefined &&
        sections.map((section) => {
          const items = downloads.data.items.filter((d) => section.states.includes(d.state));
          const headingId = `${listId}-${section.label}`;
          return (
            <section key={section.label} aria-labelledby={headingId} className="flex flex-col gap-3">
              <h2 id={headingId} className="text-lg font-semibold">
                {section.label}
              </h2>
              {items.length === 0 ? (
                <p className="text-fg-muted">{section.empty}</p>
              ) : (
                <ul aria-label={section.label} className="flex flex-col gap-2">
                  {items.map((d) => (
                    <DownloadRow key={d.id} download={d} onRemove={canManage ? () => { setRemoving(d); } : undefined} />
                  ))}
                </ul>
              )}
            </section>
          );
        })}
      {removing !== undefined && <RemoveDialog download={removing} onClose={() => { setRemoving(undefined); }} />}
    </div>
  );
}
