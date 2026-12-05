import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { mockQuality, mockTierDefaults } from '../mocks/quality';
import { server } from '../mocks/node';
import { mockSettings } from '../mocks/settings';
import { renderApp } from '../test/renderApp';

async function openQuality() {
  const user = userEvent.setup();
  renderApp('/settings/quality');
  return { user, page: within(await screen.findByRole('region', { name: 'Quality' })) };
}

describe('Settings → Quality', () => {
  it('saves an edited tier row', async () => {
    let body: unknown;
    server.events.on('request:start', ({ request }) => {
      if (request.method === 'PUT' && request.url.endsWith('/settings/quality/tiers'))
        void request
          .clone()
          .json()
          .then((b: unknown) => {
            body = b;
          });
    });
    const { user, page } = await openQuality();
    const high = await page.findByRole('spinbutton', { name: '1080p High from (GB per hour)' });
    await user.clear(high);
    await user.type(high, '5');
    await user.click(page.getByRole('button', { name: 'Save tiers' }));

    await waitFor(() => {
      expect(body).toEqual({
        rows: mockTierDefaults.map((r) => (r.resolution === '1080p' ? { ...r, high: 5 } : r)),
      });
    });
    server.events.removeAllListeners();
    expect(page.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('keeps a cleared field blank and asks for a number instead of saving', async () => {
    let puts = 0;
    server.events.on('request:start', ({ request }) => {
      if (request.method === 'PUT' && request.url.endsWith('/settings/quality/tiers')) puts++;
    });
    const { user, page } = await openQuality();
    const max = await page.findByRole('spinbutton', { name: '2160p Max above (GB per hour)' });
    await user.clear(max);
    expect(max).toHaveValue(null);
    await user.click(page.getByRole('button', { name: 'Save tiers' }));

    expect(await page.findByRole('alert')).toHaveTextContent('2160p: Enter a number for each tier');
    expect(max).toHaveAttribute('aria-invalid', 'true');
    server.events.removeAllListeners();
    expect(puts).toBe(0);
  });

  it('shows an out-of-order row on that row, and resets to the defaults', async () => {
    const { user, page } = await openQuality();
    const medium = await page.findByRole('spinbutton', { name: '720p Medium from (GB per hour)' });
    await user.clear(medium);
    await user.type(medium, '9');
    await user.click(page.getByRole('button', { name: 'Save tiers' }));
    expect(await page.findByRole('alert')).toHaveTextContent('720p: Each tier must start above the one before');
    expect(medium).toHaveAttribute('aria-invalid', 'true');

    await user.click(page.getByRole('button', { name: 'Reset to defaults' }));
    await waitFor(() => {
      expect(page.queryByRole('alert')).not.toBeInTheDocument();
    });
    expect(page.getByRole('spinbutton', { name: '720p Medium from (GB per hour)' })).toHaveValue(0.7);
  });

  it('hides the tier table without settings.manage but lists your profiles', async () => {
    mockSettings.setPermissions(['library.view']);
    mockQuality.addProfile('4K HDR', { resolutions: ['2160p'], dynamicRanges: ['hdr'] });
    const { page } = await openQuality();
    const list = await page.findByRole('list', { name: 'Saved profiles' });
    expect(within(list).getByText('4K HDR')).toBeInTheDocument();
    expect(within(list).getByText('2160p · HDR')).toBeInTheDocument();
    expect(page.queryByRole('heading', { name: 'Bitrate tiers' })).not.toBeInTheDocument();
  });

  it('says how to make a profile when there are none', async () => {
    const { page } = await openQuality();
    expect(await page.findByText(/No saved profiles yet/)).toBeInTheDocument();
  });

  it('renames and deletes a profile', async () => {
    mockQuality.addProfile('Small', {});
    mockQuality.addProfile('Big', { resolutions: ['2160p'] });
    const { user, page } = await openQuality();

    await user.click(await page.findByRole('button', { name: 'Rename Small' }));
    const name = page.getByRole('textbox', { name: 'Profile name' });
    await user.clear(name);
    await user.type(name, 'big');
    await user.click(page.getByRole('button', { name: 'Save name' }));
    expect(await page.findByRole('alert')).toHaveTextContent("You already have a profile called 'big'");
    await user.clear(name);
    await user.type(name, 'Tiny');
    await user.click(page.getByRole('button', { name: 'Save name' }));
    expect(await page.findByRole('button', { name: 'Rename Tiny' })).toBeInTheDocument();

    await user.click(page.getByRole('button', { name: 'Delete Big' }));
    const confirm = page.getByRole('alertdialog', { name: 'Delete the profile Big? Its saved chips are lost.' });
    await user.click(within(confirm).getByRole('button', { name: 'Keep it' }));
    expect(mockQuality.profiles).toHaveLength(2);
    await user.click(page.getByRole('button', { name: 'Delete Big' }));
    await user.click(page.getByRole('button', { name: 'Delete profile' }));
    await waitFor(() => {
      expect(page.queryByText('Big')).not.toBeInTheDocument();
    });
    expect(mockQuality.profiles.map((p) => p.name)).toEqual(['Tiny']);
  });
});
