import { beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import LoginPage from './LoginPage';

// Mocked at the module boundary the page calls (authAPI.login), so the component's own
// branches - status to message - are what these tests exercise. The canary values below
// prove the other rule: nothing from err.response.data or err.message is ever rendered.
vi.mock('services/api', () => ({
  authAPI: { login: vi.fn() },
  setSession: vi.fn(),
}));

import { authAPI } from 'services/api';

const canary = { response: { status: 0, data: { title: 'BODY-CANARY', detail: 'MESSAGE-CANARY' } } };

const submitWith = async (rejection) => {
  authAPI.login.mockRejectedValueOnce(rejection);
  render(
    <MemoryRouter>
      <LoginPage />
    </MemoryRouter>,
  );
  fireEvent.change(screen.getByLabelText(/email/i), { target: { value: 'ada@example.test' } });
  fireEvent.change(screen.getByLabelText(/password/i), { target: { value: 'some-password-123456' } });
  fireEvent.click(screen.getByRole('button', { name: /sign in/i }));
};

describe('login page links and notice', () => {
  const links = () => screen.getAllByRole('link').map((link) => link.getAttribute('href'));
  const ALL = ['/register', '/forgot-password', '/resend-verification'];

  it('offers the same three links before and after a refused login', async () => {
    await submitWith({ ...canary, response: { ...canary.response, status: 401 } });
    expect(links()).toEqual(ALL);

    expect(await screen.findByText('Email or password is incorrect.')).toBeInTheDocument();
    expect(links()).toEqual(ALL);
  });

  it('says that the password was changed only when the reset page sent the visitor here', () => {
    const NOTICE = 'Password changed. Sign in with the new password.';
    const open = (state) => render(
      <MemoryRouter initialEntries={[{ pathname: '/login', state }]}>
        <LoginPage />
      </MemoryRouter>,
    );

    const { unmount } = open(undefined);
    expect(screen.queryByText(NOTICE)).not.toBeInTheDocument();
    unmount();

    open({ passwordChanged: true });
    expect(screen.getByText(NOTICE)).toBeInTheDocument();
  });
});

describe('login page error messages', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('names the field pair on a 401, without guessing a cause', async () => {
    await submitWith({ ...canary, response: { ...canary.response, status: 401 } });
    expect(await screen.findByText('Email or password is incorrect.')).toBeInTheDocument();
    expect(screen.queryByText(/BODY-CANARY|MESSAGE-CANARY/)).not.toBeInTheDocument();
  });

  it('points at the window on a 429', async () => {
    await submitWith({ ...canary, response: { ...canary.response, status: 429 } });
    expect(
      await screen.findByText('Too many attempts. Wait a few minutes and try again.'),
    ).toBeInTheDocument();
    expect(screen.queryByText(/BODY-CANARY|MESSAGE-CANARY/)).not.toBeInTheDocument();
  });

  it('treats a 400 like a 401: one generic rejection line', async () => {
    await submitWith({ ...canary, response: { ...canary.response, status: 400 } });
    expect(await screen.findByText('Email or password is incorrect.')).toBeInTheDocument();
    expect(screen.queryByText(/BODY-CANARY|MESSAGE-CANARY/)).not.toBeInTheDocument();
  });

  it.each([502, 503, 504])('blames reachability on a %i', async (status) => {
    await submitWith({ ...canary, response: { ...canary.response, status } });
    expect(
      await screen.findByText("Can't reach the server. Try again in a moment."),
    ).toBeInTheDocument();
    expect(screen.queryByText(/BODY-CANARY|MESSAGE-CANARY/)).not.toBeInTheDocument();
  });

  it('blames reachability when no response exists at all', async () => {
    await submitWith({ message: 'NETWORK-CANARY' });
    expect(
      await screen.findByText("Can't reach the server. Try again in a moment."),
    ).toBeInTheDocument();
    expect(screen.queryByText(/NETWORK-CANARY/)).not.toBeInTheDocument();
  });

  it.each([
    ['bare word', 'abc'],
    ['dotless domain', '123@q'],
  ])('shows an inline message and sends nothing for %s', async (_name, value) => {
    render(
      <MemoryRouter>
        <LoginPage />
      </MemoryRouter>,
    );
    fireEvent.change(screen.getByLabelText(/email/i), { target: { value } });
    fireEvent.change(screen.getByLabelText(/password/i), { target: { value: 'some-password-123456' } });
    fireEvent.click(screen.getByRole('button', { name: /sign in/i }));

    expect(await screen.findByText('Enter a valid email address.')).toBeInTheDocument();
    expect(authAPI.login).not.toHaveBeenCalled();
  });

  it('sends exactly one request, with the trimmed address, for a well-formed one', async () => {
    authAPI.login.mockResolvedValueOnce({ data: { token: 'a-token', expiresAtUtc: '2030-01-01T00:00:00Z' } });
    render(
      <MemoryRouter>
        <LoginPage />
      </MemoryRouter>,
    );
    fireEvent.change(screen.getByLabelText(/email/i), { target: { value: '  ada@example.com  ' } });
    fireEvent.change(screen.getByLabelText(/password/i), { target: { value: 'some-password-123456' } });
    fireEvent.click(screen.getByRole('button', { name: /sign in/i }));

    await waitFor(() => expect(authAPI.login).toHaveBeenCalledTimes(1));
    expect(authAPI.login).toHaveBeenCalledWith('ada@example.com', 'some-password-123456');
    expect(screen.queryByText('Enter a valid email address.')).not.toBeInTheDocument();
  });

  it('shows an inline message and sends nothing for an empty password', async () => {
    render(
      <MemoryRouter>
        <LoginPage />
      </MemoryRouter>,
    );
    fireEvent.change(screen.getByLabelText(/email/i), { target: { value: 'ada@example.com' } });
    fireEvent.change(screen.getByLabelText(/password/i), { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: /sign in/i }));

    expect(await screen.findByText('Enter your password.')).toBeInTheDocument();
    expect(authAPI.login).not.toHaveBeenCalled();
  });

  it('clears a field message as soon as that field is edited', async () => {
    render(
      <MemoryRouter>
        <LoginPage />
      </MemoryRouter>,
    );
    const emailField = screen.getByLabelText(/email/i);
    fireEvent.change(emailField, { target: { value: 'abc' } });
    fireEvent.change(screen.getByLabelText(/password/i), { target: { value: 'some-password-123456' } });
    fireEvent.click(screen.getByRole('button', { name: /sign in/i }));
    expect(await screen.findByText('Enter a valid email address.')).toBeInTheDocument();

    // Editing the email field clears its own message and nothing else waits for submit.
    fireEvent.change(emailField, { target: { value: 'ada@example.com' } });
    expect(screen.queryByText('Enter a valid email address.')).not.toBeInTheDocument();

    // Same for the password field: empty submit, then an edit clears it.
    fireEvent.change(screen.getByLabelText(/password/i), { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: /sign in/i }));
    expect(await screen.findByText('Enter your password.')).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText(/password/i), { target: { value: 'x' } });
    expect(screen.queryByText('Enter your password.')).not.toBeInTheDocument();
  });

  it('falls back to a neutral retry on any other status', async () => {
    await submitWith({ ...canary, response: { ...canary.response, status: 500 } });
    expect(await screen.findByText('Login failed. Please try again.')).toBeInTheDocument();
    expect(screen.queryByText(/BODY-CANARY|MESSAGE-CANARY/)).not.toBeInTheDocument();
  });
});
