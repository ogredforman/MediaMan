import { useState, type SubmitEvent } from 'react';
import { useGetSignInOptions, useSetAccountPassword } from '../api/mediaman';
import { useAccount } from '../lib/account';
import { passwordHint, passwordProblem } from '../lib/passwordRule';
import { Field, type FieldErrors } from './FormField';
import { buttonClass, inputClass } from './formClasses';
import { PasswordInput } from './PasswordInput';

/**
 * Settings → Account (SPEC §7.11): the signed-in account changes its own password. The current one is asked for when
 * the account has one; the rule comes from the sign-in options, since the policy itself is the Superadmin's. Other
 * sessions of the account stay signed in, as the contract says.
 */
export function AccountSettings() {
  const account = useAccount();
  const options = useGetSignInOptions({ query: { retry: false }, request: { anonymous: true } });
  const policy = { requirePasswords: true, strongPasswords: options.data?.strongPasswords ?? false };
  const [current, setCurrent] = useState('');
  const [password, setPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [errors, setErrors] = useState<FieldErrors>({});
  const [saved, setSaved] = useState(false);

  const change = useSetAccountPassword({
    mutation: {
      onSuccess: () => {
        setCurrent('');
        setPassword('');
        setConfirmPassword('');
        setSaved(true);
      },
      onError: (error) => {
        if (error.problem.errors !== undefined) setErrors(error.problem.errors);
      },
    },
  });

  const hasPassword = account.data?.hasPassword === true;

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    setSaved(false);
    const problem = passwordProblem(policy, password);
    if (hasPassword && current === '') {
      setErrors({ currentPassword: ['Enter your current password.'] });
    } else if (problem !== undefined) {
      setErrors({ newPassword: [problem] });
    } else if (password !== confirmPassword) {
      setErrors({ confirmPassword: ["The passwords don't match. Type the same password twice."] });
    } else {
      setErrors({});
      change.mutate({ data: hasPassword ? { currentPassword: current, newPassword: password } : { newPassword: password } });
    }
  };

  // Field errors show inline; anything else (e.g. the server is unreachable) shows under the form.
  const otherProblem = change.isError && change.error.problem.errors === undefined ? change.error.problem : undefined;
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
        <form
          aria-label="Change password"
          onSubmit={submit}
          className="flex max-w-md flex-col gap-4 rounded-card bg-surface p-4"
        >
          <h3 className="font-medium">Change password for {account.data.username}</h3>
          {hasPassword && (
            <Field label="Current password" field="currentPassword" errors={errors}>
              <PasswordInput
                name="currentPassword"
                autoComplete="current-password"
                value={current}
                onChange={(e) => { setCurrent(e.target.value); }}
                className={inputClass}
              />
            </Field>
          )}
          <Field label="New password" field="newPassword" errors={errors} hint={passwordHint(policy)}>
            <PasswordInput
              name="newPassword"
              autoComplete="new-password"
              value={password}
              onChange={(e) => { setPassword(e.target.value); }}
              className={inputClass}
            />
          </Field>
          <Field label="Confirm new password" field="confirmPassword" errors={errors}>
            <PasswordInput
              name="confirmPassword"
              autoComplete="new-password"
              value={confirmPassword}
              onChange={(e) => { setConfirmPassword(e.target.value); }}
              className={inputClass}
            />
          </Field>
          <div>
            <button type="submit" disabled={change.isPending} className={`${buttonClass} bg-highlight text-bg`}>
              {change.isPending ? 'Saving…' : 'Change password'}
            </button>
          </div>
          {saved && <p role="status">Password changed. Your other devices stay signed in.</p>}
          {otherProblem !== undefined && (
            <p role="alert">
              {otherProblem.title} {otherProblem.action}
            </p>
          )}
        </form>
      )}
    </section>
  );
}
