import { beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { fill, press, refusal, WAIT } from 'testing/common';
import DegreeForm from './DegreeForm';

vi.mock('services/api', () => ({
  degreesAPI: { getById: vi.fn(), create: vi.fn(), update: vi.fn() },
}));

import { degreesAPI } from 'services/api';

const open = (path) => render(
  <MemoryRouter initialEntries={[path]}>
    <Routes>
      <Route path="/degrees/new" element={<DegreeForm />} />
      <Route path="/degrees/edit/:id" element={<DegreeForm />} />
    </Routes>
  </MemoryRouter>,
);

const save = (button) => {
  fill('Degree Name *', 'BSc');
  press(button);
};

describe('degree form', () => {
  beforeEach(() => {
    vi.resetAllMocks();
  });

  it.each([
    [429, `Failed to create degree${WAIT}`],
    [500, 'Failed to create degree'],
  ])('a new degree answered with %i', async (status, message) => {
    degreesAPI.create.mockRejectedValueOnce(refusal(status));
    open('/degrees/new');
    save('Create Degree');

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(screen.getByLabelText('Degree Name *')).toHaveValue('BSc');
  });

  it('a name that is taken keeps its own message', async () => {
    degreesAPI.create.mockRejectedValueOnce(refusal(400, 'A degree with this name already exists'));
    open('/degrees/new');
    save('Create Degree');

    expect(await screen.findByText('A degree with this name already exists')).toBeInTheDocument();
  });

  it('loading and changing a degree give the reason and the wait', async () => {
    degreesAPI.getById.mockRejectedValueOnce(refusal(429));
    degreesAPI.update.mockRejectedValueOnce(refusal(429));
    open('/degrees/edit/3');

    expect(await screen.findByText(`Failed to fetch degree${WAIT}`)).toBeInTheDocument();
    save('Update Degree');
    expect(await screen.findByText(`Failed to update degree${WAIT}`)).toBeInTheDocument();
  });
});
