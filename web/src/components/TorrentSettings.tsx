import { useQueryClient } from '@tanstack/react-query';
import { useEffect, useRef, useState, type SubmitEvent } from 'react';
import {
  getGetTorrentSettingsQueryKey,
  getGetVpnSettingsQueryKey,
  getGetVpnStatusQueryKey,
  useGetTorrentSettings,
  useGetVpnSettings,
  useForgetVpnExposedAddresses,
  useGetVpnStatus,
  useOptOutOfVpn,
  useRunVpnLeakCheck,
  useSetTorrentSettings,
} from '../api/mediaman';
import type { TorrentSettings as Limits } from '../api/mediaman.schemas';
import { useAccount } from '../lib/account';
import { vpnLabels, vpnReasons } from '../lib/vpnLabels';
import { Field, type FieldErrors } from './FormField';
import { VpnPathForm } from './VpnPathForm';
import { buttonClass, inputClass } from './formClasses';

const card = 'flex flex-col gap-4 rounded-card bg-surface p-4';

/**
 * Settings → Torrents and VPN (SPEC §7.8, §11): the gate's state with a leak check on demand, the VPN path, speed and
 * seeding limits, and the Superadmin's opt-out from the VPN.
 */
export function TorrentSettings() {
  return (
    <section aria-labelledby="torrents-heading" className="flex flex-col gap-4">
      <h2 id="torrents-heading" className="text-xl font-semibold">
        Torrents and VPN
      </h2>
      <VpnStatusCard />
      <div className={card}>
        <h3 className="font-medium">VPN path</h3>
        <VpnPathForm leakCheck />
      </div>
      <LimitsCard />
      <OptOutCard />
    </section>
  );
}

function VpnStatusCard() {
  const queryClient = useQueryClient();
  const status = useGetVpnStatus();
  const check = useRunVpnLeakCheck();
  const data = status.data;
  // When the check stored the status it started from; the next `vpn.status` updates it again and ends the note. (Not
  // the object itself: structural sharing keeps the old one when the two are equal.)
  const [checkingSince, setCheckingSince] = useState<number>();
  // With no path, or the opt-out, there's nothing to check (`POST /vpn/leak-check`).
  const checkable = data !== undefined && data.state !== 'unconfigured' && data.state !== 'unprotected';

  return (
    <div className={card} aria-labelledby="vpn-status-heading" role="group">
      <h3 id="vpn-status-heading" className="font-medium">
        VPN status
      </h3>
      {status.isError && (
        <p role="alert">
          {status.error.problem.title} {status.error.problem.action}
        </p>
      )}
      {data !== undefined && (
        <div className="flex flex-col gap-1">
          <p className="font-medium">{vpnLabels[data.state]}</p>
          {data.reason !== undefined && <p className="text-sm">{vpnReasons[data.reason]}</p>}
          {data.reason === 'leak' && <ForgetExposed />}
          {data.state === 'unconfigured' && (
            <p className="text-sm text-fg-muted">Torrents stay off until you save a VPN path below.</p>
          )}
          {data.checkedAt !== undefined && (
            <p className="text-sm text-fg-muted">Last leak check passed {new Date(data.checkedAt).toLocaleString()}.</p>
          )}
        </div>
      )}
      {checkable && (
        <div>
          <button
            type="button"
            disabled={check.isPending}
            onClick={() => {
              check.mutate(undefined, {
                onSuccess: (before) => {
                  queryClient.setQueryData(getGetVpnStatusQueryKey(), before);
                  setCheckingSince(queryClient.getQueryState(getGetVpnStatusQueryKey())?.dataUpdatedAt);
                },
              });
            }}
            className={`${buttonClass} bg-bg`}
          >
            Run the leak check now
          </button>
        </div>
      )}
      {check.isSuccess && status.dataUpdatedAt === checkingSince && <p role="status">Checking now. The result shows here within a few seconds.</p>}
      {check.isError && (
        <p role="alert">
          {check.error.problem.title} {check.error.problem.action}
        </p>
      )}
    </div>
  );
}

/**
 * A VPN exit wrongly learned as exposed (a provider handing out a new exit per connection) would block a healthy VPN
 * for good; the Superadmin can forget the learned addresses (SPEC §7.8). Hiding it from others is cosmetic.
 */
function ForgetExposed() {
  const queryClient = useQueryClient();
  const account = useAccount().data;
  const forget = useForgetVpnExposedAddresses();
  const [confirming, setConfirming] = useState(false);
  const keep = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    if (confirming) keep.current?.focus();
  }, [confirming]);

  if (account?.isSuperadmin !== true) return null;

  return (
    <div className="flex flex-col gap-2">
      {!confirming && (
        <div>
          <button type="button" onClick={() => { setConfirming(true); }} className={`${buttonClass} bg-bg`}>
            Forget seen addresses…
          </button>
        </div>
      )}
      {confirming && (
        <div role="alertdialog" aria-labelledby="forget-heading" aria-describedby="forget-detail" className="flex flex-col gap-2 rounded-card bg-bg p-3">
          <p id="forget-heading" className="font-medium">
            Forget the addresses seen outside the VPN?
          </p>
          <p id="forget-detail" className="text-sm">
            Do this only if your VPN is connected and its exit address was wrongly taken for your real one. MediaMan
            checks again at once, and until it sees your real address again it can&apos;t tell that address from the
            VPN&apos;s.
          </p>
          <div className="flex gap-2">
            <button
              type="button"
              disabled={forget.isPending}
              onClick={() => {
                forget.mutate(undefined, {
                  onSuccess: () => {
                    void queryClient.invalidateQueries({ queryKey: getGetVpnStatusQueryKey() });
                    setConfirming(false);
                  },
                });
              }}
              className={`${buttonClass} bg-danger text-fg`}
            >
              Forget and check now
            </button>
            <button ref={keep} type="button" onClick={() => { setConfirming(false); }} className={`${buttonClass} bg-surface`}>
              Keep them
            </button>
          </div>
        </div>
      )}
      {forget.isError && (
        <p role="alert">
          {forget.error.problem.title} {forget.error.problem.action}
        </p>
      )}
    </div>
  );
}

function LimitsCard() {
  const limits = useGetTorrentSettings();
  return (
    <div className={card}>
      <h3 className="font-medium">Speed and seeding limits</h3>
      {limits.isPending && <p role="status">Loading the limits…</p>}
      {limits.isError && (
        <p role="alert">
          {limits.error.problem.title} {limits.error.problem.action}
        </p>
      )}
      {limits.data !== undefined && <LimitsForm saved={limits.data} />}
    </div>
  );
}

const megabyte = 1_000_000;
const toMegabytes = (bytes: number | undefined) => (bytes === undefined ? '' : String(bytes / megabyte));
const text = (value: number | undefined) => (value === undefined ? '' : String(value));

type LimitField = keyof Limits;

function LimitsForm({ saved }: { saved: Limits }) {
  const queryClient = useQueryClient();
  const save = useSetTorrentSettings();
  const [values, setValues] = useState<Record<LimitField, string>>({
    downloadLimitBytesPerSecond: toMegabytes(saved.downloadLimitBytesPerSecond),
    uploadLimitBytesPerSecond: toMegabytes(saved.uploadLimitBytesPerSecond),
    seedRatioLimit: text(saved.seedRatioLimit),
    seedTimeLimitHours: text(saved.seedTimeLimitHours),
  });
  const [localErrors, setLocalErrors] = useState<FieldErrors>({});
  const [done, setDone] = useState(false);
  const errors = { ...(save.isError ? (save.error.problem.errors ?? {}) : {}), ...localErrors };

  const set = (field: LimitField) => (e: { target: { value: string } }) => {
    setValues((all) => ({ ...all, [field]: e.target.value }));
    setLocalErrors((all) => Object.fromEntries(Object.entries(all).filter(([key]) => key !== field)));
    setDone(false);
  };

  const onSubmit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    const found: FieldErrors = {};
    const data: Limits = {};
    const read = (field: LimitField, scale: number, whole: boolean, message: string) => {
      const raw = values[field].trim();
      if (raw === '') return;
      const value = Number(raw) * scale;
      if (!Number.isFinite(value) || value <= 0 || (whole && !Number.isInteger(value))) found[field] = [message];
      else data[field] = scale === megabyte ? Math.max(1, Math.round(value)) : value;
    };
    const speed = 'Enter a speed above 0 MB/s, or leave it empty for no limit.';
    read('downloadLimitBytesPerSecond', megabyte, false, speed);
    read('uploadLimitBytesPerSecond', megabyte, false, speed);
    read('seedRatioLimit', 1, false, 'Enter a ratio above 0, such as 2, or leave it empty to seed with no ratio limit.');
    read('seedTimeLimitHours', 1, true, 'Enter a whole number of hours, or leave it empty to seed with no time limit.');
    setLocalErrors(found);
    if (Object.keys(found).length > 0) return;
    save.mutate(
      { data },
      {
        onSuccess: (stored) => {
          queryClient.setQueryData(getGetTorrentSettingsQueryKey(), stored);
          setDone(true);
        },
      },
    );
  };

  return (
    <form onSubmit={onSubmit} noValidate aria-label="Speed and seeding limits" className="flex flex-col gap-4">
      <p className="text-sm text-fg-muted">Leave a field empty for no limit.</p>
      <Field label="Download limit (MB/s)" field="downloadLimitBytesPerSecond" errors={errors}>
        <input name="downloadLimit" inputMode="decimal" value={values.downloadLimitBytesPerSecond} onChange={set('downloadLimitBytesPerSecond')} className={inputClass} />
      </Field>
      <Field label="Upload limit (MB/s)" field="uploadLimitBytesPerSecond" errors={errors}>
        <input name="uploadLimit" inputMode="decimal" value={values.uploadLimitBytesPerSecond} onChange={set('uploadLimitBytesPerSecond')} className={inputClass} />
      </Field>
      <Field
        label="Stop seeding at ratio"
        field="seedRatioLimit"
        errors={errors}
        hint="Uploaded divided by downloaded. 2 by default. Applies to downloads added from now on."
      >
        <input name="seedRatioLimit" inputMode="decimal" value={values.seedRatioLimit} onChange={set('seedRatioLimit')} className={inputClass} />
      </Field>
      <Field
        label="Stop seeding after (hours)"
        field="seedTimeLimitHours"
        errors={errors}
        hint="168 hours (7 days) by default. Seeding stops at whichever limit comes first."
      >
        <input name="seedTimeLimitHours" inputMode="numeric" value={values.seedTimeLimitHours} onChange={set('seedTimeLimitHours')} className={inputClass} />
      </Field>
      <div>
        <button type="submit" disabled={save.isPending} className={`${buttonClass} bg-highlight text-bg`}>
          Save limits
        </button>
      </div>
      {done && <p role="status">Saved. Speed limits apply now.</p>}
      {save.isError && save.error.problem.errors === undefined && (
        <p role="alert">
          {save.error.problem.title} {save.error.problem.action}
        </p>
      )}
    </form>
  );
}

/** The opt-out is the Superadmin's alone (SPEC §5, §7.8); hiding it from others is cosmetic, the server checks. */
function OptOutCard() {
  const queryClient = useQueryClient();
  const account = useAccount().data;
  const settings = useGetVpnSettings();
  const optOut = useOptOutOfVpn();
  const [confirming, setConfirming] = useState(false);
  const keep = useRef<HTMLButtonElement>(null);

  // The safe answer takes focus, so Enter doesn't turn the VPN requirement off by accident.
  useEffect(() => {
    if (confirming) keep.current?.focus();
  }, [confirming]);

  if (settings.data?.mode === 'noneAccepted') {
    return (
      <div className={card}>
        <h3 className="font-medium">Running without a VPN</h3>
        <p className="text-sm">
          The Superadmin chose to run torrents without a VPN, so your real IP address is visible to everyone sharing
          them. Save a VPN path above to turn protection back on.
        </p>
      </div>
    );
  }
  if (account?.isSuperadmin !== true || settings.data === undefined) return null;

  return (
    <div className={card}>
      <h3 className="font-medium">Run torrents without a VPN</h3>
      <p className="text-sm text-fg-muted">Only you, the server owner, can do this.</p>
      {!confirming && (
        <div>
          <button type="button" onClick={() => { setConfirming(true); }} className={`${buttonClass} bg-bg`}>
            Run torrents without a VPN…
          </button>
        </div>
      )}
      {confirming && (
        <div role="alertdialog" aria-labelledby="opt-out-heading" aria-describedby="opt-out-detail" className="flex flex-col gap-2 rounded-card bg-bg p-3">
          <p id="opt-out-heading" className="font-medium">
            Run torrents without a VPN?
          </p>
          <p id="opt-out-detail" className="text-sm">
            Everyone sharing a torrent with you, and your internet provider, will see your real IP address and what you
            download. MediaMan stops checking for leaks. You can turn protection back on by saving a VPN path.
          </p>
          <div className="flex gap-2">
            <button
              type="button"
              disabled={optOut.isPending}
              onClick={() => {
                optOut.mutate(undefined, {
                  onSuccess: (stored) => {
                    queryClient.setQueryData(getGetVpnSettingsQueryKey(), stored);
                    void queryClient.invalidateQueries({ queryKey: getGetVpnStatusQueryKey() });
                    setConfirming(false);
                  },
                });
              }}
              className={`${buttonClass} bg-danger text-fg`}
            >
              Run without a VPN
            </button>
            <button ref={keep} type="button" onClick={() => { setConfirming(false); }} className={`${buttonClass} bg-surface`}>
              Keep the VPN required
            </button>
          </div>
        </div>
      )}
      {optOut.isError && (
        <p role="alert">
          {optOut.error.problem.title} {optOut.error.problem.action}
        </p>
      )}
    </div>
  );
}
