import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import { AccountCard, AccountField } from 'components/AccountCard';
import MailRequested from 'components/MailRequested';
import { authAPI } from 'services/api';
import { accountFailureMessage, BUSY } from 'services/messages';
import { checkNewPassword, isEmailLike, EMAIL_FIELD_MESSAGE, PASSWORD_HINT } from 'services/validation';

const TITLE = 'Create an account';

function RegisterPage() {
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [repeated, setRepeated] = useState('');
  const [fieldErrors, setFieldErrors] = useState({});
  const [error, setError] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [accepted, setAccepted] = useState(false);

  const handleSubmit = async (event) => {
    event.preventDefault();
    setError('');

    const trimmedEmail = email.trim();
    const found = {
      email: isEmailLike(trimmedEmail) ? '' : EMAIL_FIELD_MESSAGE,
      ...checkNewPassword(password, repeated),
    };
    setFieldErrors(found);
    if (Object.values(found).some(Boolean)) {
      return;
    }

    setSubmitting(true);

    try {
      await authAPI.register(trimmedEmail, password);
      setAccepted(true);
    } catch (err) {
      setError(accountFailureMessage(err, { 503: BUSY }));
    } finally {
      setSubmitting(false);
    }
  };

  if (accepted) {
    return (
      <MailRequested
        title={TITLE}
        message="If the address is new, a verification email has been sent. Check your inbox and spam folder."
      />
    );
  }

  return (
    <AccountCard title={TITLE} error={error}>
      <form onSubmit={handleSubmit} noValidate>
        <AccountField
          id="email"
          label="Email"
          type="email"
          value={email}
          onChange={(value) => {
            setEmail(value);
            setFieldErrors((prev) => ({ ...prev, email: '' }));
          }}
          error={fieldErrors.email}
          maxLength="100"
          autoComplete="username"
          autoFocus
        />
        <AccountField
          id="password"
          label="Password"
          type="password"
          value={password}
          onChange={(value) => {
            setPassword(value);
            setFieldErrors((prev) => ({ ...prev, password: '', repeated: '' }));
          }}
          error={fieldErrors.password}
          hint={PASSWORD_HINT}
          autoComplete="new-password"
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
          {submitting ? 'Creating...' : 'Create account'}
        </button>
      </form>
      <p className="mt-4 mb-0">Already have an account? <Link to="/login">Sign in</Link></p>
    </AccountCard>
  );
}

export default RegisterPage;
