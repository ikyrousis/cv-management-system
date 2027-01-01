import { beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { screen, waitFor } from '@testing-library/react';
import { address, COMMON_FAILURES, failWith, openPage } from 'testing/accountPages';
import { CANARY, press } from 'testing/common';
import VerifyEmailPage from './VerifyEmailPage';

vi.mock('services/api', () => ({
  authAPI: { verifyEmail: vi.fn() },
}));

import { authAPI } from 'services/api';

const open = (search = '?token=a-b_c%2Bd') => openPage(`/verify-email${search}`, <React.StrictMode><VerifyEmailPage /></React.StrictMode>);

describe('email verification', () => {
  beforeEach(() => {
    vi.resetAllMocks();
  });

  it('takes the token out of the address and sends nothing before the click', async () => {
    open();

    await waitFor(() => expect(address().at).toBe('/verify-email'));
    expect(screen.getByRole('button', { name: 'Verify my email' })).toBeEnabled();
    expect(authAPI.verifyEmail).not.toHaveBeenCalled();
  });

  it('a click sends the decoded token once and leads to the login page', async () => {
    authAPI.verifyEmail.mockResolvedValue({ data: { message: 'BODY-CANARY' } });
    const { container } = open();

    press('Verify my email');

    expect(await screen.findByText('Email verified. You can sign in now.')).toBeInTheDocument();
    expect(authAPI.verifyEmail).toHaveBeenCalledTimes(1);
    expect(authAPI.verifyEmail).toHaveBeenCalledWith('a-b_c+d');
    expect(screen.getByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/login');
    expect(container.innerHTML).not.toMatch(CANARY);
  });

  it.each(['', '?token='])('without a token (%s) offers a new email and sends nothing', (search) => {
    open(search);

    expect(screen.getByText('Open the link in the verification email to get here.')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'ask for a new email' })).toHaveAttribute('href', '/resend-verification');
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
  });

  it('a refused link says so and offers a new email', async () => {
    authAPI.verifyEmail.mockRejectedValueOnce(failWith(400));
    const { container } = open();

    press('Verify my email');

    expect(await screen.findByText('This link is invalid, already used or expired.')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'ask for a new email' })).toHaveAttribute('href', '/resend-verification');
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
    expect(container.innerHTML).not.toMatch(CANARY);
  });

  it.each([
    ...COMMON_FAILURES,
    [503, 'Something went wrong. Please try again.'],
  ])('on %s the same link can be tried again', async (status, message) => {
    authAPI.verifyEmail.mockRejectedValueOnce(failWith(status)).mockResolvedValueOnce({ data: {} });
    const { container } = open();

    press('Verify my email');
    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(container.innerHTML).not.toMatch(CANARY);

    press('Verify my email');
    expect(await screen.findByText('Email verified. You can sign in now.')).toBeInTheDocument();
    expect(authAPI.verifyEmail).toHaveBeenLastCalledWith('a-b_c+d');
  });
});
