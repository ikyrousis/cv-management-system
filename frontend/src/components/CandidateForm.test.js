import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { fill, press, refusal, WAIT } from 'testing/common';
import CandidateForm from './CandidateForm';

vi.mock('services/api', () => ({
  candidatesAPI: { getById: vi.fn(), create: vi.fn(), update: vi.fn(), uploadCV: vi.fn() },
  degreesAPI: { getAllComplete: vi.fn() },
}));

import { candidatesAPI, degreesAPI } from 'services/api';

const NOT_UPLOADED = 'Candidate saved, but the CV was not uploaded';
const cv = new File(['content'], 'cv.pdf', { type: 'application/pdf' });

const open = (path = '/candidates/new') => render(
  <MemoryRouter initialEntries={[path]}>
    <Routes>
      <Route path="/candidates" element={<p>the list</p>} />
      <Route path="/candidates/new" element={<CandidateForm />} />
      <Route path="/candidates/edit/:id" element={<CandidateForm />} />
    </Routes>
  </MemoryRouter>,
);

const fillIn = ({ file } = {}) => {
  for (const [label, value] of [['First Name *', 'Ada'], ['Last Name *', 'Lovelace'], ['Email *', 'ada@example.test']]) {
    fill(label, value);
  }
  if (file) {
    fireEvent.change(screen.getByLabelText('CV File'), { target: { files: [file] } });
  }
};

describe('candidate form', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    degreesAPI.getAllComplete.mockResolvedValue({ data: [] });
    candidatesAPI.create.mockResolvedValue({ data: { id: 7 } });
    candidatesAPI.update.mockResolvedValue({});
    candidatesAPI.uploadCV.mockResolvedValue({});
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it.each([
    [429, NOT_UPLOADED + WAIT],
    [500, NOT_UPLOADED],
  ])('a new candidate whose upload is answered with %i stays open, and trying again makes no second one', async (status, message) => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    candidatesAPI.uploadCV.mockRejectedValueOnce(refusal(status));
    open();
    fillIn({ file: cv });

    press('Create Candidate');
    expect(await screen.findByText(message)).toBeInTheDocument();
    await act(() => vi.advanceTimersByTimeAsync(5000));
    expect(screen.getByText(message)).toBeInTheDocument();
    expect(screen.queryByText(/successfully/)).not.toBeInTheDocument();

    press('Update Candidate');
    expect(await screen.findByText('Candidate updated successfully and CV uploaded')).toBeInTheDocument();
    expect(candidatesAPI.create).toHaveBeenCalledTimes(1);
    expect(candidatesAPI.update).toHaveBeenCalledTimes(1);
    expect(candidatesAPI.update.mock.calls[0][0]).toBe(7);
    expect(candidatesAPI.uploadCV.mock.calls).toEqual([[7, cv], [7, cv]]);

    await act(() => vi.advanceTimersByTimeAsync(1500));
    expect(screen.getByText('the list')).toBeInTheDocument();
  });

  it('a saved candidate with its CV goes back to the list', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    open();
    fillIn({ file: cv });

    press('Create Candidate');

    expect(await screen.findByText('Candidate created successfully and CV uploaded')).toBeInTheDocument();
    await act(() => vi.advanceTimersByTimeAsync(1500));
    expect(screen.getByText('the list')).toBeInTheDocument();
  });

  it('a new candidate that is refused stays new', async () => {
    candidatesAPI.create.mockRejectedValueOnce(refusal(429));
    open();
    fillIn({ file: cv });

    press('Create Candidate');

    expect(await screen.findByText(`Failed to create candidate${WAIT}`)).toBeInTheDocument();
    expect(screen.getByLabelText('First Name *')).toHaveValue('Ada');
    expect(candidatesAPI.uploadCV).not.toHaveBeenCalled();
    press('Create Candidate');
    await waitFor(() => expect(candidatesAPI.create).toHaveBeenCalledTimes(2));
  });

  it('loading and changing a candidate give the reason and the wait', async () => {
    candidatesAPI.getById.mockRejectedValueOnce(refusal(429));
    candidatesAPI.update.mockRejectedValueOnce(refusal(429));
    open('/candidates/edit/3');

    expect(await screen.findByText(`Failed to fetch candidate${WAIT}`)).toBeInTheDocument();
    fillIn();
    press('Update Candidate');
    expect(await screen.findByText(`Failed to update candidate${WAIT}`)).toBeInTheDocument();
    expect(candidatesAPI.update.mock.calls[0][0]).toBe('3');
  });

  it('degrees that do not load give the reason and the wait', async () => {
    degreesAPI.getAllComplete.mockRejectedValueOnce(refusal(429));
    open();

    expect(await screen.findByText(`Failed to fetch degrees${WAIT}`)).toBeInTheDocument();
  });
});
