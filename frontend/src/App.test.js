import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App from './App';
import api, { LOGOUT_TIMEOUT_MS, clearSession, hasToken, setSession } from 'services/api';

const respond = (config, status, data = null) => ({ data, status, statusText: '', headers: {}, config });

const httpError = (config, status, data = null) =>
  Object.assign(new Error('CALL-CANARY'), { config, response: respond(config, status, data) });

// The tier runs on Vitest (vite.config.js), so App renders for real in jsdom.
describe('protected routing', () => {
  afterEach(() => {
    delete api.defaults.adapter;
  });

  it('redirects an anonymous visitor away from a guarded route and shows the login page', async () => {
    clearSession();
    window.localStorage.clear();
    // Answered here: a real connection attempt can take longer than the test waits.
    api.defaults.adapter = async (config) => {
      throw httpError(config, 401);
    };

    render(<App />);

    // App starts at "/", which is guarded. Readiness now waits for the one silent cookie
    // refresh (which cannot succeed for an anonymous visitor), so the login form arrives
    // asynchronously - the assertions themselves are unchanged.
    expect(await screen.findByRole('heading', { name: /sign in/i })).toBeInTheDocument();
    expect(screen.getByLabelText(/email/i)).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /candidates/i })).not.toBeInTheDocument();
  });
});

describe('account pages', () => {
  const answer = (status) => {
    api.defaults.adapter = async (config) => {
      if (status >= 400) {
        throw httpError(config, status);
      }

      return respond(config, status, {});
    };
  };

  const openAt = (path) => {
    window.history.pushState({}, '', path);
    render(<App />);
  };

  beforeEach(() => {
    clearSession();
  });

  afterEach(() => {
    delete api.defaults.adapter;
    clearSession();
    window.history.pushState({}, '', '/');
  });

  it.each([
    ['/register', 'Create an account'],
    ['/resend-verification', 'Resend the verification email'],
    ['/forgot-password', 'Forgot your password?'],
    ['/verify-email?token=a-token', 'Verify your email address'],
    ['/reset-password?token=a-token', 'Choose a new password'],
  ])('%s opens without a session', async (path, heading) => {
    answer(401);
    openAt(path);

    expect(await screen.findByRole('heading', { name: heading })).toBeInTheDocument();
    await waitFor(() => expect(window.location.search).toBe(''));
    expect(window.location.pathname).toBe(path.split('?')[0]);
  });

  it('a login the API refuses, as it does for an unverified account, opens no protected page', async () => {
    answer(401);
    openAt('/login');
    fireEvent.change(await screen.findByLabelText('Email'), { target: { value: 'unverified@example.test' } });
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'some-password-123456' } });
    fireEvent.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(await screen.findByText('Email or password is incorrect.')).toBeInTheDocument();
    expect(hasToken()).toBe(false);
    act(() => {
      window.history.pushState({}, '', '/candidates');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument();
    expect(window.location.pathname).toBe('/login');
  });

  it('a password reset signs this tab out', async () => {
    answer(200);
    setSession({ token: 'live-token' });
    openAt('/reset-password?token=a-token');
    expect(screen.getByRole('button', { name: 'Logout' })).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText('New password'), { target: { value: 'a-new-password-123456' } });
    fireEvent.change(screen.getByLabelText('Repeat password'), { target: { value: 'a-new-password-123456' } });
    fireEvent.click(screen.getByRole('button', { name: 'Change password' }));

    expect(await screen.findByText('Password changed. Sign in with the new password.')).toBeInTheDocument();
    expect(hasToken()).toBe(false);
    expect(screen.queryByRole('button', { name: 'Logout' })).not.toBeInTheDocument();
  });
});

// Mocked at the HTTP layer, as in services/api.test.js: the axios adapter stands where the network
// would, so the real logout call and the real interceptors (bearer, 401 -> refresh -> retry) run.
describe('logout in the navbar', () => {
  const FAILURE_MESSAGE = 'Sign-out did not complete. Check your connection and try again.';

  const networkError = (config) => Object.assign(new Error('CALL-CANARY'), { config });

  // Each route handler answers or throws; the candidates page behind the navbar loads empty.
  const serve = (routes) => {
    const calls = [];
    api.defaults.adapter = async (config) => {
      calls.push(config);
      const handler = routes[config.url];
      return handler ? handler(config) : respond(config, 200, []);
    };
    return { calls, to: (url) => calls.filter((config) => config.url === url) };
  };

  const clickLogout = () => fireEvent.click(screen.getByRole('button', { name: /logout/i }));

  let assign;

  beforeEach(() => {
    // jsdom cannot perform a document navigation, so the interceptor's redirect is recorded; the
    // router still reads the real address through the stub.
    assign = vi.fn();
    vi.stubGlobal('location', new Proxy({ assign }, {
      get: (stub, key) => (key in stub ? stub[key] : document.location[key]),
    }));
    window.history.pushState({}, '', '/candidates');
    setSession({ token: 'live-token' });
  });

  afterEach(() => {
    vi.useRealTimers();
    delete api.defaults.adapter;
    vi.unstubAllGlobals();
    clearSession();
  });

  const expectStillSignedIn = async () => {
    expect(await screen.findByText(FAILURE_MESSAGE)).toBeInTheDocument();
    expect(hasToken()).toBe(true);
    expect(assign).not.toHaveBeenCalled();
    expect(document.location.pathname).toBe('/candidates');
    expect(screen.queryByRole('heading', { name: /sign in/i })).not.toBeInTheDocument();
    // Nothing from the error object reaches the page.
    expect(screen.queryByText(/CANARY/)).not.toBeInTheDocument();
  };

  it('a rejected logout keeps the user signed in and shows the fixed message', async () => {
    const http = serve({
      '/auth/logout': (config) => {
        throw httpError(config, 503, { detail: 'BODY-CANARY' });
      },
    });

    render(<App />);
    clickLogout();

    await expectStillSignedIn();
    expect(http.to('/auth/logout')).toHaveLength(1);
  });

  it('a successful logout lands on the login page', async () => {
    const http = serve({ '/auth/logout': (config) => respond(config, 204) });

    render(<App />);
    clickLogout();

    expect(await screen.findByRole('heading', { name: /sign in/i })).toBeInTheDocument();
    expect(document.location.pathname).toBe('/login');
    expect(hasToken()).toBe(false);
    expect(screen.queryByText(FAILURE_MESSAGE)).not.toBeInTheDocument();

    const [logout] = http.to('/auth/logout');
    expect(logout.method).toBe('post');
    expect(logout.headers.Authorization).toBe('Bearer live-token');
  });

  it('the next attempt clears the message before its outcome is known', async () => {
    let finishRetry;
    let attempts = 0;
    serve({
      '/auth/logout': (config) => {
        attempts += 1;
        if (attempts === 1) {
          throw networkError(config);
        }
        return new Promise((resolve) => {
          finishRetry = () => resolve(respond(config, 204));
        });
      },
    });

    render(<App />);
    clickLogout();
    await screen.findByText(FAILURE_MESSAGE);

    clickLogout();
    await waitFor(() => expect(finishRetry).toBeDefined());
    expect(screen.queryByText(FAILURE_MESSAGE)).not.toBeInTheDocument();
    expect(hasToken()).toBe(true);

    finishRetry();
    expect(await screen.findByRole('heading', { name: /sign in/i })).toBeInTheDocument();
  });

  it('a logout that gets no answer times out, with the button disabled until then', async () => {
    vi.useFakeTimers();
    // The server never answers. Like the browser's transport, the adapter gives up only when the
    // request carries a timeout, so a call without one would hang here for good.
    const http = serve({
      '/auth/logout': (config) => new Promise((_, reject) => {
        if (config.timeout) {
          setTimeout(() => reject(networkError(config)), config.timeout);
        }
      }),
    });
    const advance = (ms) => act(() => vi.advanceTimersByTimeAsync(ms));

    render(<App />);
    const button = screen.getByRole('button', { name: /logout/i });
    clickLogout();
    await advance(LOGOUT_TIMEOUT_MS - 1);

    expect(button).toBeDisabled();
    expect(screen.queryByText(FAILURE_MESSAGE)).not.toBeInTheDocument();
    clickLogout();
    await advance(0);
    expect(http.to('/auth/logout')).toHaveLength(1);

    await advance(1);

    expect(screen.getByText(FAILURE_MESSAGE)).toBeInTheDocument();
    expect(button).toBeEnabled();
    expect(hasToken()).toBe(true);
    expect(document.location.pathname).toBe('/candidates');
    expect(LOGOUT_TIMEOUT_MS).toBe(10_000);
  });

  it('a throttled logout refreshes the expired session and then signs out', async () => {
    // The API throttles logout only for callers whose access token it did not accept.
    const http = serve({
      '/auth/logout': (config) => {
        if (config.headers.Authorization === 'Bearer live-token') {
          throw httpError(config, 429);
        }
        return respond(config, 204);
      },
      '/auth/refresh': (config) => respond(config, 200, { token: 'fresh-token' }),
    });

    render(<App />);
    clickLogout();

    expect(await screen.findByRole('heading', { name: /sign in/i })).toBeInTheDocument();
    expect(hasToken()).toBe(false);
    expect(http.to('/auth/logout')).toHaveLength(2);
    expect(http.to('/auth/refresh')).toHaveLength(1);
  });

  it('a 401 whose refresh fails on the network keeps the user signed in', async () => {
    const http = serve({
      '/auth/logout': (config) => {
        throw httpError(config, 401);
      },
      '/auth/refresh': (config) => {
        throw networkError(config);
      },
    });

    render(<App />);
    clickLogout();

    await expectStillSignedIn();
    expect(http.to('/auth/refresh')).toHaveLength(1);
  });

  it('a 401 whose refresh is refused ends the session and goes to the login page', async () => {
    serve({
      '/auth/logout': (config) => {
        throw httpError(config, 401);
      },
      '/auth/refresh': (config) => {
        throw httpError(config, 401);
      },
    });

    const { unmount } = render(<App />);
    clickLogout();

    await waitFor(() => expect(assign).toHaveBeenCalledWith('/login'));
    expect(hasToken()).toBe(false);

    // The redirect comes before the rejection reaches the navbar: let that settle, then the
    // page must not claim the sign-out failed.
    await act(() => new Promise((resolve) => {
      setTimeout(resolve, 0);
    }));
    expect(screen.queryByText(FAILURE_MESSAGE)).not.toBeInTheDocument();

    // Play out the document load the redirect causes: a fresh app at /login, still refused.
    unmount();
    window.history.pushState({}, '', '/login');
    render(<App />);
    expect(await screen.findByRole('heading', { name: /sign in/i })).toBeInTheDocument();
    expect(hasToken()).toBe(false);
  });
});
