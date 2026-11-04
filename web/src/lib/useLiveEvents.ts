import { useQueryClient, type QueryClient } from '@tanstack/react-query';
import { useEffect } from 'react';
import { getGetVpnStatusQueryKey, getListDownloadsQueryKey, getListLibrariesQueryKey } from '../api/mediaman';
import type {
  Download,
  DownloadList,
  DownloadRemovedEvent,
  Library,
  LibraryPage,
  ScanProgressEvent,
  VpnStatus,
} from '../api/mediaman.schemas';
import { invalidateBrowseQueries } from './browseQueries';
import { connectEvents } from './events';

const isObject = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null;

function isScanProgress(value: unknown): value is ScanProgressEvent {
  return isObject(value) && typeof value.libraryId === 'string' && isObject(value.scan);
}

const isVpnStatus = (value: unknown): value is VpnStatus => isObject(value) && typeof value.state === 'string';
const isDownload = (value: unknown): value is Download =>
  isObject(value) && typeof value.id === 'string' && typeof value.state === 'string' && Array.isArray(value.files);
const isDownloadRemoved = (value: unknown): value is DownloadRemovedEvent => isObject(value) && typeof value.id === 'string';

/** Puts a library's new scan state into every cached library list; a finished scan refreshes what shows the library. */
export function applyLibraryUpdate(queryClient: QueryClient, libraryId: string, scan: Library['scan']): void {
  const known = queryClient
    .getQueriesData<LibraryPage>({ queryKey: getListLibrariesQueryKey() })
    .some(([, page]) => page?.items.some((library) => library.id === libraryId));
  queryClient.setQueriesData<LibraryPage>({ queryKey: getListLibrariesQueryKey() }, (page) => {
    if (page === undefined) return page;
    return {
      ...page,
      items: page.items.map((library) => {
        return library.id === libraryId ? { ...library, scan } : library;
      }),
    };
  });
  if (!known) void queryClient.invalidateQueries({ queryKey: getListLibrariesQueryKey() });
  if (scan.state === 'idle') void invalidateBrowseQueries(queryClient);
}

/** Replaces a download in the cached list, or puts a new one first (the list is newest first). */
export function applyDownloadUpdate(queryClient: QueryClient, download: Download): void {
  queryClient.setQueryData<DownloadList>(getListDownloadsQueryKey(), (list) => {
    if (list === undefined) return list;
    const known = list.items.some((d) => d.id === download.id);
    return { items: known ? list.items.map((d) => (d.id === download.id ? download : d)) : [download, ...list.items] };
  });
}

export function applyDownloadRemoved(queryClient: QueryClient, id: string): void {
  queryClient.setQueryData<DownloadList>(getListDownloadsQueryKey(), (list) =>
    list === undefined ? list : { items: list.items.filter((d) => d.id !== id) },
  );
}

/**
 * Follows `GET /events` while mounted and applies `scan.progress`, `vpn.status` and `download.*` to the query cache
 * (SPEC §11: live progress).
 */
export function useLiveEvents(): void {
  const queryClient = useQueryClient();

  useEffect(() => {
    const controller = new AbortController();
    void connectEvents({
      signal: controller.signal,
      // Something may have changed while disconnected, so refresh what the events would have updated.
      onOpen: () => {
        void queryClient.invalidateQueries({ queryKey: getListLibrariesQueryKey() });
        void queryClient.invalidateQueries({ queryKey: getGetVpnStatusQueryKey() });
        void queryClient.invalidateQueries({ queryKey: getListDownloadsQueryKey() });
        void invalidateBrowseQueries(queryClient);
      },
      onEvent: (event) => {
        if (event.type === 'scan.progress' && isScanProgress(event.data)) {
          applyLibraryUpdate(queryClient, event.data.libraryId, event.data.scan);
        } else if (event.type === 'vpn.status' && isVpnStatus(event.data)) {
          queryClient.setQueryData(getGetVpnStatusQueryKey(), event.data);
        } else if (event.type === 'download.updated' && isDownload(event.data)) {
          applyDownloadUpdate(queryClient, event.data);
        } else if (event.type === 'download.removed' && isDownloadRemoved(event.data)) {
          applyDownloadRemoved(queryClient, event.data.id);
        }
      },
    });
    return () => {
      controller.abort();
    };
  }, [queryClient]);
}
