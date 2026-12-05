import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { describe, expect, it } from 'vitest';
import { mockCatalogTitle } from '../mocks/attention';
import { server } from '../mocks/node';
import { renderApp } from '../test/renderApp';

describe('Catalog title page', () => {
  it("shows a catalog-only show's details and seasons", async () => {
    renderApp('/catalog?ref=tmdb%3Atv%2F2996');

    expect(await screen.findByRole('heading', { level: 1, name: 'The Office' })).toBeInTheDocument();
    expect(within(screen.getByRole('list', { name: 'Details' })).getByText('2001')).toBeInTheDocument();
    expect(within(screen.getByRole('list', { name: 'Genres' })).getByText('Comedy')).toBeInTheDocument();
    expect(screen.getByText('Not in your library.')).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Open in your library' })).not.toBeInTheDocument();
    const seasons = within(screen.getByRole('list', { name: 'Seasons' })).getAllByRole('listitem');
    expect(seasons.map((s) => s.textContent)).toEqual(['Specials2 episodes', 'Season 16 episodes', 'Series Two6 episodes', 'Season 33 episodes']);
  });

  it('links a title in the library to its library page', async () => {
    const user = userEvent.setup();
    renderApp('/catalog?ref=tmdb%3Amovie%2F329865');

    await user.click(await screen.findByRole('link', { name: 'Open in your library' }));
    expect(await screen.findByRole('heading', { level: 1, name: 'Arrival' })).toBeInTheDocument();
    expect(screen.queryByText('Not in your library.')).not.toBeInTheDocument();
  });

  it('says what went wrong and tries again', async () => {
    let fail = true;
    server.use(
      http.get('*/catalog/title', ({ request }) =>
        fail
          ? HttpResponse.json(
              { title: "The catalog didn't answer.", status: 503, code: 'metadata.unavailable', action: 'Try again in a moment.' },
              { status: 503 },
            )
          : HttpResponse.json(mockCatalogTitle(new URL(request.url).searchParams.get('ref') ?? '')),
      ),
    );
    const user = userEvent.setup();
    renderApp('/catalog?ref=tmdb%3Amovie%2F10688');

    const alert = await screen.findByRole('alert');
    expect(within(alert).getByText("The catalog didn't answer.")).toBeInTheDocument();
    fail = false;
    await user.click(within(alert).getByRole('button', { name: 'Try again' }));
    await waitFor(() => { expect(screen.getByRole('heading', { level: 1, name: 'The Arrival' })).toBeInTheDocument(); });
  });

  it('says the provider has no such title', async () => {
    renderApp('/catalog?ref=tmdb%3Amovie%2F1');
    expect(await screen.findByText('Title not found.')).toBeInTheDocument();
  });
});
