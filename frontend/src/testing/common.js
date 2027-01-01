import { fireEvent, screen } from '@testing-library/react';

// What the component tests share. The canaries stand where an answer could say more than a page may
// show: in the body, the headers and the error itself.
export const CANARY = /CANARY/;

// A refused request. Retry-After is there for every status, and only a 429 may use it.
export const refusal = (status, data = { title: 'BODY-CANARY', detail: 'BODY-CANARY' }) => Object.assign(new Error('MESSAGE-CANARY'), {
  response: { status, data, headers: { 'retry-after': '5', 'x-note': 'HEADER-CANARY' } },
});

// What a 429 adds to the text of a candidate or degree page.
export const WAIT = ': too many requests. Try again in 5 seconds.';

export const fill = (label, value) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

export const press = (name) => fireEvent.click(screen.getByRole('button', { name }));
