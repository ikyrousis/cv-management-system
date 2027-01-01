import React from 'react';
import { render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';
import { refusal } from 'testing/common';

const noAnswer = () => Object.assign(new Error('NETWORK-CANARY'), { code: 'ERR_NETWORK' });

export const COMMON_FAILURES = [
  [429, 'Too many attempts. Wait a few minutes and try again.'],
  [502, "Can't reach the server. Try again in a moment."],
  [504, "Can't reach the server. Try again in a moment."],
  ['no answer', "Can't reach the server. Try again in a moment."],
  [500, 'Something went wrong. Please try again.'],
];

export const failWith = (status) => (status === 'no answer' ? noAnswer() : refusal(status));

function Address() {
  const { pathname, search, state } = useLocation();

  return <output data-testid="address">{JSON.stringify({ at: pathname + search, state })}</output>;
}

export const address = () => JSON.parse(screen.getByTestId('address').textContent);

export const openPage = (path, page) => render(
  <MemoryRouter initialEntries={[path]}>
    <Routes>
      <Route path={path.split('?')[0]} element={page} />
      <Route path="*" element={<p>another page</p>} />
    </Routes>
    <Address />
  </MemoryRouter>,
);
