import { beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { screen, waitFor } from '@testing-library/react';
import { address, COMMON_FAILURES, failWith, openPage } from 'testing/accountPages';
import { CANARY, fill, press } from 'testing/common';
import ResetPasswordPage from './ResetPasswordPage';

vi.mock('services/api', () => ({
  authAPI: { resetPassword: vi.fn() },
  clearSession: vi.fn(),
}));

import { authAPI, clearSession } from 'services/api';

const PASSWORD = 'a-new-password-123456';

const open = (search = '?token=a-b_c%2Bd') => openPage(`/reset-password${search}`, <ResetPasswordPage />);

const submit = (password = PASSWORD, repeated = password) => {
  fill('New password', password);
  fill('Repeat password', repeated);
  press('Change password');
};

describe('password reset', () => {
  beforeEach(() => {
    vi.resetAllMocks();
  });

  it('takes the token out of the address and sends nothing by itself', async () => {
    open();

    await waitFor(() => expect(address().at).toBe('/reset-password'));
    expect(authAPI.resetPassword).not.toHaveBeenCalled();
  });

  it('sends the token and the password once, ends the session of this tab and goes to the login page', async () => {
    authAPI.resetPassword.mockResolvedValue({ data: { message: 'BODY-CANARY' } });
    open();

    submit();

    await waitFor(() => expect(address()).toEqual({ at: '/login', state: { passwordChanged: true } }));
    expect(authAPI.resetPassword).toHaveBeenCalledTimes(1);
    expect(authAPI.resetPassword).toHaveBeenCalledWith('a-b_c+d', PASSWORD);
    expect(clearSession).toHaveBeenCalledTimes(1);
  });

  it.each([
    ['11 characters', ['x'.repeat(11)], 'Use 12 to 128 characters.'],
    ['129 characters', ['x'.repeat(129)], 'Use 12 to 128 characters.'],
    ['only spaces', [' '.repeat(12)], 'Use more than spaces.'],
    ['two different passwords', [PASSWORD, 'another-password'], 'The passwords do not match.'],
  ])('sends nothing for %s', async (_name, passwords, message) => {
    open();

    submit(...passwords);

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(authAPI.resetPassword).not.toHaveBeenCalled();
  });

  it('without a token offers a new link', () => {
    open('');

    expect(screen.getByText('Open the link in the password reset email to get here.')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'ask for a new link' })).toHaveAttribute('href', '/forgot-password');
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
  });

  it('a refused link says so, offers a new one and leaves the session alone', async () => {
    authAPI.resetPassword.mockRejectedValueOnce(failWith(400));
    const { container } = open();

    submit();

    expect(await screen.findByText('This link is invalid, already used or expired.')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'ask for a new link' })).toHaveAttribute('href', '/forgot-password');
    expect(clearSession).not.toHaveBeenCalled();
    expect(container.innerHTML).not.toMatch(CANARY);
  });

  it.each([
    ...COMMON_FAILURES,
    [503, 'Something went wrong. Please try again.'],
  ])('on %s keeps the form and the token', async (status, message) => {
    authAPI.resetPassword.mockRejectedValueOnce(failWith(status)).mockResolvedValueOnce({ data: {} });
    const { container } = open();

    submit();
    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(container.innerHTML).not.toMatch(CANARY);

    press('Change password');
    await waitFor(() => expect(address().at).toBe('/login'));
    expect(authAPI.resetPassword).toHaveBeenLastCalledWith('a-b_c+d', PASSWORD);
  });
});
