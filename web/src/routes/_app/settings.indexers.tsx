import { createFileRoute } from '@tanstack/react-router';
import { IndexerSettings } from '../../components/IndexerSettings';
import { SettingsGate } from '../../components/SettingsGate';

export const Route = createFileRoute('/_app/settings/indexers')({
  component: () => (
    <SettingsGate permission="indexers.manage" name="Indexers">
      <IndexerSettings />
    </SettingsGate>
  ),
});
