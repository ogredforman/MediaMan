import { screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http } from 'msw';
import { describe, expect, it } from 'vitest';
import type { SetPasswordRequest } from '../api/mediaman.schemas';
import { server } from '../mocks/node';
import { mockAccountPassword } from '../mocks/settings';
import { renderApp } from '../test/renderApp';

async function form() {
  return within(await screen.findByRole('form', { name: 'Change password' }));
}

describe('Settings → Account', () => {
  it('changes the password with the current one, then clears the form', async () => {
    const sent: SetPasswordRequest[] = [];
    server.use(
      http.put('*/account/password', async ({ request }) => {
        sent.push((await request.clone().json()) as SetPasswordRequest);
        return undefined;
      }),
    );
    const user = userEvent.setup();
    renderApp('/settings/account');

    const f = await form();
    expect(f.getByText('At least 8 characters.')).toBeInTheDocument();
    await user.type(f.getByLabelText('Current password'), mockAccountPassword);
    await user.type(f.getByLabelText('New password'), 'a new password');
    await user.type(f.getByLabelText('Confirm new password'), 'a new password');
    await user.click(f.getByRole('button', { name: 'Change password' }));

    expect(await f.findByRole('status')).toHaveTextContent('Password changed. Your other devices stay signed in.');
    expect(sent).toEqual([{ currentPassword: mockAccountPassword, newPassword: 'a new password' }]);
    expect(f.getByLabelText('Current password')).toHaveValue('');
    expect(f.getByLabelText('New password')).toHaveValue('');
  });

  it("shows the server's answer on the current password when it's wrong", async () => {
    const user = userEvent.setup();
    renderApp('/settings/account');

    const f = await form();
    await user.type(f.getByLabelText('Current password'), 'not it');
    await user.type(f.getByLabelText('New password'), 'a new password');
    await user.type(f.getByLabelText('Confirm new password'), 'a new password');
    await user.click(f.getByRole('button', { name: 'Change password' }));

    expect(await f.findByText("That isn't your current password.")).toBeInTheDocument();
    expect(f.queryByRole('status')).not.toBeInTheDocument();
  });

  it("doesn't send passwords that don't match or break the rule", async () => {
    let calls = 0;
    server.use(
      http.put('*/account/password', () => {
        calls += 1;
        return undefined;
      }),
    );
    const user = userEvent.setup();
    renderApp('/settings/account');

    const f = await form();
    await user.type(f.getByLabelText('Current password'), mockAccountPassword);
    await user.type(f.getByLabelText('New password'), 'short');
    await user.click(f.getByRole('button', { name: 'Change password' }));
    expect(await f.findByText('Use a password of at least 8 characters.')).toBeInTheDocument();

    await user.clear(f.getByLabelText('New password'));
    await user.type(f.getByLabelText('New password'), 'a new password');
    await user.type(f.getByLabelText('Confirm new password'), 'another one');
    await user.click(f.getByRole('button', { name: 'Change password' }));
    expect(await f.findByText("The passwords don't match. Type the same password twice.")).toBeInTheDocument();
    expect(calls).toBe(0);
  });
});
