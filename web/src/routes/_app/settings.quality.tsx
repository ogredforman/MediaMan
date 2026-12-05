import { createFileRoute } from '@tanstack/react-router';
import { QualitySettings } from '../../components/QualitySettings';

export const Route = createFileRoute('/_app/settings/quality')({
  component: QualitySettings,
});
