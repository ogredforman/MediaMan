import { useId, useState } from 'react';
import { useListFolders } from '../api/mediaman';
import { desktopBridge } from '../lib/desktop';
import { Modal, ProblemAlert } from './FixMatchDialog';
import { buttonClass } from './formClasses';

const rowClass =
  'w-full truncate rounded-card bg-bg px-4 py-2 text-left font-mono text-sm transition-colors duration-(--motion-fast) hover:text-highlight focus-visible:outline-2 focus-visible:outline-highlight';

/**
 * "Browse…" beside a folder path: the native folder dialog in the desktop app, or a browser over the server's folders
 * (`GET /folders`) anywhere else, or when the desktop app has no `choose` or its dialog fails (SPEC §7.1).
 */
export function BrowseButton({ label, startPath, onPick }: { label: string; startPath: string; onPick: (path: string) => void }) {
  const [browsing, setBrowsing] = useState(false);
  const start = startPath.trim();

  const browse = async () => {
    const folders = desktopBridge()?.folders;
    if (folders?.choose === undefined) {
      setBrowsing(true);
      return;
    }
    try {
      const picked = await folders.choose(start === '' ? undefined : start);
      if (picked !== null) onPick(picked);
    } catch {
      setBrowsing(true);
    }
  };

  return (
    <>
      <button type="button" aria-label={label} onClick={() => void browse()} className={`${buttonClass} bg-bg text-fg`}>
        Browse…
      </button>
      {browsing && (
        <FolderBrowser
          startPath={start === '' ? undefined : start}
          onPick={(path) => {
            setBrowsing(false);
            onPick(path);
          }}
          onClose={() => { setBrowsing(false); }}
        />
      )}
    </>
  );
}

/** The server's folders, one at a time: the start places (no `path`), or a folder with its parent and subfolders. */
function FolderBrowser({ startPath, onPick, onClose }: { startPath?: string; onPick: (path: string) => void; onClose: () => void }) {
  const [path, setPath] = useState(startPath);
  // Only the typed start path falls back to the start places; a folder browsed into keeps its alert, even the same one.
  const [tryingStart, setTryingStart] = useState(startPath !== undefined);
  const go = (next: string | undefined) => {
    setTryingStart(false);
    setPath(next);
  };
  const hintId = useId();
  // A folder that can't be read won't become readable by asking again.
  const listing = useListFolders(path === undefined ? undefined : { path }, { query: { retry: false } });
  const data = listing.data;
  // A half-typed or missing start path opens at the start places, not on an error.
  if (listing.isError && tryingStart) go(undefined);

  return (
    <Modal title="Choose a folder" onClose={onClose}>
      <div className="flex flex-col gap-3">
        <p className="break-all font-mono text-sm text-fg-muted">{path ?? 'Places on the server'}</p>
        {listing.isError ? (
          <>
            <ProblemAlert error={listing.error} />
            <button type="button" onClick={() => { go(undefined); }} className={`${buttonClass} self-start bg-bg text-fg`}>
              Back to the start places
            </button>
          </>
        ) : data === undefined ? (
          <p className="text-fg-muted">Loading folders…</p>
        ) : (
          <>
            <div className="flex flex-wrap gap-2">
              {path !== undefined && (
                <button
                  type="button"
                  onClick={() => { go(data.parent); }}
                  className={`${buttonClass} bg-bg text-fg`}
                >
                  {data.parent === undefined ? 'Start places' : 'Up'}
                </button>
              )}
            </div>
            {data.folders.length === 0 ? (
              <p className="text-fg-muted">No folders in here.</p>
            ) : (
              <ul aria-label="Folders" className="flex max-h-80 flex-col gap-1 overflow-y-auto">
                {data.folders.map((folder) => (
                  <li key={folder.path}>
                    <button type="button" onClick={() => { go(folder.path); }} className={rowClass}>
                      {folder.name}
                    </button>
                  </li>
                ))}
              </ul>
            )}
          </>
        )}
        <div className="flex items-center justify-end gap-2">
          {path === undefined && (
            <p id={hintId} className="mr-auto text-sm text-fg-muted">
              Open a folder, then choose it.
            </p>
          )}
          <button type="button" onClick={onClose} className={`${buttonClass} bg-bg text-fg`}>
            Cancel
          </button>
          <button
            type="button"
            aria-describedby={path === undefined ? hintId : undefined}
            disabled={path === undefined || data?.path === undefined}
            onClick={() => { if (data?.path !== undefined) onPick(data.path); }}
            className={`${buttonClass} bg-highlight text-bg`}
          >
            Use this folder
          </button>
        </div>
      </div>
    </Modal>
  );
}
