import { afterEach } from 'vitest';
import { cleanup } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';

// Vitest does not auto-cleanup renders; testing-library needs an explicit hook.
afterEach(() => {
  cleanup();
});
