import React, { useState } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { AccountCard, AccountField } from 'components/AccountCard';
import { useLinkToken } from 'components/useLinkToken';
import { authAPI, clearSession } from 'services/api';
import { accountFailureMessage, LINK_REFUSED } from 'services/messages';
import { checkNewPassword, PASSWORD_HINT } from 'services/validation';

const TITLE = 'Choose a new password';

function ResetPasswordPage() {
  const token = useLinkToken();
  const navigate = useNavigate();
  const [password, setPassword] = useState('');
  const [repeated, setRepeated] = useState('');
  const [fieldErrors, setFieldErrors] = useState({});
  const [error, setError] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [refused, setRefused] = useState(false);

  const handleSubmit = async (event) => {
    event.preventDefault();
    setError('');

    const found = checkNewPassword(password, repeated);
    setFieldErrors(found);
    if (Object.values(found).some(Boolean)) {
      return;
    }

    setSubmitting(true);

    try {
      await authAPI.resetPassword(token, password);
      // The reset ended every session, but the API still accepts an access token issued before it until
      // that expires. Dropped here, or this tab would go on looking signed in.
      clearSession();
      navigate('/login', { replace: true, state: { passwordChanged: true } });
    } catch (err) {
      setRefused(err.response?.status === 400);
      setError(accountFailureMessage(err, { 400: LINK_REFUSED }));
      setSubmitting(false);
    }
  };

  if (!token || refused) {
    return (
      <AccountCard title={TITLE} error={error}>
        {!token && <p>Open the link in the password reset email to get here.</p>}
        <p className="mb-0">
          Already changed it? <Link to="/login">Sign in</Link>. Otherwise{' '}
          <Link to="/forgot-password">ask for a new link</Link>.
        </p>
      </AccountCard>
    );
  }

  return (
    <AccountCard title={TITLE} error={error}>
      <form onSubmit={handleSubmit} noValidate>
        <AccountField
          id="password"
          label="New password"
          type="password"
          value={password}
          onChange={(value) => {
            setPassword(value);
            setFieldErrors({});
          }}
          error={fieldErrors.password}
          hint={PASSWORD_HINT}
          autoComplete="new-password"
          autoFocus
        />
        <AccountField
          id="repeated"
          label="Repeat password"
          type="password"
          value={repeated}
          onChange={(value) => {
            setRepeated(value);
            setFieldErrors((prev) => ({ ...prev, repeated: '' }));
          }}
          error={fieldErrors.repeated}
          autoComplete="new-password"
        />
        <button type="submit" className="btn btn-primary w-100" disabled={submitting}>
          {submitting ? 'Saving...' : 'Change password'}
        </button>
      </form>
    </AccountCard>
  );
}

export default ResetPasswordPage;
