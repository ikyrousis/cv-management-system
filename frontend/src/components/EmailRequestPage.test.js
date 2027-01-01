import { beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { COMMON_FAILURES, failWith, openPage } from 'testing/accountPages';
import { CANARY, fill, press } from 'testing/common';
import { ForgotPasswordPage, ResendVerificationPage } from './EmailRequestPage';

vi.mock('services/api', () => ({
  authAPI: { forgotPassword: vi.fn(), resendVerification: vi.fn() },
}));

import { authAPI } from 'services/api';

describe.each([
  {
    path: '/forgot-password',
    Page: ForgotPasswordPage,
    call: 'forgotPassword',
    link: 'reset your password',
    sent: 'If the address belongs to a verified account, an email with a link to reset the password is on its way. Check your inbox and spam folder.',
  },
  {
    path: '/resend-verification',
    Page: ResendVerificationPage,
    call: 'resendVerification',
    link: 'resend the verification email',
    sent: 'If the account still needs verification, a verification email has been sent or is already on its way. Check your inbox and spam folder.',
  },
])('$path', ({ path, Page, call, link, sent }) => {
  const submit = (email = 'ada@example.test') => {
    fill('Email', email);
    press('Send the email');
  };

  beforeEach(() => {
    vi.resetAllMocks();
  });

  it('sends the trimmed address once', async () => {
    authAPI[call].mockResolvedValue({ data: {} });
    openPage(path, <Page />);

    submit('  ada@example.test ');

    await waitFor(() => expect(authAPI[call]).toHaveBeenCalledTimes(1));
    expect(authAPI[call]).toHaveBeenCalledWith('ada@example.test');
  });

  it('ends on the same page for every address, whatever the answer says', async () => {
    const pages = [];
    for (const [email, data] of [['known@example.test', { message: 'BODY-CANARY' }], ['unknown@example.test', { sent: false }]]) {
      authAPI[call].mockResolvedValueOnce({ data });
      const { container, unmount } = openPage(path, <Page />);
      submit(email);
      await screen.findByText(sent);
      pages.push(container.innerHTML);
      unmount();
    }

    expect(pages[1]).toBe(pages[0]);
    expect(pages[0]).not.toMatch(CANARY);
    expect(pages[0]).not.toMatch(/example\.test/);
  });

  it('opens an empty form again from its own link', async () => {
    authAPI[call].mockResolvedValue({ data: {} });
    openPage(path, <Page />);
    submit();

    fireEvent.click(await screen.findByRole('link', { name: link }));

    expect(await screen.findByLabelText('Email')).toHaveValue('');
  });

  it('sends nothing for a malformed address', async () => {
    openPage(path, <Page />);

    submit('abc');

    expect(await screen.findByText('Enter a valid email address.')).toBeInTheDocument();
    expect(authAPI[call]).not.toHaveBeenCalled();
  });

  it.each([
    ...COMMON_FAILURES,
    [503, 'The service is busy. Try again in a few minutes.'],
  ])('on %s keeps the form and shows its own text', async (status, message) => {
    authAPI[call].mockRejectedValueOnce(failWith(status));
    const { container } = openPage(path, <Page />);

    submit();

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(screen.getByLabelText('Email')).toHaveValue('ada@example.test');
    expect(screen.getByRole('button', { name: 'Send the email' })).toBeEnabled();
    expect(container.innerHTML).not.toMatch(CANARY);
  });
});
