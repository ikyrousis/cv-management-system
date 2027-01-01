import { beforeEach, describe, expect, it, vi } from 'vitest';
import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { press, refusal, WAIT } from 'testing/common';
import DegreesList from './DegreesList';

vi.mock('services/api', async (importOriginal) => ({
  ...(await importOriginal()),
  degreesAPI: { getPage: vi.fn(), delete: vi.fn(), cleanup: vi.fn() },
}));

import { degreesAPI } from 'services/api';

const bsc = { id: 1, name: 'BSc', candidateCount: 0, creationTime: '2026-01-01T00:00:00Z' };
const page = (items) => ({ data: items, headers: { 'x-total-count': String(items.length) } });
const EMPTY = /No degrees found/;

const open = () => render(<MemoryRouter><DegreesList /></MemoryRouter>);

describe('degrees list', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    vi.spyOn(window, 'confirm').mockReturnValue(true);
  });

  it('a failed first load does not claim that the list is empty, and can be tried again', async () => {
    degreesAPI.getPage.mockRejectedValueOnce(refusal(429)).mockResolvedValueOnce(page([bsc]));
    open();

    expect(await screen.findByText(`Failed to fetch degrees${WAIT}`)).toBeInTheDocument();
    expect(screen.queryByText(EMPTY)).not.toBeInTheDocument();

    press('Try again');
    expect(await screen.findByText('BSc')).toBeInTheDocument();
  });

  it('an empty list still says so', async () => {
    degreesAPI.getPage.mockResolvedValueOnce(page([]));
    open();

    expect(await screen.findByText(EMPTY)).toBeInTheDocument();
  });

  it.each([
    ['delete', 'Delete', 'Failed to delete degree'],
    ['cleanup', 'Cleanup Unused Degrees', 'Failed to cleanup degrees'],
  ])('a refused %s gives the reason and the wait, and keeps the rows', async (call, button, text) => {
    degreesAPI.getPage.mockResolvedValue(page([bsc]));
    degreesAPI[call].mockRejectedValueOnce(refusal(429)).mockRejectedValueOnce(refusal(500));
    open();

    fireEvent.click(await screen.findByRole('button', { name: button }));
    expect(await screen.findByText(`${text}${WAIT}`)).toBeInTheDocument();
    expect(screen.getByText('BSc')).toBeInTheDocument();

    press(button);
    expect(await screen.findByText(text)).toBeInTheDocument();
  });

  it('a degree in use keeps its own message', async () => {
    degreesAPI.getPage.mockResolvedValue(page([bsc]));
    degreesAPI.delete.mockRejectedValueOnce(refusal(400));
    open();

    fireEvent.click(await screen.findByRole('button', { name: 'Delete' }));

    expect(await screen.findByText('Cannot delete degree that is assigned to candidates')).toBeInTheDocument();
  });
});
