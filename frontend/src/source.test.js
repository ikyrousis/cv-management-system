import { expect, it } from 'vitest';

// A logged axios error carries the access token and the answer's body, so nothing here logs at all.
it('no source file writes to the console', () => {
  const sources = import.meta.glob(['./**/*.js', '!./**/*.test.js'], { query: '?raw', import: 'default', eager: true });

  expect(Object.keys(sources)).toContain('./services/api.js');
  expect(Object.keys(sources).filter((file) => /\bconsole\b/.test(sources[file]))).toEqual([]);
});
