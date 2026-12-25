import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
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
