import React from 'react';
import { Link } from 'react-router-dom';
import { AccountCard } from 'components/AccountCard';

// What a page shows once the API accepted a request that may end in a mail. The API answers the same
// for every address and does not say whether one was sent, so neither does this: the same text and the
// same help for everyone, and nothing from the answer.
function MailRequested({ title, message }) {
  return (
    <AccountCard title={title} notice={message}>
      <p className="mb-0">
        No email? You may already have an account: <Link to="/login">sign in</Link>,{' '}
        <Link to="/forgot-password">reset your password</Link> or{' '}
        <Link to="/resend-verification">resend the verification email</Link>.
      </p>
    </AccountCard>
  );
}

export default MailRequested;
