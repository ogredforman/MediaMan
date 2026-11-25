import { useGetSignInOptions } from '../api/mediaman';
import { useAccount } from '../lib/account';
import { buttonClass } from './formClasses';
import { PasswordForm } from './PasswordForm';

/**
 * Settings → Account (SPEC §7.11): the signed-in account changes its own password. The current one is asked for when
 * the account has one; the rule comes from the sign-in options, since the policy itself is the Superadmin's. Other
 * sessions of the account stay signed in, as the contract says.
 */
export function AccountSettings() {
  const account = useAccount();
  const options = useGetSignInOptions({ query: { retry: false }, request: { anonymous: true } });
  const loadProblem = account.isError ? account.error.problem : options.isError ? options.error.problem : undefined;

  return (
    <section aria-labelledby="account-heading" className="flex flex-col gap-4">
      <h2 id="account-heading" className="text-xl font-semibold">
        Account
      </h2>
      {(account.isPending || options.isPending) && loadProblem === undefined && <p role="status">Loading…</p>}
      {loadProblem !== undefined && (
        <div role="alert" className="flex flex-col items-start gap-2">
          <p>
            {loadProblem.title} {loadProblem.action}
          </p>
          <button
            type="button"
            onClick={() => {
              void account.refetch();
              void options.refetch();
            }}
            className={`${buttonClass} bg-surface`}
          >
            Try again
          </button>
        </div>
      )}
      {account.isSuccess && options.isSuccess && (
        <PasswordForm
          label="Change password"
          heading={<h3 className="font-medium">Change password for {account.data.username}</h3>}
          askCurrent={account.data.hasPassword}
          strongPasswords={options.data.strongPasswords}
          submitLabel="Change password"
          successMessage="Password changed. Your other devices stay signed in."
          className="max-w-md rounded-card bg-surface p-4"
        />
      )}
    </section>
  );
}
