import { describe, expect, it } from 'vitest';
import { failureMessage } from './messages';

const answer = (status, headers) => ({ response: { status, headers } });

describe('what a failed request shows', () => {
  it.each([
    ['5', 'Failed: too many requests. Try again in 5 seconds.'],
    ['1', 'Failed: too many requests. Try again in 1 second.'],
    [undefined, 'Failed: too many requests. Try again in a moment.'],
    ['', 'Failed: too many requests. Try again in a moment.'],
    ['0', 'Failed: too many requests. Try again in a moment.'],
    ['Fri, 01 Jan 2027 10:00:00 GMT', 'Failed: too many requests. Try again in a moment.'],
  ])('a 429 with Retry-After %s', (value, message) => {
    expect(failureMessage(answer(429, { 'retry-after': value }), 'Failed')).toBe(message);
  });

  it.each([
    ['a 429 without headers', answer(429, undefined), 'Failed: too many requests. Try again in a moment.'],
    ['any other status', answer(503, { 'retry-after': '5' }), 'Failed'],
    ['no answer', new Error('CANARY'), 'Failed'],
  ])('%s', (_name, err, message) => {
    expect(failureMessage(err, 'Failed')).toBe(message);
  });
});
