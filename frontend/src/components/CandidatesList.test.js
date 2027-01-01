import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { press, refusal, WAIT } from 'testing/common';
import CandidatesList from './CandidatesList';

vi.mock('services/api', async (importOriginal) => ({
  ...(await importOriginal()),
  candidatesAPI: { getPage: vi.fn(), delete: vi.fn(), downloadCV: vi.fn(), deleteCV: vi.fn() },
}));

import { candidatesAPI } from 'services/api';

const ada = { id: 1, fullName: 'Ada Lovelace', email: 'ada@example.test', hasCV: true, cvFileName: 'cv.pdf', creationTime: '2026-01-01T00:00:00Z' };
const page = (items, total = items.length) => ({ data: items, headers: { 'x-total-count': String(total) } });
const EMPTY = /No candidates found/;

const open = () => render(<MemoryRouter><CandidatesList /></MemoryRouter>);

describe('candidates list', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    vi.spyOn(window, 'confirm').mockReturnValue(true);
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it.each([
    [refusal(429), `Failed to fetch candidates${WAIT}`],
    [refusal(500), 'Failed to fetch candidates'],
  ])('a failed first load does not claim that the list is empty, and can be tried again', async (error, message) => {
    candidatesAPI.getPage.mockRejectedValueOnce(error).mockResolvedValueOnce(page([ada]));
    open();

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(screen.queryByText(EMPTY)).not.toBeInTheDocument();

    press('Try again');
    expect(await screen.findByText('Ada Lovelace')).toBeInTheDocument();
    expect(screen.queryByText(message)).not.toBeInTheDocument();
    expect(candidatesAPI.getPage).toHaveBeenCalledTimes(2);
  });

  it('a page that does not load shows no rows of the one before, and is the one tried again', async () => {
    candidatesAPI.getPage.mockResolvedValueOnce(page([ada], 21)).mockRejectedValueOnce(refusal(429)).mockResolvedValueOnce(page([], 21));
    open();
    await screen.findByText('Ada Lovelace');

    press('2');
    fireEvent.click(await screen.findByRole('button', { name: 'Try again' }));

    await screen.findByText('Name');
    expect(screen.queryByText('Ada Lovelace')).not.toBeInTheDocument();
    expect(candidatesAPI.getPage.mock.calls.map(([number]) => number)).toEqual([1, 2, 2]);
  });

  it('an empty list still says so', async () => {
    candidatesAPI.getPage.mockResolvedValueOnce(page([]));
    open();

    expect(await screen.findByText(EMPTY)).toBeInTheDocument();
  });

  it.each([
    ['delete', 'Delete', 'Failed to delete candidate'],
    ['downloadCV', 'Download', 'Failed to download CV'],
    ['deleteCV', 'Delete CV', 'Failed to delete CV'],
  ])('a refused %s gives the reason and the wait, and keeps the rows', async (call, button, text) => {
    candidatesAPI.getPage.mockResolvedValue(page([ada]));
    candidatesAPI[call].mockRejectedValueOnce(refusal(429)).mockRejectedValueOnce(refusal(500));
    open();

    fireEvent.click(await screen.findByRole('button', { name: button }));
    expect(await screen.findByText(`${text}${WAIT}`)).toBeInTheDocument();
    expect(screen.getByText('Ada Lovelace')).toBeInTheDocument();

    press(button);
    expect(await screen.findByText(text)).toBeInTheDocument();
  });

  it('a download that works takes the message of the refused one away', async () => {
    vi.stubGlobal('URL', { createObjectURL: () => 'blob:cv', revokeObjectURL: () => {} });
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
    candidatesAPI.getPage.mockResolvedValue(page([ada]));
    candidatesAPI.downloadCV.mockRejectedValueOnce(refusal(429)).mockResolvedValueOnce({ data: 'content' });
    open();

    fireEvent.click(await screen.findByRole('button', { name: 'Download' }));
    const message = await screen.findByText(/^Failed to download CV/);
    press('Download');

    await waitFor(() => expect(message).not.toBeInTheDocument());
  });
});
