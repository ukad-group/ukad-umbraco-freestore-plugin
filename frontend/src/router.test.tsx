/**
 * Router Tests
 *
 * Covers the page shown for an address the app doesn't have.
 */

import { render, screen } from '@testing-library/react';
import { describe, it, expect } from 'vitest';
import { RouterProvider } from 'react-router-dom';
import { router } from './router';

describe('router', () => {
  it('shows its own page for an unknown address, not the one React Router has for developers', async () => {
    await router.navigate('/no-such-page');
    render(<RouterProvider router={router} />);

    expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Go to the start page' })).toHaveAttribute('href', '/');
    expect(screen.queryByText(/Hey developer/)).toBeNull();
  });
});
