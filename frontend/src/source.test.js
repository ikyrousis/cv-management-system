import { expect, it } from 'vitest';

const sources = import.meta.glob(['./**/*.{js,jsx}', '!./**/*.test.js'], { query: '?raw', import: 'default', eager: true });

// The files that import a matching module, in any form: from '…', import '…', import('…') or
// require('…').
const importersOf = (module) =>
  Object.keys(sources).filter((file) =>
    [...sources[file].matchAll(/\b(?:from|import|require)\s*\(?\s*['"`]([^'"`]+)['"`]/g)].some(([, name]) => module.test(name))
  );

// A logged axios error carries the access token and the answer's body, so nothing here logs at all.
it('no source file writes to the console', () => {
  expect(Object.keys(sources)).toContain('./services/api.js');
  expect(Object.keys(sources).filter((file) => /\bconsole\b/.test(sources[file]))).toEqual([]);
});

// The axios instance there adds the token and renews the session; a request past it does neither.
it('only services/api.js imports axios', () => {
  const importers = importersOf(/^axios(\/|$)/);

  expect(importers).toContain('./services/api.js');
  expect(importers.filter((file) => file !== './services/api.js')).toEqual([]);
});

it('services import no components', () => {
  const importers = importersOf(/(^|\/)(components|App)\b/);

  expect(importers).toContain('./App.js');
  expect(importers.filter((file) => file.startsWith('./services/'))).toEqual([]);
});
