import { useQueryClient } from '@tanstack/react-query';
import { useEffect, useState, type ReactNode, type SubmitEvent } from 'react';
import {
  getGetVpnSettingsQueryKey,
  getGetVpnStatusQueryKey,
  useGetVpnSettings,
  useListNetworkInterfaces,
  useSetVpnSettings,
} from '../api/mediaman';
import type { NetworkInterface, VpnSettings, VpnSettingsRequest } from '../api/mediaman.schemas';
import { Field, FieldError } from './FormField';
import { PasswordInput } from './PasswordInput';
import { buttonClass, inputClass } from './formClasses';

type PathMode = VpnSettingsRequest['mode'];

/**
 * The torrent network path (SPEC §7.8): a VPN network interface or a SOCKS5 proxy, saved through `PUT /settings/vpn`.
 * Settings → Torrents and VPN and the setup wizard's VPN step share it; `extra` sits beside Save (the wizard's Skip).
 * `leakCheck` adds the leak-check interval and address, which only Settings offers.
 */
export function VpnPathForm({ onSaved, extra, leakCheck = false }: { onSaved?: () => void; extra?: ReactNode; leakCheck?: boolean }) {
  const settings = useGetVpnSettings();
  const interfaces = useListNetworkInterfaces();
  const failed = settings.error ?? interfaces.error;
  if (failed !== null) {
    return (
      <p role="alert">
        {failed.problem.title} {failed.problem.action}
      </p>
    );
  }
  if (settings.data === undefined || interfaces.data === undefined) return <p role="status">Loading the VPN settings…</p>;
  return (
    <PathFields
      settings={settings.data}
      interfaces={interfaces.data}
      refreshing={interfaces.isFetching}
      onRefresh={interfaces.refetch}
      onSaved={onSaved}
      extra={extra}
      leakCheck={leakCheck}
    />
  );
}

// The gate needs an IPv4 address on the adapter (SPEC §7.8 step 3), so only those are offered, named by it.
const ipv4 = (adapter: NetworkInterface) => adapter.addresses.filter((address) => /^\d+\.\d+\.\d+\.\d+$/.test(address));

/** How often "Detect my VPN" refreshes the adapter list while it waits. */
const detectPollMs = 1000;

function interfaceLabel(adapter: NetworkInterface) {
  return `${adapter.name} (${ipv4(adapter).join(', ')})${adapter.isUp ? '' : ', down'}`;
}

function PathFields({
  settings,
  interfaces,
  refreshing,
  onRefresh,
  onSaved,
  extra,
  leakCheck,
}: {
  settings: VpnSettings;
  interfaces: NetworkInterface[];
  refreshing: boolean;
  onRefresh: () => unknown;
  onSaved?: () => void;
  extra?: ReactNode;
  leakCheck: boolean;
}) {
  const queryClient = useQueryClient();
  const save = useSetVpnSettings();
  const [mode, setMode] = useState<PathMode>(settings.mode === 'socks5' ? 'socks5' : 'interface');
  const [interfaceId, setInterfaceId] = useState(settings.interfaceId ?? '');
  const [socksHost, setSocksHost] = useState(settings.socksHost ?? '');
  const [socksPort, setSocksPort] = useState(settings.socksPort?.toString() ?? '');
  const [socksUsername, setSocksUsername] = useState(settings.socksUsername ?? '');
  const [socksPassword, setSocksPassword] = useState('');
  const [clearPassword, setClearPassword] = useState(false);
  const [interval, setLeakInterval] = useState(settings.leakCheckIntervalSeconds.toString());
  const [leakCheckUrl, setLeakCheckUrl] = useState(settings.leakCheckUrl);
  const [saved, setSaved] = useState(false);
  const [missingInterval, setMissingInterval] = useState(false);
  // "Detect my VPN": the usable adapters seen since it started; the first one outside them is the VPN.
  const [detectSeen, setDetectSeen] = useState<ReadonlySet<string> | null>(null);
  const [detected, setDetected] = useState<string | null>(null);

  const usable = interfaces.filter((adapter) => ipv4(adapter).length > 0);
  const suggested = usable.filter((adapter) => adapter.likelyVpn);
  // Detection ignores a down adapter that keeps its address, so it can't be taken for the one that appeared.
  const detectable = usable.filter((adapter) => adapter.isUp);

  const choose = (adapter: NetworkInterface) => {
    setInterfaceId(adapter.id);
    setDetected(adapter.name);
    setDetectSeen(null);
    setSaved(false);
  };

  useEffect(() => {
    if (detectSeen === null) return;
    const timer = setInterval(onRefresh, detectPollMs);
    return () => { clearInterval(timer); };
  }, [detectSeen, onRefresh]);

  // Adjusted while rendering, not in an effect, as the list arrives (React's "storing information from previous renders").
  const [checkedList, setCheckedList] = useState(interfaces);
  if (detectSeen !== null && checkedList !== interfaces) {
    setCheckedList(interfaces);
    const appeared = detectable.find((adapter) => !detectSeen.has(adapter.id));
    if (appeared !== undefined) {
      choose(appeared);
    } else if (detectable.length < detectSeen.size) {
      // An adapter that dropped out (the VPN turned off) counts as new when it comes back.
      setDetectSeen(new Set(detectable.map((adapter) => adapter.id)));
    }
  }
  // A saved adapter that isn't usable now (the VPN is disconnected) stays choosable, marked as missing.
  const missing = interfaceId !== '' && !usable.some((adapter) => adapter.id === interfaceId);
  // Named from the live list while the server still has it (down, no IPv4), else by the name saved with it.
  const missingName =
    interfaces.find((adapter) => adapter.id === interfaceId)?.name ?? settings.interfaceName ?? 'Your saved adapter';
  const errors = save.isError ? (save.error.problem.errors ?? {}) : {};
  const fieldProblem = save.isError && save.error.problem.errors !== undefined;

  const edit = (set: (value: string) => void) => (value: string) => {
    set(value);
    setSaved(false);
  };

  const onSubmit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    // Number('') is 0, which the server would only reject as out of range.
    if (interval.trim() === '') {
      setMissingInterval(true);
      return;
    }
    const path: VpnSettingsRequest =
      mode === 'interface'
        ? { mode, interfaceId }
        : {
            mode,
            socksHost: socksHost.trim(),
            ...(socksPort.trim() === '' ? {} : { socksPort: Number(socksPort) }),
            socksUsername: socksUsername.trim(),
            // Left out keeps the saved password (SPEC §9: it's never sent back to fill the field); empty clears it.
            ...(clearPassword ? { socksPassword: '' } : socksPassword === '' ? {} : { socksPassword }),
          };
    // Sent only when changed, as absent keeps the saved value; an empty address restores the default.
    const url = leakCheckUrl.trim();
    const data: VpnSettingsRequest = {
      ...path,
      ...(interval.trim() === settings.leakCheckIntervalSeconds.toString() ? {} : { leakCheckIntervalSeconds: Number(interval) }),
      ...(url === settings.leakCheckUrl ? {} : { leakCheckUrl: url }),
    };
    save.mutate(
      { data },
      {
        onSuccess: (stored) => {
          queryClient.setQueryData(getGetVpnSettingsQueryKey(), stored);
          void queryClient.invalidateQueries({ queryKey: getGetVpnStatusQueryKey() });
          setSocksPassword('');
          setClearPassword(false);
          setLeakInterval(stored.leakCheckIntervalSeconds.toString());
          setLeakCheckUrl(stored.leakCheckUrl);
          setSaved(true);
          setDetected(null);
          onSaved?.();
        },
      },
    );
  };

  return (
    <form onSubmit={onSubmit} noValidate aria-label="VPN path" className="flex flex-col gap-4">
      <fieldset className="flex flex-col gap-2">
        <legend className="mb-2 text-sm text-fg-muted">How torrent traffic leaves this server</legend>
        <PathOption
          value="interface"
          current={mode}
          onChange={edit((value) => { setMode(value as PathMode); })}
          label="VPN network interface"
          description="Bind torrents to your VPN app's network adapter. If the VPN drops, torrents can't reach the internet at all."
        />
        <PathOption
          value="socks5"
          current={mode}
          onChange={edit((value) => { setMode(value as PathMode); })}
          label="SOCKS5 proxy"
          description="Send torrents through a SOCKS5 proxy, such as the one your VPN provider offers."
        />
        <FieldError messages={errors.mode} />
      </fieldset>

      {mode === 'interface' ? (
        <div className="flex flex-col gap-2">
          <Field
            label="Network interface"
            field="interfaceId"
            errors={errors}
            hint="Connect your VPN first, then pick its adapter. MediaMan checks it every few seconds."
          >
            <select
              name="interfaceId"
              value={interfaceId}
              onChange={(e) => {
                edit(setInterfaceId)(e.target.value);
                setDetected(null);
              }}
              className={inputClass}
            >
              <option value="">Choose an adapter</option>
              {missing && <option value={interfaceId}>{missingName} (not connected now)</option>}
              {usable.map((adapter) => (
                <option key={adapter.id} value={adapter.id}>
                  {interfaceLabel(adapter)}
                </option>
              ))}
            </select>
          </Field>
          <div className="flex flex-wrap gap-2">
            {detectSeen === null && (
              <button
                type="button"
                onClick={() => {
                  setDetected(null);
                  setDetectSeen(new Set(detectable.map((adapter) => adapter.id)));
                }}
                className={`${buttonClass} bg-bg`}
              >
                Detect my VPN
              </button>
            )}
            {/* Detecting refreshes the list itself, every second. */}
            {detectSeen === null && (
              <button type="button" onClick={() => void onRefresh()} disabled={refreshing} className={`${buttonClass} bg-bg`}>
                {refreshing ? 'Refreshing…' : 'Refresh the list'}
              </button>
            )}
          </div>
          {detectSeen !== null && (
            <div className="flex flex-col gap-2 rounded-card bg-bg p-3">
              <p role="status">
                Turn your VPN on now, or off and on again if it's already connected. MediaMan picks the adapter that appears.
              </p>
              {suggested.length > 0 && (
                <div className="flex flex-wrap items-center gap-2 text-sm">
                  <span className="text-fg-muted">Already connected? These look like a VPN:</span>
                  {suggested.map((adapter) => (
                    <button key={adapter.id} type="button" onClick={() => { choose(adapter); }} className={`${buttonClass} bg-surface`}>
                      Use {adapter.name}
                    </button>
                  ))}
                </div>
              )}
              <div>
                <button type="button" onClick={() => { setDetectSeen(null); }} className={`${buttonClass} bg-surface`}>
                  Stop detecting
                </button>
              </div>
            </div>
          )}
          {detected !== null && <p role="status">Found {detected}. Save the VPN path to use it.</p>}
        </div>
      ) : (
        <>
          <Field label="Proxy host" field="socksHost" errors={errors}>
            <input name="socksHost" value={socksHost} onChange={(e) => { edit(setSocksHost)(e.target.value); }} className={inputClass} />
          </Field>
          <Field label="Proxy port" field="socksPort" errors={errors}>
            <input
              name="socksPort"
              type="number"
              inputMode="numeric"
              min={1}
              max={65535}
              value={socksPort}
              onChange={(e) => { edit(setSocksPort)(e.target.value); }}
              className={inputClass}
            />
          </Field>
          <Field label="Username (optional)" field="socksUsername" errors={errors}>
            <input
              name="socksUsername"
              autoComplete="off"
              value={socksUsername}
              onChange={(e) => { edit(setSocksUsername)(e.target.value); }}
              className={inputClass}
            />
          </Field>
          <Field
            label="Password (optional)"
            field="socksPassword"
            errors={errors}
            hint={settings.socksPasswordSet ? 'A password is saved. Leave this empty to keep it.' : undefined}
          >
            <PasswordInput
              name="socksPassword"
              autoComplete="new-password"
              value={socksPassword}
              disabled={clearPassword}
              onChange={(e) => { edit(setSocksPassword)(e.target.value); }}
              className={inputClass}
            />
          </Field>
          {settings.socksPasswordSet && (
            <label className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                name="clearSocksPassword"
                checked={clearPassword}
                onChange={(e) => {
                  setClearPassword(e.target.checked);
                  setSocksPassword('');
                  setSaved(false);
                }}
              />
              Clear the saved password when I save
            </label>
          )}
        </>
      )}

      {leakCheck && (
        <fieldset className="flex flex-col gap-4">
          <legend className="mb-2 text-sm text-fg-muted">Leak check</legend>
          <Field
            label="Check every (seconds)"
            field="leakCheckIntervalSeconds"
            errors={missingInterval ? { ...errors, leakCheckIntervalSeconds: ['Enter how often to check, in seconds'] } : errors}
            hint="From 60 seconds to 86400 (24 hours). MediaMan compares its public address with your real one this often."
          >
            <input
              name="leakCheckIntervalSeconds"
              type="number"
              inputMode="numeric"
              min={60}
              max={86400}
              value={interval}
              onChange={(e) => {
                edit(setLeakInterval)(e.target.value);
                setMissingInterval(false);
              }}
              className={inputClass}
            />
          </Field>
          <Field
            label="Leak-check address"
            field="leakCheckUrl"
            errors={errors}
            hint="A web address that answers with the caller's IPv4 address as plain text. Leave it empty to use https://api.ipify.org."
          >
            <input
              name="leakCheckUrl"
              type="url"
              autoComplete="off"
              value={leakCheckUrl}
              onChange={(e) => { edit(setLeakCheckUrl)(e.target.value); }}
              className={inputClass}
            />
          </Field>
        </fieldset>
      )}

      <div className="flex gap-2">
        <button type="submit" disabled={save.isPending} className={`${buttonClass} bg-highlight text-bg`}>
          {save.isPending ? 'Saving…' : 'Save VPN path'}
        </button>
        {extra}
      </div>
      {saved && (
        <p role="status">Saved. MediaMan checks the VPN within a few seconds; torrents start once the leak check passes.</p>
      )}
      {save.isError && !fieldProblem && (
        <p role="alert">
          {save.error.problem.title} {save.error.problem.action}
        </p>
      )}
    </form>
  );
}

function PathOption({
  value,
  current,
  onChange,
  label,
  description,
}: {
  value: PathMode;
  current: PathMode;
  onChange: (value: string) => void;
  label: string;
  description: string;
}) {
  return (
    <label className="grid cursor-pointer grid-cols-[auto_1fr] items-start gap-x-3 rounded-card bg-bg p-3">
      <input
        type="radio"
        name="vpnMode"
        value={value}
        checked={current === value}
        onChange={() => { onChange(value); }}
        className="row-span-2 mt-1"
      />
      <span className="font-medium">{label}</span>
      <span className="text-sm text-fg-muted">{description}</span>
    </label>
  );
}
