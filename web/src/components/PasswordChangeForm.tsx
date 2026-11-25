import { useQueryClient } from '@tanstack/react-query';
import {
  getGetAccountQueryKey,
  getListProfilesQueryKey,
  useGetSignInOptions,
  useLogout,
} from '../api/mediaman';
import { clearTokens } from '../lib/session';
import { buttonClass } from './formClasses';
import { Logo } from './Logo';
import { PasswordForm } from './PasswordForm';
import { TitleBarStrip } from './TitleBarStrip';

/**
 * "Set a new password" (SPEC §7.11): a session with `passwordChangeRequired` can do nothing else until it sets a
 * password that meets the policy. The policy itself is out of its reach, so the rule comes from the sign-in options.
 * `onChanged` runs once the password is set and the session's cached answers are dropped.
 */
export function PasswordChangeForm({ onChanged }: { onChanged: () => void }) {
  const queryClient = useQueryClient();
  const options = useGetSignInOptions({ query: { retry: false }, request: { anonymous: true } });
  const signOut = useLogout({ mutation: { onSettled: clearTokens } });

  // The probe and the account said the session was held back; ask again.
  const changed = async () => {
    queryClient.removeQueries({ queryKey: getListProfilesQueryKey() });
    await queryClient.invalidateQueries({ queryKey: getGetAccountQueryKey() });
    onChanged();
  };

  return (
    <main className="flex min-h-screen items-center justify-center p-8">
      <TitleBarStrip />
      <section
        aria-labelledby="password-change-heading"
        className="flex w-full max-w-sm flex-col gap-4 rounded-card bg-surface p-8 shadow-soft"
      >
        <Logo size={64} className="self-center" />
        <h1 id="password-change-heading" className="text-2xl font-semibold">
          Set a new password
        </h1>
        <p className="text-sm text-fg-muted">
          Your password doesn&apos;t meet this server&apos;s password policy, or your account has none. Set one to
          carry on.
        </p>
        {options.isPending && <p className="text-sm text-fg-muted">Loading…</p>}
        {options.isError && (
          <div role="alert" className="flex flex-col items-start gap-2 text-sm">
            <p>
              {options.error.problem.title} {options.error.problem.action}
            </p>
            <button
              type="button"
              onClick={() => { void options.refetch(); }}
              className={`${buttonClass} bg-bg text-fg`}
            >
              Try again
            </button>
          </div>
        )}
        {options.isSuccess && (
          <PasswordForm
            label="Set a new password"
            askCurrent={false}
            strongPasswords={options.data.strongPasswords}
            submitLabel="Save and continue"
            onChanged={changed}
          />
        )}
        <button
          type="button"
          onClick={() => { signOut.mutate(); }}
          disabled={signOut.isPending}
          className={`${buttonClass} self-center bg-bg text-fg`}
        >
          Sign out
        </button>
      </section>
    </main>
  );
}
