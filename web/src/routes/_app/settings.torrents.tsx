import { createFileRoute } from '@tanstack/react-router';
import { SettingsGate } from '../../components/SettingsGate';
import { TorrentSettings } from '../../components/TorrentSettings';

export const Route = createFileRoute('/_app/settings/torrents')({
  component: () => (
    <SettingsGate permission="settings.manage" name="Torrents and VPN">
      <TorrentSettings />
    </SettingsGate>
  ),
});
