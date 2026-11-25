import { useState, type ReactNode, type SubmitEvent } from 'react';
import { useSetAccountPassword } from '../api/mediaman';
import { passwordHint, passwordProblem } from '../lib/passwordRule';
import { Field, type FieldErrors } from './FormField';
import { buttonClass, inputClass } from './formClasses';
import { PasswordInput } from './PasswordInput';

/**
 * The signed-in account sets its own password (SPEC §7.11): new password and confirmation, checked against the rule
 * from the sign-in options, plus the current password when `askCurrent`. Used by Settings → Account and the forced
 * "Set a new password" screen. On success the fields clear, `successMessage` shows and `onChanged` runs.
 */
export function PasswordForm({
  label,
  heading,
  askCurrent,
  strongPasswords,
  submitLabel,
  successMessage,
  onChanged,
  className,
}: {
  label: string;
  heading?: ReactNode;
  askCurrent: boolean;
  strongPasswords: boolean;
  submitLabel: string;
  successMessage?: string;
  onChanged?: () => void | Promise<void>;
  className?: string;
}) {
  const policy = { requirePasswords: true, strongPasswords };
  const [current, setCurrent] = useState('');
  const [password, setPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [errors, setErrors] = useState<FieldErrors>({});
  const [saved, setSaved] = useState(false);

  const change = useSetAccountPassword({
    mutation: {
      onSuccess: async () => {
        setCurrent('');
        setPassword('');
        setConfirmPassword('');
        setSaved(true);
        await onChanged?.();
      },
      onError: (error) => {
        if (error.problem.errors !== undefined) setErrors(error.problem.errors);
      },
    },
  });

  const submit = (event: SubmitEvent<HTMLFormElement>) => {
    event.preventDefault();
    setSaved(false);
    const problem = passwordProblem(policy, password);
    if (askCurrent && current === '') {
      setErrors({ currentPassword: ['Enter your current password.'] });
    } else if (problem !== undefined) {
      setErrors({ newPassword: [problem] });
    } else if (password !== confirmPassword) {
      setErrors({ confirmPassword: ["The passwords don't match. Type the same password twice."] });
    } else {
      setErrors({});
      change.mutate({ data: askCurrent ? { currentPassword: current, newPassword: password } : { newPassword: password } });
    }
  };

  // Field errors show inline; anything else (e.g. the server is unreachable) shows under the form.
  const otherProblem = change.isError && change.error.problem.errors === undefined ? change.error.problem : undefined;

  return (
    <form aria-label={label} onSubmit={submit} className={`flex flex-col gap-4 ${className ?? ''}`}>
      {heading}
      {askCurrent && (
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
      <button type="submit" disabled={change.isPending} className={`${buttonClass} self-start bg-highlight text-bg`}>
        {change.isPending ? 'Saving…' : submitLabel}
      </button>
      {saved && successMessage !== undefined && <p role="status">{successMessage}</p>}
      {otherProblem !== undefined && (
        <p role="alert" className="text-sm">
          {otherProblem.title} {otherProblem.action}
        </p>
      )}
    </form>
  );
}
