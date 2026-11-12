import { http, HttpResponse } from 'msw';
import type { FolderListing } from '../api/mediaman.schemas';

const listings: Record<string, FolderListing> = {
  '': { folders: [{ name: 'Home', path: '/home/owner' }, { name: '/', path: '/' }] },
  '/home/owner': {
    path: '/home/owner',
    parent: '/home',
    folders: [{ name: 'Videos', path: '/home/owner/Videos' }, { name: 'Locked', path: '/home/owner/Locked' }],
  },
  '/home/owner/Videos': { path: '/home/owner/Videos', parent: '/home/owner', folders: [] },
};

/** `GET /folders` over a small fixed tree; any other path (Locked among them) is `400 folders.invalid`. */
export const fakeFolders = http.get('*/folders', ({ request }) => {
  const listing = listings[new URL(request.url).searchParams.get('path') ?? ''];
  if (listing !== undefined) return HttpResponse.json(listing);
  return HttpResponse.json(
    { title: "MediaMan can't read that folder.", status: 400, code: 'folders.invalid', action: 'Pick another folder.' },
    { status: 400, headers: { 'Content-Type': 'application/problem+json' } },
  );
});
