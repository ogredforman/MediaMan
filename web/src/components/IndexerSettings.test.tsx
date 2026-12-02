import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http } from 'msw';
import { describe, expect, it } from 'vitest';
import type { IndexerCreateRequest, IndexerUpdateRequest } from '../api/mediaman.schemas';
import { mockHtmlDefinition } from '../mocks/indexers';
import { server } from '../mocks/node';
import { mockSettings } from '../mocks/settings';
import { renderApp } from '../test/renderApp';

function record<T>(method: 'post' | 'patch', path: string) {
  const sent: T[] = [];
  server.use(
    http[method](path, async ({ request }) => {
      sent.push((await request.clone().json()) as T);
      return undefined; // On to the store's handler.
    }),
  );
  return sent;
}

const row = (name: string) => screen.findByRole('listitem', { name });

describe('Settings → Indexers', () => {
  it('opens from the Settings nav and lists the indexers with their health', async () => {
    const user = userEvent.setup();
    renderApp('/settings');
    await user.click(await screen.findByRole('link', { name: 'Indexers' }));

    expect(await screen.findByRole('heading', { name: 'Indexers' })).toBeInTheDocument();
    expect(await screen.findByText('1 definition imported.')).toBeInTheDocument();
    const indexer = await row('Example JSON');
    expect(within(indexer).getByText('Not tested yet')).toBeInTheDocument();
    expect(within(indexer).getByRole('checkbox', { name: 'Enabled' })).toBeChecked();
  });

  it("is hidden from an account without 'indexers.manage', and says what to ask for", async () => {
    mockSettings.setPermissions(['settings.manage']);
    renderApp('/settings/indexers');

    expect(await screen.findByText(/give your role the 'indexers.manage' permission/)).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Indexers' })).not.toBeInTheDocument();
  });

  it('imports the community definitions in one click and lists what was skipped', async () => {
    const user = userEvent.setup();
    renderApp('/settings/indexers');
    await user.click(await screen.findByRole('button', { name: 'Import community definitions' }));

    const status = await screen.findByText(/Imported: 1 added, 0 updated, 1 unchanged/);
    expect(status.closest('[role="status"]')).toHaveTextContent('broken: It has no search paths.');
    expect(await screen.findByText('2 definitions imported.')).toBeInTheDocument();
  });

  it('says what to do when a definitions URL is unreachable', async () => {
    const user = userEvent.setup();
    renderApp('/settings/indexers');
    const form = await screen.findByRole('form', { name: 'Import definitions from a URL' });
    await user.type(within(form).getByLabelText('Or import from a URL'), 'https://down.example/defs.zip');
    await user.click(within(form).getByRole('button', { name: 'Import from URL' }));

    expect(await screen.findByText(/Check the address, or try again later/)).toBeInTheDocument();
  });

  it('adds a site from its definition, sending its settings and never showing the password again', async () => {
    const sent = record<IndexerCreateRequest>('post', '*/indexers');
    const user = userEvent.setup();
    renderApp('/settings/indexers');
    await user.click(await screen.findByRole('button', { name: 'Import community definitions' }));
    await screen.findByText('2 definitions imported.');
    await user.click(screen.getByRole('button', { name: 'Add indexer' }));

    const form = screen.getByRole('form', { name: 'Add indexer' });
    await user.selectOptions(within(form).getByLabelText('Site'), mockHtmlDefinition.id);
    expect(within(form).getByLabelText('Name')).toHaveValue('Example HTML');
    expect(within(form).getByText('Sign up at example.org first.')).toBeInTheDocument();
    await user.type(within(form).getByLabelText('Username'), 'me');
    await user.type(within(form).getByLabelText('Password'), 'secret');
    await user.click(within(form).getByLabelText('Only freeleech'));
    await user.click(within(form).getByRole('button', { name: 'Add' }));

    expect(await row('Example HTML')).toBeInTheDocument();
    expect(sent[0]).toEqual({
      name: 'Example HTML',
      type: 'cardigann',
      definitionId: mockHtmlDefinition.id,
      settings: { username: 'me', password: 'secret', sort: 'seeders', freeleech: 'true' },
      useFlareSolverr: false,
    });

    // Editing shows the saved secret as kept, and leaving it blank doesn't send it.
    const edits = record<IndexerUpdateRequest>('patch', '*/indexers/:indexerId');
    const added = await row('Example HTML');
    await user.click(within(added).getByRole('button', { name: 'Edit' }));
    const edit = within(added).getByRole('form', { name: 'Edit Example HTML' });
    expect(within(edit).getByLabelText('Password')).toHaveValue('');
    expect(within(edit).getByText('Saved. Leave blank to keep it.')).toBeInTheDocument();
    expect(within(edit).getByLabelText('Username')).toHaveValue('me');
    await user.click(within(edit).getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(within(added).queryByRole('form')).not.toBeInTheDocument();
    });
    expect(edits[0]?.settings).toEqual({ username: 'me', sort: 'seeders', freeleech: 'true' });
  });

  it('adds a Torznab feed and shows the server error on the field it belongs to', async () => {
    const user = userEvent.setup();
    renderApp('/settings/indexers');
    await user.click(await screen.findByRole('button', { name: 'Add indexer' }));
    const form = screen.getByRole('form', { name: 'Add indexer' });
    await user.selectOptions(within(form).getByLabelText('Site'), 'torznab');
    await user.type(within(form).getByLabelText('Name'), 'Jackett');
    await user.click(within(form).getByRole('button', { name: 'Add' }));

    expect(await within(form).findByText('Enter the feed URL.')).toBeInTheDocument();
    await user.type(within(form).getByLabelText(/Feed URL/), 'http://localhost:9117/api/v2.0/indexers/all/results/torznab');
    await user.type(within(form).getByLabelText('API key'), 'key');
    await user.click(within(form).getByRole('button', { name: 'Add' }));

    expect(within(await row('Jackett')).getByText('Torznab feed')).toBeInTheDocument();
  });

  it('tests, disables and removes an indexer', async () => {
    const user = userEvent.setup();
    renderApp('/settings/indexers');
    const indexer = await row('Example JSON');

    await user.click(within(indexer).getByRole('button', { name: 'Test' }));
    expect(await within(indexer).findByText('Working')).toBeInTheDocument();
    expect(within(indexer).getByText(/Signed in and found 50 releases/)).toBeInTheDocument();
    expect(within(indexer).getByText(/Last worked/)).toBeInTheDocument();

    await user.click(within(indexer).getByRole('checkbox', { name: 'Enabled' }));
    await waitFor(() => {
      expect(within(indexer).getByRole('checkbox', { name: 'Enabled' })).not.toBeChecked();
    });

    await user.click(within(indexer).getByRole('button', { name: 'Remove' }));
    await user.click(within(screen.getByRole('alertdialog', { name: 'Remove Example JSON' })).getByRole('button', { name: 'Remove indexer' }));
    expect(await screen.findByText(/No indexers yet/)).toBeInTheDocument();
  });

  it('saves and clears the FlareSolverr address, showing a bad one on its field', async () => {
    const user = userEvent.setup();
    renderApp('/settings/indexers');
    // The form starts again from the saved address after each save, so it's found afresh.
    const form = () => screen.findByRole('form', { name: 'FlareSolverr' });
    const address = async () => within(await form()).findByLabelText('FlareSolverr address');

    await user.type(await address(), 'localhost:8191');
    await user.click(within(await form()).getByRole('button', { name: 'Save address' }));
    expect(await within(await form()).findByText(/Enter an http\(s\) address/)).toBeInTheDocument();

    await user.clear(await address());
    await user.type(await address(), 'http://localhost:8191');
    await user.click(within(await form()).getByRole('button', { name: 'Save address' }));
    await user.click(await within(await form()).findByRole('button', { name: 'Clear' }));
    await waitFor(async () => {
      expect(within(await form()).queryByRole('button', { name: 'Clear' })).not.toBeInTheDocument();
    });
    expect(await address()).toHaveValue('');
  });
});
