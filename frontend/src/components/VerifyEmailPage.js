import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import { AccountCard } from 'components/AccountCard';
import { useLinkToken } from 'components/useLinkToken';
import { authAPI } from 'services/api';
import { accountFailureMessage, LINK_REFUSED } from 'services/messages';

const TITLE = 'Verify your email address';

function VerifyEmailPage() {
  const token = useLinkToken();
  const [error, setError] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [verified, setVerified] = useState(false);
  const [refused, setRefused] = useState(false);

  // Only on a click. Some mail scanners open every link, which would spend the single-use token, or
  // verify an account that the owner of the address never asked for.
  const handleVerify = async () => {
    setError('');
    setSubmitting(true);

    try {
      await authAPI.verifyEmail(token);
      setVerified(true);
    } catch (err) {
      setRefused(err.response?.status === 400);
      setError(accountFailureMessage(err, { 400: LINK_REFUSED }));
    } finally {
      setSubmitting(false);
    }
  };

  if (verified) {
    return (
      <AccountCard title={TITLE} notice="Email verified. You can sign in now.">
        <Link to="/login" className="btn btn-primary w-100">Sign in</Link>
      </AccountCard>
    );
  }

  if (!token || refused) {
    return (
      <AccountCard title={TITLE} error={error}>
        {!token && <p>Open the link in the verification email to get here.</p>}
        <p className="mb-0">
          Already verified? <Link to="/login">Sign in</Link>. Otherwise{' '}
          <Link to="/resend-verification">ask for a new email</Link>.
        </p>
      </AccountCard>
    );
  }

  return (
    <AccountCard title={TITLE} error={error}>
      <p>Go on only if you created an account here with this address.</p>
      <button type="button" className="btn btn-primary w-100" onClick={handleVerify} disabled={submitting}>
        {submitting ? 'Verifying...' : 'Verify my email'}
      </button>
    </AccountCard>
  );
}

export default VerifyEmailPage;
