// The text a page shows for a failed request. It is made from the status and Retry-After only: nothing
// from the response body or the error itself is ever rendered.

// The queue behind the mail forms is full. Decided before the address is looked up.
export const BUSY = 'The service is busy. Try again in a few minutes.';

export const LINK_REFUSED = 'This link is invalid, already used or expired.';

export const UNREACHABLE = "Can't reach the server. Try again in a moment.";

// For the account pages. `known` holds the statuses that mean something particular to the page.
export const accountFailureMessage = (err, known, fallback = 'Something went wrong. Please try again.') => {
  const status = err.response?.status;

  if (known[status]) {
    return known[status];
  }
  if (status === undefined || status === 502 || status === 504) {
    return UNREACHABLE;
  }
  if (status === 429) {
    return 'Too many attempts. Wait a few minutes and try again.';
  }

  return fallback;
};

// For the candidate and degree pages: the page's own text, and for a 429 also the reason and the wait.
export const failureMessage = (err, text) => {
  if (err.response?.status !== 429) {
    return text;
  }

  const seconds = Number(err.response.headers?.['retry-after']);
  const wait = Number.isInteger(seconds) && seconds > 0
    ? `in ${seconds} ${seconds === 1 ? 'second' : 'seconds'}`
    : 'in a moment';

  return `${text}: too many requests. Try again ${wait}.`;
};
