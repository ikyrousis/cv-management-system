import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import api, {
  candidatesAPI,
  clearSession,
  hasStoredRefreshToken,
  hasToken,
  resumeSession,
  setSession,
} from './api';

// The tier mocks at the HTTP layer, not the api instance: every case below swaps the
// axios adapter, which sits where the network would, so the real request interceptor
// (bearer injection), the real response interceptor (401 -> refresh -> retry) and the
// real single-flight all execute exactly as they do in the browser.
const ok = (config, data) => ({
  data,
  status: 200,
  statusText: 'OK',
  headers: {},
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

// Installs a handler as the transport for every request; returns the request log.
const serveWith = (handler) => {
  const calls = [];
  api.defaults.adapter = async (config) => {
    calls.push(config);
    return handler(config);
  };
  return calls;
};

// The path a call actually takes to the wire: configured base plus request path.
const wirePath = (config) => `${config.baseURL ?? ''}${config.url}`;

describe('session refresh over /api', () => {
  beforeEach(() => {
    window.localStorage.clear();
    clearSession();
  });

  afterEach(() => {
    delete api.defaults.adapter;
  });

  it('posts the refresh to /api/auth/refresh with the stored credential', async () => {
    const calls = serveWith((config) => {
      if (wirePath(config) === '/api/auth/refresh') {
        return ok(config, { token: 'fresh-access', refreshToken: 'fresh-refresh' });
      }
      return ok(config, []);
    });

    setSession({ token: null, refreshToken: 'stored-refresh' });
    expect(await resumeSession()).toBe(true);

    const refresh = calls.find((config) => config.url === '/auth/refresh');
    expect(refresh).toBeDefined();
    expect(wirePath(refresh)).toBe('/api/auth/refresh');
    expect(JSON.parse(refresh.data)).toMatchObject({ refreshToken: 'stored-refresh' });
    // Rotation is honoured: the pair the response carried is the pair now held.
    expect(hasToken()).toBe(true);
    expect(hasStoredRefreshToken()).toBe(true);
  });

  it('a malformed 2xx clears the session exactly like a failure', async () => {
    // A 200 whose body is not an object: nothing may be stored from it.
    serveWith((config) => ok(config, 'unexpected text body'));
    setSession({ token: null, refreshToken: 'half-pair' });

    expect(await resumeSession()).toBe(false);
    expect(hasToken()).toBe(false);
    expect(hasStoredRefreshToken()).toBe(false);

    // And a 200 object missing the refresh half is treated the same way.
    window.localStorage.setItem('cv-management-refresh-token', 'another');
    const missing = serveWith((config) => ok(config, { token: 'only-access' }));
    expect(await resumeSession()).toBe(false);
    expect(hasToken()).toBe(false);
    expect(hasStoredRefreshToken()).toBe(false);
    expect(missing.some((config) => config.url === '/auth/refresh')).toBe(true);

    // And a 200 object carrying only the refresh half clears it too: half a pair is no pair.
    window.localStorage.setItem('cv-management-refresh-token', 'yet-another');
    serveWith((config) => ok(config, { refreshToken: 'only-refresh' }));
    expect(await resumeSession()).toBe(false);
    expect(hasToken()).toBe(false);
    expect(hasStoredRefreshToken()).toBe(false);
  });

  it('a failed refresh clears the session', async () => {
    // Non-2xx on the refresh: identical outcome to the malformed 2xx above.
    serveWith((config) => {
      throw httpError(config, 401, {});
    });
    setSession({ token: null, refreshToken: 'expired-rotation' });

    expect(await resumeSession()).toBe(false);
    expect(hasToken()).toBe(false);
    expect(hasStoredRefreshToken()).toBe(false);
  });

  it('a 401 buys one refresh and the original request is retried', async () => {
    let candidateHits = 0;
    let refreshCalls = 0;
    serveWith((config) => {
      if (config.url === '/auth/refresh') {
        refreshCalls += 1;
        return ok(config, { token: 'rotated-access', refreshToken: 'rotated-refresh' });
      }

      candidateHits += 1;
      if (candidateHits === 1) {
        throw httpError(config, 401, null);
      }
      expect(config.headers.Authorization).toBe('Bearer rotated-access');
      return ok(config, { id: 7, firstName: 'Ada' });
    });

    setSession({ token: 'stale-access', refreshToken: 'stored-refresh' });

    const response = await candidatesAPI.getById(7);
    expect(response.data.id).toBe(7);
    expect(candidateHits).toBe(2); // the original, then exactly one retry
    expect(refreshCalls).toBe(1); // and one refresh bought that retry
  });

  it('concurrent 401s share one refresh', async () => {
    let refreshCalls = 0;
    const firstSightings = [];
    let seen = 0;

    serveWith((config) => {
      if (config.url === '/auth/refresh') {
        refreshCalls += 1;
        // Slow enough that both failing requests are waiting on the same flight.
        return delay(config, { token: 'shared-access', refreshToken: 'shared-refresh' }, 30);
      }

      seen += 1;
      if (seen <= 2) {
        firstSightings.push(config.url);
        throw httpError(config, 401, null);
      }
      return ok(config, []);
    });

    setSession({ token: 'stale-access', refreshToken: 'stored-refresh' });

    const [candidates, degrees] = await Promise.all([
      candidatesAPI.getPage(1),
      api.get('/degrees'),
    ]);

    expect(refreshCalls).toBe(1);
    expect(degrees).toBeDefined();
    expect(candidates).toBeDefined();
    expect(firstSightings.filter((url) => url === '/candidates')).toHaveLength(1);
    expect(firstSightings.filter((url) => url === '/degrees')).toHaveLength(1);
  });
});
