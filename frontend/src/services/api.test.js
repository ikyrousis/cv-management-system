import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AxiosError } from 'axios';
import api, {
  authAPI,
  candidatesAPI,
  clearSession,
  hasToken,
  resumeSession,
  setSession,
} from './api';

// The tier mocks at the HTTP layer, not the api instance: every case swaps the axios adapter,
// which sits where the network would, so the real request interceptor (bearer injection), the
// real response interceptor (401 -> refresh -> retry) and the real single-flight execute as in
// the browser. With the cookie transport the client holds only the access token; the adapter
// stands in for the browser+server pair that carries the HttpOnly cookie.
const ok = (config, data, setCookie) => ({
  data,
  status: 200,
  statusText: 'OK',
  headers: setCookie ? { 'set-cookie': setCookie } : {},
  config,
});

const httpError = (config, status, data) => {
  const error = new Error(`Request failed with status code ${status}`);
  error.config = config;
  error.response = { status, data, headers: {}, config };
  return error;
};

const delay = (config, data, ms) =>
  new Promise((resolve) => {
    setTimeout(() => resolve(ok(config, data)), ms);
  });

const serveWith = (handler) => {
  const calls = [];
  api.defaults.adapter = async (config) => {
    calls.push(config);
    return handler(config);
  };
  return calls;
};

const wirePath = (config) => `${config.baseURL ?? ''}${config.url}`;

const SESSION = { token: 'fresh-access', expiresAtUtc: '2030-01-01T00:00:00Z' };
const COOKIE = '__Host-refresh-token=server-side-value; path=/; httponly; secure; samesite=strict';

describe('session refresh over /api with the cookie transport', () => {
  beforeEach(() => {
    window.localStorage.clear();
    clearSession();
  });

  afterEach(() => {
    delete api.defaults.adapter;
  });

  it('posts the refresh to /api/auth/refresh with no body and no readable credential', async () => {
    const calls = serveWith((config) => {
      if (wirePath(config) === '/api/auth/refresh') {
        return ok(config, SESSION, COOKIE);
      }
      return ok(config, []);
    });

    setSession({ token: null });
    expect(await resumeSession()).toBe(true);

    const refresh = calls.find((config) => config.url === '/auth/refresh');
    expect(refresh).toBeDefined();
    expect(wirePath(refresh)).toBe('/api/auth/refresh');
    // Nothing travels in the body: the credential rides the cookie the browser owns.
    expect(refresh.data ?? '').toBe('');
    // Only the access half reaches script at any point.
    expect(JSON.stringify(refresh.headers ?? {})).not.toMatch(/refresh/i);
    expect(hasToken()).toBe(true);
  });

  it('a malformed 2xx clears the session exactly like a failure', async () => {
    // Driven through a protected request: the 401 triggers the refresh, the refresh answers a
    // 200 the client must refuse. Three shapes, one outcome: session dropped, request fails.
    const shapes = ['unexpected text body', {}, { expiresAtUtc: '2030-01-01T00:00:00Z' }];
    for (const body of shapes) {
      serveWith((config) => {
        if (config.url === '/auth/refresh') {
          return ok(config, body);
        }
        throw httpError(config, 401, null);
      });
      setSession({ token: 'about-to-die' });
      await expect(candidatesAPI.getById(7)).rejects.toThrow();
      expect(hasToken()).toBe(false);
    }

    // And a refused refresh behaves identically.
    serveWith((config) => {
      if (config.url === '/auth/refresh') {
        throw httpError(config, 401, {});
      }
      throw httpError(config, 401, null);
    });
    setSession({ token: 'about-to-die-again' });
    await expect(candidatesAPI.getById(7)).rejects.toThrow();
    expect(hasToken()).toBe(false);
  });

  it('a failed refresh clears the session', async () => {
    serveWith((config) => {
      throw httpError(config, 401, {});
    });
    setSession({ token: null });

    expect(await resumeSession()).toBe(false);
    expect(hasToken()).toBe(false);
  });

  it('the module sweep removes a legacy localStorage value on load', async () => {
    window.localStorage.setItem('cv-management-refresh-token', 'left-over-from-the-old-key');
    window.localStorage.setItem('unrelated', 'kept');

    // Re-run the module factory with the legacy value present, exactly as a page load would.
    vi.resetModules();
    await import('./api');

    expect(window.localStorage.getItem('cv-management-refresh-token')).toBeNull();
    expect(window.localStorage.getItem('unrelated')).toBe('kept');
  });

  it('nothing is ever written to localStorage during a session lifecycle', async () => {
    serveWith((config) => {
      if (config.url === '/auth/refresh') {
        return ok(config, SESSION, COOKIE);
      }
      return ok(config, { id: 1 });
    });

    await resumeSession();
    await authAPI.login('ada', 'some-password-123456');
    await authAPI.logout();
    await resumeSession();

    expect(window.localStorage.length).toBe(0);
  });

  it('the login call sends the address as email', async () => {
    const calls = serveWith((config) => ok(config, SESSION, COOKIE));

    await authAPI.login('ada@example.test', 'some-password-123456');

    const login = calls.find((config) => config.url === '/auth/login');
    expect(login).toBeDefined();
    const body = JSON.parse(login.data);
    expect(body).toEqual({ email: 'ada@example.test', password: 'some-password-123456' });
    expect(body).not.toHaveProperty('username');
  });

  it.each([
    ['register', ['ada@example.test', 'some-password-123456'], '/api/auth/register', { email: 'ada@example.test', password: 'some-password-123456' }],
    ['verifyEmail', ['a-token'], '/api/auth/verify', { token: 'a-token' }],
    ['resendVerification', ['ada@example.test'], '/api/auth/resend', { email: 'ada@example.test' }],
    ['forgotPassword', ['ada@example.test'], '/api/auth/forgot-password', { email: 'ada@example.test' }],
    ['resetPassword', ['a-token', 'some-password-123456'], '/api/auth/reset-password', { token: 'a-token', newPassword: 'some-password-123456' }],
  ])('%s sends one request, the secrets in its body only', async (call, args, path, body) => {
    const calls = serveWith((config) => ok(config, {}));

    await authAPI[call](...args);

    expect(calls).toHaveLength(1);
    expect(calls[0].method).toBe('post');
    expect(wirePath(calls[0])).toBe(path);
    expect(calls[0].params).toBeUndefined();
    expect(JSON.parse(calls[0].data)).toEqual(body);
  });

  it('a 401 buys one refresh and the original request is retried', async () => {
    let candidateHits = 0;
    let refreshCalls = 0;
    serveWith((config) => {
      if (config.url === '/auth/refresh') {
        refreshCalls += 1;
        return ok(config, SESSION, COOKIE);
      }

      candidateHits += 1;
      if (candidateHits === 1) {
        throw httpError(config, 401, null);
      }
      expect(config.headers.Authorization).toBe('Bearer fresh-access');
      return ok(config, { id: 7, firstName: 'Ada' });
    });

    setSession({ token: 'stale-access' });

    const response = await candidatesAPI.getById(7);
    expect(response.data.id).toBe(7);
    expect(candidateHits).toBe(2); // the original, then exactly one retry
    expect(refreshCalls).toBe(1);
  });

  it('a 429 from any other route is no reason to refresh', async () => {
    const calls = serveWith((config) => {
      throw httpError(config, 429, null);
    });
    setSession({ token: 'live-access' });

    await expect(candidatesAPI.getById(7)).rejects.toMatchObject({ response: { status: 429 } });
    expect(calls).toHaveLength(1);
    expect(hasToken()).toBe(true);
  });

  it('a refresh that failed on the network does not block the next one', async () => {
    let refreshCalls = 0;
    serveWith((config) => {
      if (config.url === '/auth/refresh') {
        refreshCalls += 1;
        if (refreshCalls === 1) {
          throw Object.assign(new Error('Network Error'), { config });
        }
        return ok(config, SESSION, COOKIE);
      }

      if (config.headers.Authorization !== 'Bearer fresh-access') {
        throw httpError(config, 401, null);
      }
      return ok(config, { id: 7, firstName: 'Ada' });
    });

    setSession({ token: 'stale-access' });

    // The caller gets its own 401 back and the session survives.
    await expect(candidatesAPI.getById(7)).rejects.toMatchObject({ response: { status: 401 } });
    expect(hasToken()).toBe(true);
    expect(refreshCalls).toBe(1);

    const response = await candidatesAPI.getById(7);
    expect(response.data.id).toBe(7);
    expect(refreshCalls).toBe(2);
  });

  it('concurrent 401s share one refresh', async () => {
    let refreshCalls = 0;
    const firstSightings = [];
    let seen = 0;

    serveWith((config) => {
      if (config.url === '/auth/refresh') {
        refreshCalls += 1;
        // Slow enough that both failing requests are waiting on the same flight.
        return delay(config, SESSION, 30);
      }

      seen += 1;
      if (seen <= 2) {
        firstSightings.push(config.url);
        throw httpError(config, 401, null);
      }
      return ok(config, []);
    });

    setSession({ token: 'stale-access' });

    const [candidates, degrees] = await Promise.all([
      candidatesAPI.getPage(1),
      api.get('/degrees'),
    ]);

    expect(refreshCalls).toBe(1);
    expect(candidates).toBeDefined();
    expect(degrees).toBeDefined();
    expect(firstSightings.filter((url) => url === '/candidates')).toHaveLength(1);
    expect(firstSightings.filter((url) => url === '/degrees')).toHaveLength(1);
  });
});

// jsdom has no Web Locks, so the suites above run on the in-tab guard alone. Here a stand-in grants
// one holder at a time in request order, as the browser does, and each tab is its own copy of the
// module: tabs share the cookie and the lock, never memory.
describe('refresh across tabs', () => {
  const installLocks = () => {
    const requests = [];
    let queue = Promise.resolve();
    const request = (name, run) => {
      requests.push(name);
      const turn = queue.then(() => run({ name }));
      queue = turn.catch(() => {});
      return turn;
    };
    Object.defineProperty(window.navigator, 'locks', { configurable: true, value: { request } });
    return requests;
  };

  // One browser and the API behind it: the request leaves with the cookie of that moment, the API
  // accepts each credential once and ends the session on a replay, and the new cookie lands only
  // with the response. A login ends the session behind the old cookie the moment it is processed.
  const openBrowser = () => {
    const browser = { cookie: 'credential-1', accepted: 'credential-1', refreshes: 0, replays: 0 };
    const pause = () => new Promise((resolve) => {
      setTimeout(resolve, 10);
    });

    // The browser's transport gives up only when the request carries a timeout.
    const hang = (config) => new Promise((_, reject) => {
      if (config.timeout) {
        setTimeout(() => reject(new AxiosError('timeout', 'ECONNABORTED', config)), config.timeout);
      }
    });

    const adapter = async (config) => {
      if (config.url === '/auth/login') {
        if (browser.hung) {
          await hang(config);
        }
        browser.accepted = 'credential-of-the-login';
        await pause();
        browser.cookie = 'credential-of-the-login';
        return ok(config, { ...SESSION, token: 'access-of-the-login' });
      }

      if (config.url !== '/auth/refresh') {
        if (config.headers.Authorization === 'Bearer stale-access') {
          throw httpError(config, 401, null);
        }
        return ok(config, []);
      }

      const presented = browser.cookie;
      browser.refreshes += 1;
      const attempt = browser.refreshes;
      await pause();
      if (browser.hung) {
        await hang(config);
      }
      if (browser.offline) {
        throw new AxiosError('Network Error', 'ERR_NETWORK', config);
      }
      if (browser.refuses) {
        throw httpError(config, browser.refuses, {});
      }
      if (presented !== browser.accepted) {
        browser.replays += 1;
        browser.accepted = null;
        throw httpError(config, 401, {});
      }
      browser.accepted = `credential-${attempt + 1}`;
      const issued = browser.accepted;
      await pause();
      browser.cookie = issued;
      return ok(config, { ...SESSION, token: `access-${attempt}` });
    };

    browser.openTab = async () => {
      vi.resetModules();
      const tab = await import('./api');
      tab.default.defaults.adapter = adapter;
      return tab;
    };

    return browser;
  };

  afterEach(() => {
    vi.useRealTimers();
    delete window.navigator.locks;
  });

  it('a refresh that gets no answer times out and keeps the session', async () => {
    installLocks();
    const browser = openBrowser();
    const tab = await browser.openTab();
    tab.setSession({ token: 'stale-access' });
    browser.hung = true;
    vi.useFakeTimers();

    const settled = vi.fn();
    const request = tab.candidatesAPI.getPage(1).catch((error) => error).finally(settled);
    await vi.advanceTimersByTimeAsync(tab.REFRESH_TIMEOUT_MS);
    expect(settled).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(20);

    // The caller gets its own 401 back; no answer says nothing about the cookie, so nobody is
    // signed out.
    expect(settled).toHaveBeenCalled();
    expect((await request).response.status).toBe(401);
    expect(tab.hasToken()).toBe(true);
    // The retry belongs to page load alone: an open page keeps its session and asks again later.
    expect(browser.refreshes).toBe(1);
  });

  it.each(['hung', 'offline'])('a page load whose refresh is %s tries once more, at once', async (fault) => {
    installLocks();
    const browser = openBrowser();
    const tab = await browser.openTab();
    browser[fault] = true;
    vi.useFakeTimers();

    const resumed = tab.resumeSession();
    // Up to the first failure and no further: the second attempt has left, with no pause between.
    await vi.advanceTimersByTimeAsync(fault === 'hung' ? tab.REFRESH_TIMEOUT_MS + 10 : 10);
    expect(browser.refreshes).toBe(2);
    browser[fault] = false;
    await vi.advanceTimersByTimeAsync(50);

    expect(await resumed).toBe(true);
    expect(tab.hasToken()).toBe(true);
  });

  it.each(['hung', 'offline'])('a page load whose refresh stays %s stops after the second try', async (fault) => {
    installLocks();
    const browser = openBrowser();
    const tab = await browser.openTab();
    browser[fault] = true;
    vi.useFakeTimers();

    const resumed = tab.resumeSession();
    await vi.advanceTimersByTimeAsync(5 * tab.REFRESH_TIMEOUT_MS);

    expect(await resumed).toBe(false);
    expect(browser.refreshes).toBe(2);
  });

  it.each([401, 403, 500])('a page load whose refresh is answered %i does not try again', async (status) => {
    installLocks();
    const browser = openBrowser();
    const tab = await browser.openTab();
    browser.refuses = status;

    expect(await tab.resumeSession()).toBe(false);
    expect(browser.refreshes).toBe(1);
  });

  it('a tab queued behind a hung refresh waits for one timeout, inside the API grace', async () => {
    installLocks();
    const browser = openBrowser();
    const [first, second] = [await browser.openTab(), await browser.openTab()];
    browser.hung = true;
    vi.useFakeTimers();

    const stuck = first.resumeSession();
    const queued = second.resumeSession();
    await vi.advanceTimersByTimeAsync(first.REFRESH_TIMEOUT_MS);
    browser.hung = false;
    await vi.advanceTimersByTimeAsync(50);

    // The queued tab went next; the stuck one took its second try after it, with the new cookie.
    expect(await queued).toBe(true);
    expect(await stuck).toBe(true);
    expect(browser.replays).toBe(0);
    // CvAuth:RefreshGraceSeconds is 10 by default: a lost answer must be retried before that.
    expect(first.REFRESH_TIMEOUT_MS).toBeLessThan(10_000);
  });

  it('two tabs loading at once both resume, and neither replays the other', async () => {
    installLocks();
    const browser = openBrowser();
    const [first, second] = [await browser.openTab(), await browser.openTab()];

    const resumed = await Promise.all([first.resumeSession(), second.resumeSession()]);

    expect(resumed).toEqual([true, true]);
    expect(browser.refreshes).toBe(2);
    expect(browser.replays).toBe(0);
    // The session is still renewable: the cookie the browser holds is the one the API accepts.
    expect(browser.cookie).toBe(browser.accepted);
  });

  it.each(['refresh', 'login'])('a login and a refresh in another tab, %s first, keep the new session', async (order) => {
    installLocks();
    const browser = openBrowser();
    const [other, page] = [await browser.openTab(), await browser.openTab()];

    const refresh = () => other.resumeSession();
    const login = () => page.authAPI.login('ada@example.test', 'some-password-123456');
    const [resumed, response] = order === 'refresh'
      ? await Promise.all([refresh(), login()])
      : (await Promise.all([login(), refresh()])).reverse();

    expect(resumed).toBe(true);
    expect(response.data.token).toBe('access-of-the-login');
    // The API saw no replay, so it ended nothing: the session the browser now holds still renews.
    expect(browser.replays).toBe(0);
    const next = await browser.openTab();
    expect(await next.resumeSession()).toBe(true);
  });

  it('a hung login gives up as a refresh does and hands the lock on', async () => {
    installLocks();
    const browser = openBrowser();
    const [page, other] = [await browser.openTab(), await browser.openTab()];
    browser.hung = true;
    vi.useFakeTimers();

    const failed = page.authAPI.login('ada@example.test', 'some-password-123456').catch((error) => error);
    const queued = other.resumeSession();
    await vi.advanceTimersByTimeAsync(page.REFRESH_TIMEOUT_MS);
    browser.hung = false;
    await vi.advanceTimersByTimeAsync(50);

    expect(browser.refreshes).toBe(1);
    expect(await queued).toBe(true);
    // No response at all, which the login page reports as an unreachable server.
    expect((await failed).response).toBeUndefined();
  });

  it('a tab whose refresh fails hands the lock on', async () => {
    installLocks();
    const browser = openBrowser();
    const [first, second] = [await browser.openTab(), await browser.openTab()];

    browser.offline = true;
    const failing = first.resumeSession().then((result) => {
      browser.offline = false;
      return result;
    });
    const waiting = second.resumeSession();

    expect(await failing).toBe(false);
    expect(await waiting).toBe(true);
    expect(browser.replays).toBe(0);
  });

  it('parallel 401s in one tab take the lock once', async () => {
    const requests = installLocks();
    const browser = openBrowser();
    const tab = await browser.openTab();
    tab.setSession({ token: 'stale-access' });

    await Promise.all([tab.candidatesAPI.getPage(1), tab.degreesAPI.getPage(1)]);

    expect(requests).toHaveLength(1);
    expect(browser.refreshes).toBe(1);
  });

  it('without Web Locks one tab still refreshes only once', async () => {
    expect(window.navigator.locks).toBeUndefined();
    const browser = openBrowser();
    const tab = await browser.openTab();

    expect(await Promise.all([tab.resumeSession(), tab.resumeSession()])).toEqual([true, true]);
    expect(browser.refreshes).toBe(1);
    expect(browser.replays).toBe(0);
  });
});
