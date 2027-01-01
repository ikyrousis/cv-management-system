import { beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { screen, waitFor } from '@testing-library/react';
import { COMMON_FAILURES, failWith, openPage } from 'testing/accountPages';
import { CANARY, fill, press } from 'testing/common';
import RegisterPage from './RegisterPage';

vi.mock('services/api', () => ({
  authAPI: { register: vi.fn() },
}));

import { authAPI } from 'services/api';

const PASSWORD = 'some-password-123456';

const submit = ({ email = 'ada@example.test', password = PASSWORD, repeated = password } = {}) => {
  fill('Email', email);
  fill('Password', password);
  fill('Repeat password', repeated);
  press('Create account');
};

describe('registration', () => {
  beforeEach(() => {
    vi.resetAllMocks();
  });

  it('sends the trimmed address once, and the password as typed', async () => {
    authAPI.register.mockResolvedValue({ data: {} });
    openPage('/register', <RegisterPage />);

    submit({ email: '  ada@example.test ', password: ' spaces are allowed ' });

    await waitFor(() => expect(authAPI.register).toHaveBeenCalledTimes(1));
    expect(authAPI.register).toHaveBeenCalledWith('ada@example.test', ' spaces are allowed ');
  });

  it('ends on the same page for every address, whatever the answer says', async () => {
    const pages = [];
    for (const [email, data] of [['new@example.test', { message: 'BODY-CANARY' }], ['taken@example.test', { exists: true }]]) {
      authAPI.register.mockResolvedValueOnce({ data });
      const { container, unmount } = openPage('/register', <RegisterPage />);
      submit({ email });
      await screen.findByText('If the address is new, a verification email has been sent. Check your inbox and spam folder.');
      pages.push(container.innerHTML);
      unmount();
    }

    expect(pages[1]).toBe(pages[0]);
    expect(pages[0]).not.toMatch(CANARY);
    expect(pages[0]).not.toMatch(/example\.test/);
  });

  it.each([
    ['a malformed address', { email: 'abc' }, 'Enter a valid email address.'],
    ['11 characters', { password: 'x'.repeat(11) }, 'Use 12 to 128 characters.'],
    ['129 characters', { password: 'x'.repeat(129) }, 'Use 12 to 128 characters.'],
    ['only spaces', { password: ' '.repeat(12) }, 'Use more than spaces.'],
    ['two different passwords', { repeated: 'some-password-12345' }, 'The passwords do not match.'],
  ])('sends nothing for %s', async (_name, input, message) => {
    openPage('/register', <RegisterPage />);

    submit(input);

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(authAPI.register).not.toHaveBeenCalled();
  });

  it.each([12, 128])('accepts a password of %i characters', async (length) => {
    authAPI.register.mockResolvedValue({ data: {} });
    openPage('/register', <RegisterPage />);

    submit({ password: 'x'.repeat(length) });

    await waitFor(() => expect(authAPI.register).toHaveBeenCalledTimes(1));
  });

  it.each([
    ...COMMON_FAILURES,
    [400, 'Something went wrong. Please try again.'],
    [503, 'The service is busy. Try again in a few minutes.'],
  ])('on %s keeps the form and shows its own text', async (status, message) => {
    authAPI.register.mockRejectedValueOnce(failWith(status));
    const { container } = openPage('/register', <RegisterPage />);

    submit();

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(screen.getByLabelText('Email')).toHaveValue('ada@example.test');
    expect(screen.getByRole('button', { name: 'Create account' })).toBeEnabled();
    expect(container.innerHTML).not.toMatch(CANARY);
  });
});
