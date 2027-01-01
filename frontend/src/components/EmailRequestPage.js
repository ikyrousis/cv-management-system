import React, { useState } from 'react';
import { Link, useLocation } from 'react-router-dom';
import { AccountCard, AccountField } from 'components/AccountCard';
import MailRequested from 'components/MailRequested';
import { authAPI } from 'services/api';
import { accountFailureMessage, BUSY } from 'services/messages';
import { isEmailLike, EMAIL_FIELD_MESSAGE } from 'services/validation';

// Asks for an address and sends it. The two pages below differ only in their words and in the call.
function EmailRequestPage({ title, send, message }) {
  const [email, setEmail] = useState('');
  const [emailError, setEmailError] = useState('');
  const [error, setError] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [accepted, setAccepted] = useState(false);

  const handleSubmit = async (event) => {
    event.preventDefault();
    setError('');

    const trimmedEmail = email.trim();
    if (!isEmailLike(trimmedEmail)) {
      setEmailError(EMAIL_FIELD_MESSAGE);
      return;
    }

    setSubmitting(true);

    try {
      await send(trimmedEmail);
      setAccepted(true);
    } catch (err) {
      setError(accountFailureMessage(err, { 503: BUSY }));
    } finally {
      setSubmitting(false);
    }
  };

  if (accepted) {
    return <MailRequested title={title} message={message} />;
  }

  return (
    <AccountCard title={title} error={error}>
      <form onSubmit={handleSubmit} noValidate>
        <AccountField
          id="email"
          label="Email"
          type="email"
          value={email}
          onChange={(value) => {
            setEmail(value);
            setEmailError('');
          }}
          error={emailError}
          maxLength="100"
          autoComplete="username"
          autoFocus
        />
        <button type="submit" className="btn btn-primary w-100" disabled={submitting}>
          {submitting ? 'Sending...' : 'Send the email'}
        </button>
      </form>
      <p className="mt-4 mb-0"><Link to="/login">Back to sign in</Link></p>
    </AccountCard>
  );
}

// A new key for every visit: the page shown after sending links to these two as well, and a link to the
// page it is already on would otherwise change nothing.
export function ForgotPasswordPage() {
  return (
    <EmailRequestPage
      key={useLocation().key}
      title="Forgot your password?"
      send={authAPI.forgotPassword}
      message="If the address belongs to a verified account, an email with a link to reset the password is on its way. Check your inbox and spam folder."
    />
  );
}

export function ResendVerificationPage() {
  return (
    <EmailRequestPage
      key={useLocation().key}
      title="Resend the verification email"
      send={authAPI.resendVerification}
      message="If the account still needs verification, a verification email has been sent or is already on its way. Check your inbox and spam folder."
    />
  );
}
