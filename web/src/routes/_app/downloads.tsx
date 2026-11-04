import { createFileRoute } from '@tanstack/react-router';
import { DownloadsPage } from '../../components/DownloadsPage';

export const Route = createFileRoute('/_app/downloads')({
  component: DownloadsPage,
});
