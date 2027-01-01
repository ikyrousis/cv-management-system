import axios from 'axios';

// Mirrors backend Validation/PagingLimits.cs. A list request always carries a page size,
// so the UI and the API never disagree about how much one request returns.
export const DEFAULT_PAGE_SIZE = 20;
export const MAX_PAGE_SIZE = 100;

// All calls are relative /api paths: the same origin that serves the app also proxies /api
// to the API - nginx in the compose stack, the Vite dev server in development. No absolute
// API origin exists anywhere in the shipped bundle.
const api = axios.create({
  baseURL: '/api',
  headers: {
    'Content-Type': 'application/json',
  },
});

// The access token lives in memory only. The refresh credential never enters JavaScript at all:
// it travels as an HttpOnly cookie the browser owns, set by login and refresh and cleared by
// logout and by a refused refresh. The old localStorage key is wiped on load so a session that
// predates the cookie transport cannot keep a readable copy of the credential.
const LEGACY_REFRESH_STORAGE_KEY = 'cv-management-refresh-token';
try {
  window.localStorage.removeItem(LEGACY_REFRESH_STORAGE_KEY);
} catch {
  // Storage can be unavailable (private mode); a fresh visitor has nothing to clear anyway.
}

// How long a sign-out waits for an answer. Without it, an API that is down leaves the user waiting
// for the proxy's own upstream timeout, about a minute.
export const LOGOUT_TIMEOUT_MS = 10_000;

// The same for the account pages that no session depends on.
const ACCOUNT_TIMEOUT_MS = 10_000;

// How long a refresh waits for an answer. Tabs queue behind the one refreshing, so a hung API must
// not hold them for the proxy's minute each. Kept under the API's grace for a just-rotated
// credential (CvAuth:RefreshGraceSeconds, 10 by default): if the answer was lost after the API had
// rotated, the next tab in the queue still arrives in time to be forgiven.
export const REFRESH_TIMEOUT_MS = 8_000;

// The codes axios gives a request that ended without any response: timed out, or never got through.
const NO_ANSWER = ['ECONNABORTED', 'ETIMEDOUT', 'ERR_NETWORK'];

let accessToken = null;

let refreshInFlight = null;

export const setSession = ({ token }) => {
  accessToken = token;
};

export const clearSession = () => {
  accessToken = null;
};

export const hasToken = () => Boolean(accessToken);

// Every request carries the bearer token while a session is open.
api.interceptors.request.use((config) => {
  if (accessToken) {
    config.headers.Authorization = `Bearer ${accessToken}`;
  }

  return config;
});

const requestRefresh = async () => {
  // The configured instance carries the HttpOnly cookie automatically; there is no request
  // body and no readable credential on this side. The response interceptor excludes this
  // path, so a refusal can never loop back into another refresh.
  const response = await api.post('/auth/refresh', undefined, { timeout: REFRESH_TIMEOUT_MS });
  const session = response.data;

  // Only the access token is visible to check, and only it needs checking: the body must be
  // an object carrying a non-empty token, or the session is treated as failed. Non-2xx and
  // malformed 2xx land in the same place.
  if (!session || typeof session !== 'object' || typeof session.token !== 'string' || session.token === '') {
    clearSession();
    throw new Error('The refresh response did not carry a usable access token.');
  }

  setSession(session);

  return session;
};

// Every tab shares the one cookie, so two tabs refreshing together would present the same
// single-use credential. The Web Lock queues them: it is held until the response has arrived, and
// with it the new cookie, so the next tab presents that one. A closed tab releases the lock.
// Login takes the same lock, because it replaces the cookie too and ends the session behind the old
// one: a refresh crossing it would present a credential that login has just revoked, which the API
// treats as a replay and answers by ending every session, the new one included.
// Browsers offer Web Locks only on https and localhost; elsewhere the in-tab guard below is all
// there is.
const REFRESH_LOCK = 'cv-management-refresh';

const inTurn = (send) => {
  const { locks } = window.navigator;

  return locks ? locks.request(REFRESH_LOCK, send) : send();
};

// Single-flight within the tab: the refresh credential is single-use, so parallel refreshes with
// one token would each consume it and trigger the API's replay containment, logging the user out.
// Every caller shares one in-flight refresh instead.
const refreshOnce = () => {
  if (!refreshInFlight) {
    refreshInFlight = inTurn(requestRefresh).finally(() => {
      refreshInFlight = null;
    });
  }

  return refreshInFlight;
};

// Called once on app load: with no access token in memory, one silent refresh tries to
// re-establish the session from the cookie the browser already holds. A refusal (missing,
// spent, or malformed) simply means "no session": nothing loops, nothing redirects, the
// guard routes to the login page. A timeout or a network failure is not a refusal, and here there
// is no open page to fall back on, so it is tried once more, at once, while the API's grace for a
// lost answer still runs. The retry queues for the lock like any other refresh, so tabs waiting
// behind this one wait for one timeout, not two.
export const resumeSession = async () => {
  if (hasToken()) {
    return true;
  }

  try {
    await refreshOnce().catch((error) => {
      if (!NO_ANSWER.includes(error.code)) {
        throw error;
      }

      return refreshOnce();
    });
  } catch {
    clearSession();
    return false;
  }

  return hasToken();
};

// A 401 from a protected endpoint means the access token expired or the API refuses it: the
// cookie buys one silent retry before the user lands on the login page. The
// auth endpoints are excluded, otherwise wrong credentials would bounce the user off the page
// that reports them. Only a refused refresh ends the session. One that merely failed (no
// response, timeout, 5xx) says nothing about the cookie, which a reload would still honour, so
// the session stays and the caller gets the original error.
// Logout answers 429 only to a caller whose access token it did not accept, so there it means the
// same as a 401; repeated with a fresh token it is never throttled.
api.interceptors.response.use(
  (response) => response,
  async (error) => {
    const status = error.response?.status;
    const url = error.config?.url || '';

    const tokenRefused = status === 401 || (status === 429 && url.includes('/auth/logout'));

    if (tokenRefused && !url.includes('/auth/login') && !url.includes('/auth/refresh')) {
      try {
        const session = await refreshOnce();

        if (session) {
          error.config.headers.Authorization = `Bearer ${session.token}`;
          return api.request(error.config);
        }
      } catch (refreshError) {
        const refused = [401, 403].includes(refreshError.response?.status);

        // A malformed 2xx has already dropped the token in requestRefresh, so it ends here too.
        if (!refused && hasToken()) {
          return Promise.reject(error);
        }
      }

      clearSession();
      window.location.assign('/login');
    }

    return Promise.reject(error);
  }
);

const accountPost = (path, body) => api.post(path, body, { timeout: ACCOUNT_TIMEOUT_MS });

export const authAPI = {
  // Waits for a refresh already running in any tab. It holds the lock in turn, so it gives up as
  // soon as a refresh would: a hung API must not keep the other tabs waiting for longer.
  login: (email, password) =>
    inTurn(() => api.post('/auth/login', { email, password }, { timeout: REFRESH_TIMEOUT_MS })),

  // Server-side revocation: the API burns the refresh credential behind the cookie so nothing
  // can rotate it again. There is no body: the browser presents the cookie.
  logout: () => api.post('/auth/logout', undefined, { timeout: LOGOUT_TIMEOUT_MS }),

  // None of these starts a session or touches the cookie, so none takes the lock.
  register: (email, password) => accountPost('/auth/register', { email, password }),
  verifyEmail: (token) => accountPost('/auth/verify', { token }),
  resendVerification: (email) => accountPost('/auth/resend', { email }),
  forgotPassword: (email) => accountPost('/auth/forgot-password', { email }),
  resetPassword: (token, newPassword) => accountPost('/auth/reset-password', { token, newPassword }),
};

// Same-origin responses expose every header to the page; the count needs no opt-in.
export const readTotal = (response) => {
  const raw = response.headers['x-total-count'];
  const parsed = Number(raw);

  return Number.isFinite(parsed) ? parsed : response.data.length;
};

const pagedGet = (path, page, pageSize) =>
  api.get(path, { params: { page, pageSize } });

// A dropdown needs every option rather than one page, so it walks the pages until the
// reported total is covered. The page cap keeps a wrong total from looping forever.
const fetchEvery = async (path, pageSize = MAX_PAGE_SIZE, maxPages = 50) => {
  const items = [];
  let page = 1;
  let total = Infinity;

  while (items.length < total && page <= maxPages) {
    const response = await pagedGet(path, page, pageSize);
    total = readTotal(response);
    if (response.data.length === 0) {
      break;
    }
    items.push(...response.data);
    page += 1;
  }

  return { data: items, total: Number.isFinite(total) ? total : items.length };
};

export const candidatesAPI = {
  getPage: (page = 1, pageSize = DEFAULT_PAGE_SIZE) => pagedGet('/candidates', page, pageSize),
  getAllComplete: () => fetchEvery('/candidates'),
  getById: (id) => api.get(`/candidates/${id}`),
  create: (candidate) => api.post('/candidates', candidate),
  update: (id, candidate) => api.put(`/candidates/${id}`, candidate),
  delete: (id) => api.delete(`/candidates/${id}`),
  uploadCV: (id, file) => {
    const formData = new FormData();
    formData.append('file', file);
    return api.post(`/candidates/${id}/cv`, formData, {
      headers: {
        'Content-Type': 'multipart/form-data',
      },
    });
  },
  downloadCV: (id) => api.get(`/candidates/${id}/cv`, { responseType: 'blob' }),
  deleteCV: (id) => api.delete(`/candidates/${id}/cv`),
};

export const degreesAPI = {
  getPage: (page = 1, pageSize = DEFAULT_PAGE_SIZE) => pagedGet('/degrees', page, pageSize),
  getAllComplete: () => fetchEvery('/degrees'),
  getById: (id) => api.get(`/degrees/${id}`),
  create: (degree) => api.post('/degrees', degree),
  update: (id, degree) => api.put(`/degrees/${id}`, degree),
  delete: (id) => api.delete(`/degrees/${id}`),
  cleanup: () => api.delete('/degrees/cleanup'),
};

export default api;
