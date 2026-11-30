import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import App from './App';
import { clearSession } from 'services/api';

// The tier runs on Vitest (vite.config.js), so App renders for real in jsdom.
describe('protected routing', () => {
  it('redirects an anonymous visitor away from a guarded route and shows the login page', () => {
    clearSession();
    window.localStorage.clear();

    render(<App />);

    // App starts at "/", which is guarded, so the visitor lands on the login form.
    expect(screen.getByRole('heading', { name: /sign in/i })).toBeInTheDocument();
    expect(screen.getByLabelText(/username/i)).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /candidates/i })).not.toBeInTheDocument();
  });
});
