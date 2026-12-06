import { createFileRoute } from '@tanstack/react-router';
import { AdvancedSearch } from '../../components/AdvancedSearch';
import { SettingsGate } from '../../components/SettingsGate';

export const Route = createFileRoute('/_app/advanced-search')({
  component: () => (
    <SettingsGate permission="downloads.create" name="Advanced search">
      <AdvancedSearch />
    </SettingsGate>
  ),
});
